// NONCOMPILED. Source-derived outcomes; establish .NET before any Rust changes.
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NUnit.Framework;

namespace BackendContractTests;
public sealed partial class OidcLogoutHttpContractTests
{
    // Exactly three ordinary JWT claims (iss/exp/nbf) are added by LogoutBearer.
    [TestCase(13,"same",true),TestCase(14,"same",true),TestCase(29,"same",true)]
    [TestCase(13,"reordered",true),TestCase(14,"reordered",true),TestCase(29,"reordered",true)]
    [TestCase(13,"changed",false),TestCase(14,"changed",false),TestCase(29,"changed",false)]
    [Category("OidcLogoutResidualHttp")]
    public async Task UnknownFallbackTypesCrossSortingThreshold(int count,string variation,bool accepted)
    {
        using var preserved=new LogoutResidualState(this);
        var first=Enumerable.Range(0,count).Select(i=>new KeyValuePair<string,string>("owned_unknown_"+i.ToString("D2"),"v"+i)).ToArray();
        var second=variation=="reordered"?first.Reverse().ToArray():first.ToArray();
        if(variation=="changed")second[^1]=new(second[^1].Key,"different");
        await ResidualRoundTrip(JsonSerializer.Serialize(first.ToDictionary(x=>x.Key,x=>x.Value)),JsonSerializer.Serialize(second.ToDictionary(x=>x.Key,x=>x.Value)),accepted);
    }

    [TestCase(13,false),TestCase(14,false),TestCase(29,false)]
    [TestCase(13,true),TestCase(14,true),TestCase(29,true)]
    [Category("OidcLogoutResidualHttp")]
    public async Task RepeatedFallbackClaimTypesCrossSortingThreshold(int count,bool change)
    {
        using var preserved=new LogoutResidualState(this);
        var first=Enumerable.Range(0,count).Select(i=>"role-"+i).ToArray();var second=first.ToArray();
        if(change)second[^1]="different-role";
        // Same input must remain valid above List.Sort's insertion-sort threshold;
        // a genuinely changed claim cannot become the same antiforgery identity.
        await ResidualRoundTrip(JsonSerializer.Serialize(new{role=first}),JsonSerializer.Serialize(new{role=second}),!change);
    }

    [TestCase("given_name","http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname",true)]
    [TestCase("family_name","http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname",true)]
    [TestCase("owned_unknown","owned_unknown",true)]
    [TestCase("owned_unknown","OWNED_UNKNOWN",false)]
    [Category("OidcLogoutResidualHttp")]
    public async Task FallbackUnknownNamesAndAdditionalInboundAliases(string first,string second,bool accepted)
    {
        using var preserved=new LogoutResidualState(this);
        await ResidualRoundTrip(JsonSerializer.Serialize(new Dictionary<string,string>{{first,"synthetic"}}),JsonSerializer.Serialize(new Dictionary<string,string>{{second,"synthetic"}}),accepted);
    }

    private async Task ResidualRoundTrip(string first,string second,bool accepted)
    {
        using var browser=Browser();var instant=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        browser.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",LogoutBearer("valid",first,instant));
        var form=await Form(browser,"?post_logout_redirect_uri=%2Fresidual-identity");
        browser.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",LogoutBearer("valid",second,instant));
        using var response=await browser.PostAsync(form.Action,new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode,Is.EqualTo(accepted?HttpStatusCode.Found:HttpStatusCode.BadRequest));
        Assert.That(response.Headers.Location?.OriginalString,Is.EqualTo(accepted?"/residual-identity":null));
        Assert.That(response.Headers.WwwAuthenticate,Is.Empty);
        Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
    }

    [TestCase("PUT"),TestCase("DELETE"),TestCase("PATCH")]
    [Category("OidcLogoutResidualHttp")]
    public async Task UnsupportedVerbDoesNotEnterUnknownFallbackIdentity(string method)
    {
        using var preserved=new LogoutResidualState(this);using var browser=Browser();
        browser.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",LogoutBearer("valid","{\"owned_unknown\":\"identity\"}"));
        using var request=new HttpRequestMessage(new HttpMethod(method),Path);
        using var response=await browser.SendAsync(request);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Headers.WwwAuthenticate,Is.Empty);Assert.That(response.Headers.Location,Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
        // Existing method cases only use anonymous identity; this targets the
        // current Rust pre-dispatch 501 fallback rather than repeating them.
    }

    [Test,Category("OidcLogoutResidualHttp")]
    public async Task LogoutDoesNotRevokePreviouslyIssuedBearerOrMutateStores()
    {
        using var preserved=new LogoutResidualState(this);using var browser=Browser();
        var token=LogoutBearer("valid");browser.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
        async Task AssertStillAuthenticated()
        {
            using var response=await browser.GetAsync("/openidc/connect/userinfo");
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(response.Headers.WwwAuthenticate,Is.Empty);
            var actual=JsonNode.Parse(await response.Content.ReadAsStringAsync());
            Assert.That(JsonNode.DeepEquals(actual,new JsonObject{["sub"]="logout-subject",["email"]="logout-name",["name"]="logout-name",["preferred_username"]="logout-name"}),Is.True);
        }
        await AssertStillAuthenticated();var form=await Form(browser);
        using(var response=await browser.PostAsync(form.Action,new FormUrlEncodedContent(form.Fields)))
        {Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Found));Assert.That(response.Headers.Location?.OriginalString,Is.EqualTo("/"));}
        await AssertStillAuthenticated();
        // Exact same compact JWT, no replacement token or new signing operation.
        Assert.That(browser.DefaultRequestHeaders.Authorization!.Parameter,Is.EqualTo(token));
    }

    private sealed class LogoutResidualState:IDisposable
    {
        private readonly OidcLogoutHttpContractTests owner;
        private readonly string sql;
        private readonly Dictionary<string,string> cache;
        internal LogoutResidualState(OidcLogoutHttpContractTests owner)
        {
            Assert.That(owner.logoutSettings,Is.Not.Null,"Registered isolated-store runner required");
            Assert.That(owner.logoutRedis,Is.Not.Null);
            this.owner=owner;sql=ReadSql();cache=owner.LogoutRedisSnapshot();
        }
        private static string ReadSql()
        {
            // SetupLogoutStores validates exact synthetic URI/run before this
            // connection. Snapshot EVERY public table/all columns, not only clients.
            var uri=new Uri(Environment.GetEnvironmentVariable("PASSI_OIDC_POSTGRES_URL")!);
            var credentials=uri.UserInfo.Split(':',2);
            var builder=new NpgsqlConnectionStringBuilder{Host=uri.Host,Port=uri.Port,Database=uri.AbsolutePath[1..],Username=credentials[0],Password=credentials[1],SslMode=SslMode.Disable};
            using var db=new NpgsqlConnection(builder.ConnectionString);db.Open();var tables=new List<string>();
            using(var command=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
            using(var reader=command.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
            var state=new SortedDictionary<string,string>(StringComparer.Ordinal);
            foreach(var table in tables)
            {
                var quoted="\""+table.Replace("\"","\"\"")+"\"";
                using var command=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM public."+quoted+" t",db);
                state.Add(table,(string)command.ExecuteScalar()!);
            }
            return JsonSerializer.Serialize(state);
        }
        public void Dispose()
        {
            Assert.That(ReadSql(),Is.EqualTo(sql),"All public rows/schema table inventory must be unchanged");
            Assert.That(owner.LogoutRedisSnapshot(),Is.EqualTo(cache),"Raw Redis and absolute expiries must be unchanged");
        }
    }
}
