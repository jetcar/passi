// Frozen .NET workflow reference: mailler-mutations-parity-67d433beed6247d889be7ca158dbd3b0.
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailler.Api.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;

namespace BackendContractTests;

// Reuses only guarded environment/services from the read staging. Do not edit that fixture.
[TestFixture,NonParallelizable,Category("MaillerAccountMutationPreparation")]
public sealed class MaillerAccountMutationPreparationTests
{
    [Test] public async Task AppendFreshOwnedMutationFixtureAndSaveRealCookies()
    {
        MaillerAccountMutationsHttpContractTests.Permission();
        var env=new MaillerReadEnvironment();
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_MUTATION_CONFIG")!;
        Assert.That(Path.IsPathFullyQualified(path),Is.True);Assert.That(File.Exists(path),Is.False);
        // Existing read preparation must have initialized the fresh database outside coverage.
        Assert.That(File.Exists(env.ConfigPath),Is.True);
        var initial=env.Snapshot();var prefix=env.Run+":account-mutations:";
        using var db=new NpgsqlConnection(env.Connection);db.Open();
        int Insert(string sql,params (string,object)[] values){using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in values)cmd.Parameters.AddWithValue(key,value);return (int)cmd.ExecuteScalar()!;}
        var owner=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic owner','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"owner"),("email",prefix+"owner@example.test"));
        var foreign=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic sentinel','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"foreign"),("email",prefix+"foreign@example.test"));
        int Account(int user,string email,bool preferred)=>Insert("INSERT INTO email_accounts(user_id,email_address,is_default,created_at,updated_at) VALUES(@user,@email,@preferred,'2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("user",user),("email",email),("preferred",preferred));
        var a=Account(owner,"first@example.test",true);var b=Account(owner,"second@example.test",false);var c=Account(foreign,"sentinel@example.test",true);
        var children=new JsonArray();
        foreach(var account in new[]{a,a,b,c}){
            var id=Insert("INSERT INTO messages(account_id,message_id,from_address,to_addresses,subject,body_text,body_html,received_date,is_read,is_starred,folder,raw_headers,created_at) VALUES(@account,@message,'sender@example.test','receiver@example.test','synthetic','text','<b>synthetic</b>','2026-01-02 03:04:05',true,false,'INBOX','{\"fixture\":true}'::jsonb,'2026-01-02 03:04:05') RETURNING id",("account",account),("message",prefix+Guid.NewGuid().ToString("N")));
            children.Add(new JsonObject{["id"]=id,["account_id"]=account});
        }
        foreach(var user in new[]{owner,foreign})Insert("INSERT INTO settings(user_id,key,value,updated_at) VALUES(@user,'fixture-preserved','{\"keep\":true}'::jsonb,'2026-01-02 03:04:05') RETURNING id",("user",user));
        var registrations=new ServiceCollection();env.Services(registrations);using var provider=registrations.BuildServiceProvider();var cookies=new JsonObject();
        foreach(var identity in new[]{"owner","foreign","unresolved","expired"}){
            using var scope=provider.CreateScope();var context=new DefaultHttpContext{RequestServices=scope.ServiceProvider};context.Request.Scheme="http";context.Request.Host=new HostString("127.0.0.1");
            var subject=prefix+(identity=="foreign"?"foreign":identity=="unresolved"?"absent":"owner");
            await context.SignInAsync("Cookies",new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim("sub",subject)},"Cookies")),new AuthenticationProperties{IssuedUtc=DateTimeOffset.UtcNow.AddMinutes(-1),ExpiresUtc=identity=="expired"?DateTimeOffset.UtcNow.AddMinutes(-1):DateTimeOffset.UtcNow.AddDays(30),AllowRefresh=false});
            cookies[identity]=context.Response.Headers.SetCookie.Single()!.Split(';')[0];
        }
        var baseline=env.Snapshot();
        // Preparation is append-only, including preserved prior read fixtures and keys.
        foreach(var table in initial)foreach(var row in table.Value!.AsArray())Assert.That(baseline[table.Key]!.AsArray().Any(x=>JsonNode.DeepEquals(x,row)),Is.True);
        using(var absent=new NpgsqlCommand("SELECT count(*) FROM email_accounts WHERE id=2147483647",db))Assert.That((long)absent.ExecuteScalar()!,Is.Zero);
        var config=new JsonObject{["run"]=env.Run,["owner"]=owner,["foreign"]=foreign,["a"]=a,["b"]=b,["foreignAccount"]=c,["ownedAccounts"]=new JsonArray(a,b,c),["ownedChildren"]=children,["cookies"]=cookies,["snapshot"]=baseline};
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);await JsonSerializer.SerializeAsync(file,config);
    }
}

[TestFixture,NonParallelizable,Category("MaillerAccountMutationHttp")]
public sealed class MaillerAccountMutationsHttpContractTests
{
    private MaillerReadEnvironment env=null!;private JsonObject config=null!,expected=null!;private HttpClient client=null!;private IWebHost? host;
    private readonly HashSet<int> ownedAccounts=[];private readonly Dictionary<int,int> ownedChildren=[];
    private string configPath=null!,configHash=null!;
    internal static void Permission(){if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only")Assert.Ignore("Fresh fixture-owned rows only");}
    [OneTimeSetUp]public async Task Start()
    {
        Permission();env=new();configPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_MUTATION_CONFIG")!;
        configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_MUTATION_CONFIG_SHA256")!;Frozen();
        config=JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));expected=config["snapshot"]!.DeepClone().AsObject();Equal(env.Snapshot(),expected);
        foreach(var id in config["ownedAccounts"]!.AsArray())ownedAccounts.Add(id!.GetValue<int>());
        foreach(var row in config["ownedChildren"]!.AsArray())ownedChildren.Add(row!["id"]!.GetValue<int>(),row["account_id"]!.GetValue<int>());
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(s=>{
                env.Services(s);s.AddControllers().AddJsonOptions(o=>o.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower)
                    .ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(AccountsController).Assembly));p.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{app.UseRouting();app.UseAuthentication();app.UseAuthorization();app.UseEndpoints(e=>e.MapControllers());}).Build();
            await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{UseCookies=false,UseProxy=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(30)};
    }
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>{public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature f){foreach(var t in f.Controllers.Where(x=>x!=typeof(AccountsController).GetTypeInfo()).ToArray())f.Controllers.Remove(t);}}
    private void Frozen()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(configPath))),Is.EqualTo(configHash));
    private static void Equal(JsonNode actual,JsonNode wanted)=>Assert.That(JsonNode.DeepEquals(Normalize(actual),Normalize(wanted)),Is.True,"Exact full SQL delta mismatch");
    private static JsonNode Normalize(JsonNode source){var clone=source.DeepClone().AsObject();foreach(var table in clone.Select(x=>x.Key).ToArray())clone[table]=new JsonArray(clone[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());return clone;}
    private static JsonObject Row(JsonObject state,string table,int id)=>state[table]!.AsArray().Single(x=>x!["id"]!.GetValue<int>()==id)!.AsObject();
    private int Id(string name)=>config[name]!.GetValue<int>();
    private void State(){Frozen();Equal(env.Snapshot(),expected);}
    private void DeleteGuard(int id)
    {
        Permission();Assert.That(id==int.MaxValue||ownedAccounts.Contains(id),Is.True,"Never delete a preexisting/sentinel read-fixture account");
        var state=env.Snapshot();var account=state["email_accounts"]!.AsArray().SingleOrDefault(x=>x!["id"]!.GetValue<int>()==id);
        if(account==null){Assert.That(state["messages"]!.AsArray().Any(x=>x!["account_id"]!.GetValue<int>()==id),Is.False);return;}
        Assert.That(account["user_id"]!.GetValue<int>(),Is.AnyOf(Id("owner"),Id("foreign")));
        foreach(var child in state["messages"]!.AsArray().Where(x=>x!["account_id"]!.GetValue<int>()==id)){
            var childId=child!["id"]!.GetValue<int>();Assert.That(ownedChildren.TryGetValue(childId,out var owner),Is.True);Assert.That(owner,Is.EqualTo(id));
        }
    }
    private async Task<HttpResponseMessage> Send(string method,int? id,string? body,string? identity="owner")
    {
        State();if(method=="DELETE")DeleteGuard(id!.Value);
        using var request=new HttpRequestMessage(new HttpMethod(method),"/api/accounts"+(id.HasValue?"/"+id.Value:""));
        if(identity!=null)request.Headers.TryAddWithoutValidation("Cookie",identity=="tampered"?".AspNetCore.Cookies=invalid":config["cookies"]![identity]!.GetValue<string>());
        if(body!=null)request.Content=new StringContent(body,Encoding.UTF8,"application/json");return await client.SendAsync(request);
    }
    private static async Task<JsonObject> Body(HttpResponseMessage response,int status){Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();}
    private async Task Error(string method,int? id,string? body,int status,string error,string? identity="owner")
    {using var response=await Send(method,id,body,identity);Assert.That(JsonNode.DeepEquals(await Body(response,status),new JsonObject{["error"]=error}),Is.True);State();}
    private static DateTime Time(JsonNode value)=>DateTime.SpecifyKind(DateTime.Parse(value.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind),DateTimeKind.Utc);
    private static void Recent(JsonNode value,DateTime before,DateTime after)=>Assert.That(Time(value),Is.InRange(before.AddTicks(-10),after));
    private void AccountResponse(JsonObject body,int id,string email,bool isDefault,JsonObject sql)
    {
        Assert.That(body.Select(x=>x.Key),Is.EqualTo(new[]{"account"}));var account=body["account"]!.AsObject();
        Assert.That(account.Select(x=>x.Key),Is.EquivalentTo(new[]{"id","user_id","email_address","is_default","created_at","updated_at"}));
        Assert.That(account["id"]!.GetValue<int>(),Is.EqualTo(id));Assert.That(account["user_id"]!.GetValue<int>(),Is.EqualTo(Id("owner")));
        Assert.That(account["email_address"]!.GetValue<string>(),Is.EqualTo(email));Assert.That(account["is_default"]!.GetValue<bool>(),Is.EqualTo(isDefault));
        foreach(var field in new[]{"created_at","updated_at"})Assert.That(Math.Abs((Time(account[field]!)-Time(sql[field]!)).Ticks),Is.LessThan(10),"Only PostgreSQL submicrosecond truncation allowed");
    }
    private async Task<int> Create(string email,bool isDefault)
    {
        var before=DateTime.UtcNow;using var response=await Send("POST",null,JsonSerializer.Serialize(new{email_address=email,is_default=isDefault}));var body=await Body(response,201);var after=DateTime.UtcNow;
        var id=body["account"]!["id"]!.GetValue<int>();Assert.That(ownedAccounts.Add(id),Is.True);Assert.That(expected["email_accounts"]!.AsArray().Any(x=>x!["id"]!.GetValue<int>()==id),Is.False);
        var actual=env.Snapshot();var row=Row(actual,"email_accounts",id);Recent(row["created_at"]!,before,after);Recent(row["updated_at"]!,before,after);
        var addition=new JsonObject{["id"]=id,["user_id"]=Id("owner"),["email_address"]=email.Trim(),["is_default"]=isDefault,["created_at"]=row["created_at"]!.DeepClone(),["updated_at"]=row["updated_at"]!.DeepClone()};
        if(isDefault)UnsetDefaults(actual,null,before,after);expected["email_accounts"]!.AsArray().Add(addition);Equal(actual,expected);AccountResponse(body,id,email.Trim(),isDefault,row);State();return id;
    }
    private void UnsetDefaults(JsonObject actual,int? except,DateTime before,DateTime after)
    {
        foreach(var prior in expected["email_accounts"]!.AsArray().Where(x=>x!["user_id"]!.GetValue<int>()==Id("owner")&&x["is_default"]!.GetValue<bool>()&&x["id"]!.GetValue<int>()!=except)){
            var row=Row(actual,"email_accounts",prior!["id"]!.GetValue<int>());Recent(row["updated_at"]!,before,after);prior["is_default"]=false;prior["updated_at"]=row["updated_at"]!.DeepClone();
        }
    }
    private async Task Update(int id,string raw,string expectedEmail,bool preferred)
    {
        var before=DateTime.UtcNow;using var response=await Send("PUT",id,raw);var body=await Body(response,200);var after=DateTime.UtcNow;var actual=env.Snapshot();var row=Row(actual,"email_accounts",id);
        if(preferred)UnsetDefaults(actual,id,before,after);Recent(row["updated_at"]!,before,after);var prior=Row(expected,"email_accounts",id);prior["email_address"]=expectedEmail;prior["is_default"]=preferred;prior["updated_at"]=row["updated_at"]!.DeepClone();Equal(actual,expected);AccountResponse(body,id,expectedEmail,preferred,row);State();
    }
    private async Task Delete(int id)
    {
        using var response=await Send("DELETE",id,"{ignored malformed JSON");Assert.That(JsonNode.DeepEquals(await Body(response,200),new JsonObject{["message"]="Account deleted successfully"}),Is.True);
        expected["email_accounts"]!.AsArray().Remove(Row(expected,"email_accounts",id));
        foreach(var child in expected["messages"]!.AsArray().Where(x=>x!["account_id"]!.GetValue<int>()==id).ToArray())expected["messages"]!.AsArray().Remove(child);
        State();await Error("DELETE",id,null,404,"Resource not found");
    }

    [Test]public async Task AccountMutationsPreserveOwnershipDefaultsAndOwnedChildren()
    {
        foreach(var method in new[]{"POST","PUT","DELETE"}){
            var id=method=="POST"?(int?)null:Id("a");
            foreach(var identity in new string?[]{null,"tampered","expired"}){
                using var denied=await Send(method,id,"{\"email_address\":\"attempt@example.test\"}",identity);
                Assert.That(denied.StatusCode,Is.EqualTo(HttpStatusCode.Unauthorized));Assert.That(await denied.Content.ReadAsByteArrayAsync(),Is.Empty);Assert.That(denied.Content.Headers.ContentType,Is.Null);Assert.That(denied.Headers.Location,Is.Null);State();
            }
            await Error(method,id,"{}",401,"Authentication required","unresolved");
        }
        foreach(var method in new[]{"PUT","DELETE"})foreach(var id in new[]{Id("foreignAccount"),int.MaxValue})await Error(method,id,"{}",404,"Resource not found");
        foreach(var raw in new[]{"{}","{\"email_address\":null}","{\"email_address\":\"  \",\"is_default\":true}"})await Error("POST",null,raw,400,"Email address is required");
        foreach(var method in new[]{"POST","PUT"}){
            using var invalid=await Send(method,method=="PUT"?Id("a"):null,"{\"email_address\":\"valid@example.test\",\"is_default\":\"yes\"}");
            Assert.That(invalid.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(invalid.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
            var problem=JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(problem["status"]!.GetValue<int>(),Is.EqualTo(400));Assert.That(problem["title"]!.GetValue<string>(),Is.EqualTo("One or more validation errors occurred."));
            Assert.That(problem["errors"]!["$.is_default"]!.AsArray(),Is.Not.Empty);Assert.That(problem["traceId"]!.GetValue<string>(),Is.Not.Empty);State();
            // Actual varchar(255) failure must roll back default changes as well as insert/update.
            using var oversized=await Send(method,method=="PUT"?Id("a"):null,JsonSerializer.Serialize(new{email_address=new string('x',256),is_default=true}));
            Assert.That(oversized.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError));Assert.That(await oversized.Content.ReadAsByteArrayAsync(),Is.Empty);Assert.That(oversized.Content.Headers.ContentType,Is.Null);State();
        }
        var created=await Create("  Mixed.Case@example.test  ",true);
        var duplicate=await Create("Mixed.Case@example.test",false); // No uniqueness or email syntax validator in controller/schema.
        await Create(new string('x',255),false); // Database varchar bound, not an EmailAddress attribute.
        await Update(Id("b"),"{\"email_address\":\" new@example.test \",\"is_default\":true}","new@example.test",true);
        await Update(Id("b"),"{}","new@example.test",false); // Omitted bool defaults false; email stays.
        await Update(Id("b"),"{\"email_address\":null,\"is_default\":true}","new@example.test",true);
        await Update(Id("b"),"{\"email_address\":\"   \"}","new@example.test",false);
        await Update(Id("a"),"{\"is_default\":true}","first@example.test",true);
        await Delete(Id("a")); // Two actual owned message children cascade. No replacement default.
        Assert.That(expected["email_accounts"]!.AsArray().Where(x=>x!["user_id"]!.GetValue<int>()==Id("owner")).Any(x=>x!["is_default"]!.GetValue<bool>()),Is.False);
        await Delete(created);await Delete(duplicate);State();
    }
    [OneTimeTearDown]public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}}
}

