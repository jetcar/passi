// .NET-first reference gate. Protocol/status/serialization literals remain provisional until the reference passes.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NUnit.Framework;
using WebApp;
using WebApp.News;
namespace BackendContractTests;

[TestFixture,NonParallelizable,Category("McpReadPreparation")]
public sealed class McpReadPreparationTests
{
    [Test] public void PrepareOwnedIssuerAndFrozenTokens(){
        var env=new NewsContractEnvironment();Assert.That(env.Config["mcpRead"],Is.Null);
        var port=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MCP_ISSUER_PORT")!);Assert.That(port,Is.InRange(1025,65535));
        var origin="http://127.0.0.1:"+port+"/";var issuer=origin+"openidc";var client="mcp-read-"+env.Run;var kid=env.Run+"-signing";
        using var rsa=RSA.Create(2048);using var wrong=RSA.Create(2048);var publicKey=rsa.ExportParameters(false);var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string B64(byte[] bytes)=>Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
        string Token(string variant){
            var body=new JsonObject{["iss"]=variant=="wrongIssuer"?origin+"wrong":issuer,["aud"]=variant=="wrongAudience"?client+"-other":variant=="secondary"?client+"-secondary":client,["sub"]="synthetic-subject",["iat"]=now,["nbf"]=now-3600,["exp"]=variant=="expired"?now-900:now+172800};
            if(variant!="noEmail")body["email"]=variant=="nonAdmin"?"reader@example.test":variant=="caseAdmin"?"ADMIN@EXAMPLE.TEST":"admin@example.test";
            if(variant=="uriAdmin"){body["email"]="reader@example.test";body["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress"]="admin@example.test";}
            if(variant=="uriDenial")body["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress"]="reader@example.test";
            var head=B64(Encoding.UTF8.GetBytes(new JsonObject{["alg"]="RS256",["typ"]="JWT",["kid"]=kid}.ToJsonString()));var payload=B64(Encoding.UTF8.GetBytes(body.ToJsonString()));var input=head+"."+payload;
            return input+"."+B64((variant=="badSignature"?wrong:rsa).SignData(Encoding.ASCII.GetBytes(input),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
        }
        var tokens=new JsonObject();foreach(var variant in new[]{"admin","caseAdmin","uriAdmin","nonAdmin","noEmail","uriDenial","expired","wrongIssuer","wrongAudience","badSignature","secondary"})tokens[variant]=Token(variant);
        env.Config["mcpRead"]=new JsonObject{["origin"]=origin,["scope"]="selected-read-tools",["adminEmails"]=" admin@example.test ",["issuer"]=issuer,["clientIds"]=client+"; "+client+"-secondary",["tokens"]=tokens,["jwks"]=new JsonObject{["keys"]=new JsonArray(new JsonObject{["kty"]="RSA",["use"]="sig",["alg"]="RS256",["kid"]=kid,["n"]=B64(publicKey.Modulus!),["e"]=B64(publicKey.Exponent!)})}};
        File.WriteAllText(env.ConfigPath,env.Config.ToJsonString()); // Outside coverage; no DB writes/private signing key persisted.
    }
}

[TestFixture,NonParallelizable,Category("McpReadHttp")]
public sealed class McpReadHttpContractTests
{
    private const string Protocol="2025-03-26";
    private NewsContractEnvironment env=null!;private JsonObject config=null!;private string hash="",baseline="";private IHost? host,peer;private HttpClient client=null!;private Uri origin=null!;
    private readonly ConcurrentQueue<string> receipts=new();private readonly ConcurrentQueue<Exception> failures=new();
    private List<NewsPost> posts=null!;
    private void Frozen()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(env.ConfigPath))),Is.EqualTo(hash));
    private async Task<string> Snapshot(){
        await using var db=new NpgsqlConnection(env.Connection);await db.OpenAsync();var tables=new List<string>();
        await using(var names=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db)){await using var reader=await names.ExecuteReaderAsync();while(await reader.ReadAsync())tables.Add(reader.GetString(0));}
        var all=new JsonObject();foreach(var table in tables){var quoted='"'+table.Replace("\"","\"\"")+'"';await using var cmd=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(r ORDER BY r::text),'[]'::jsonb)::text FROM (SELECT to_jsonb(t) r FROM public."+quoted+" t) q",db);all[table]=JsonNode.Parse((string)(await cmd.ExecuteScalarAsync())!);}
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToJsonString())));
    }
    [OneTimeSetUp]public async Task Start(){
        env=new();hash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_CONFIG_SHA256")!;Assert.That(hash,Does.Match("^[A-F0-9]{64}$"));Frozen();config=env.Config["mcpRead"]!.AsObject();
        Assert.That(config["scope"]!.GetValue<string>(),Is.EqualTo("selected-read-tools"));origin=new Uri(config["origin"]!.GetValue<string>());Assert.That(origin.Scheme,Is.EqualTo("http"));Assert.That(origin.Host,Is.EqualTo("127.0.0.1"));Assert.That(origin.Port,Is.InRange(1025,65535));Assert.That(origin.AbsolutePath,Is.EqualTo("/"));Assert.That(origin.UserInfo+origin.Query+origin.Fragment,Is.Empty);
        Assert.That(config["issuer"]!.GetValue<string>(),Is.EqualTo(origin+"openidc"));var clientIds=config["clientIds"]!.GetValue<string>().Split(new[]{',',';'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);Assert.That(clientIds,Does.Contain("mcp-read-"+env.Run));Assert.That(clientIds,Does.Contain("mcp-read-"+env.Run+"-secondary"));
        baseline=await Snapshot();Assert.That(await env.Snapshot(),Is.EqualTo(env.Config["baselineSnapshot"]!.GetValue<string>()));await using(var db=env.Database())posts=await db.NewsPosts.AsNoTracking().ToListAsync();
        peer=new HostBuilder().ConfigureWebHost(w=>w.UseKestrel(k=>k.Listen(IPAddress.Loopback,origin.Port)).Configure(a=>a.Run(async c=>{
            try{Assert.That(c.Request.Method,Is.EqualTo("GET"));Assert.That(c.Request.QueryString.HasValue,Is.False);Assert.That(c.Request.Headers.Authorization.ToString()+c.Request.Headers.Cookie.ToString(),Is.Empty);var path=c.Request.Path.Value!;receipts.Enqueue(path);
                JsonNode document=path switch {
                    "/openidc/.well-known/openid-configuration"=>new JsonObject{["issuer"]=config["issuer"]!.DeepClone(),["jwks_uri"]=origin+"openidc/.well-known/jwks",["authorization_endpoint"]=origin+"unused-authorize",["token_endpoint"]=origin+"unused-token",["response_types_supported"]=new JsonArray("code"),["subject_types_supported"]=new JsonArray("public"),["id_token_signing_alg_values_supported"]=new JsonArray("RS256")},
                    "/openidc/jwks"=>config["jwks"]!.DeepClone(),"/openidc/.well-known/jwks"=>config["jwks"]!.DeepClone(),_=>throw new InvalidOperationException("Only synthetic metadata/JWKS allowed")};
                c.Response.ContentType="application/json";await c.Response.WriteAsync(document.ToJsonString());
            }catch(Exception e){failures.Enqueue(e);throw;}
        }))).Build();await peer.StartAsync();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if(string.IsNullOrEmpty(target)){
            var settings=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["IdentityUrlBase"]=origin.ToString().TrimEnd('/'),["PublicUrlBase"]=origin.ToString().TrimEnd('/'),["openIdcUrl"]=origin+"openidc",["NewsMcpClientIds"]=string.Join(';',clientIds),["NewsAdminEmails"]=config["adminEmails"]!.GetValue<string>()}).Build();
            Assert.That(Environment.GetEnvironmentVariable("openIdcUrl"),Is.Null.Or.Empty,"Clear ambient override before startup");
            host=new HostBuilder().ConfigureWebHost(w=>w.UseKestrel(k=>k.Listen(IPAddress.Loopback,0)).ConfigureServices(s=>{
                s.AddRouting();s.AddDbContext<WebAppDbContext>(o=>o.UseNpgsql(env.Connection));s.AddScoped<NewsService>();s.AddHttpContextAccessor();var app=new AppSetting(settings);s.AddSingleton(new NewsAdmins(app));
                s.AddDataProtection().UseEphemeralDataProtectionProvider(); // No global key-ring writes; this gate authenticates real Bearer tokens only.
                s.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
                s.AddNewsMcp(app,new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false});
            }).Configure(a=>{a.UseRouting();a.UseAuthentication();a.UseAuthorization();a.UseEndpoints(e=>e.MapNewsMcp());})).Build();await host.StartAsync();target=host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        }
        var address=PublicHttpContractTests.ValidateBaseUrl(target!);client=new(new SocketsHttpHandler{UseProxy=false,UseCookies=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(15)};
    }
    [TearDown]public async Task Preserved(){Frozen();Assert.That(failures,Is.Empty);Assert.That(await Snapshot(),Is.EqualTo(baseline));}
    [OneTimeTearDown]public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}if(peer!=null){await peer.StopAsync();peer.Dispose();}}
    private async Task<HttpResponseMessage> Send(string method,JsonNode? parameters,string? token="admin",int? id=1){
        Frozen();Assert.That(await Snapshot(),Is.EqualTo(baseline));
        Assert.That(method,Is.AnyOf("initialize","notifications/initialized","tools/list","tools/call"));
        if(method=="tools/call")Assert.That(parameters!["name"]!.GetValue<string>(),Is.AnyOf("list_posts","get_post"),"Mutation tool calls forbidden in this gate");
        var body=new JsonObject{["jsonrpc"]="2.0",["method"]=method,["params"]=parameters?.DeepClone()};if(id.HasValue)body["id"]=id.Value;
        using var request=new HttpRequestMessage(HttpMethod.Post,"/mcp"){Content=new StringContent(body.ToJsonString(),Encoding.UTF8,"application/json")};
        request.Headers.Accept.ParseAdd("application/json");request.Headers.Accept.ParseAdd("text/event-stream");request.Headers.Add("MCP-Protocol-Version",Protocol);
        if(token!=null)request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token=="malformed"?"not-a-jwt":config["tokens"]![token]!.GetValue<string>());
        return await client.SendAsync(request);
    }
    private static async Task<JsonObject> Rpc(HttpResponseMessage response){
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);Assert.That(response.Headers.Contains("Mcp-Session-Id"),Is.False,"Actual server configured Stateless=true");
        var text=await response.Content.ReadAsStringAsync();var media=response.Content.Headers.ContentType?.MediaType;Assert.That(media,Is.EqualTo("text/event-stream"));
        // Actual pinned .NET transport observed in reference01f720801b4a4ebcb3571312d78bc08a.
        if(media=="text/event-stream"){var data=text.Split('\n').Where(x=>x.StartsWith("data: ",StringComparison.Ordinal)).Select(x=>x[6..].TrimEnd('\r')).ToArray();Assert.That(data,Has.Length.EqualTo(1));text=data[0];}
        var rpc=JsonNode.Parse(text)!.AsObject();Assert.That(rpc["jsonrpc"]!.GetValue<string>(),Is.EqualTo("2.0"));Assert.That(rpc["id"]!.GetValue<int>(),Is.EqualTo(1));Assert.That(rpc["error"],Is.Null);return rpc["result"]!.AsObject();
    }
    private JsonObject Init()=>new(){["protocolVersion"]=Protocol,["capabilities"]=new JsonObject(),["clientInfo"]=new JsonObject{["name"]="synthetic-contract",["version"]="1"}};
    private async Task Initialize(string token="admin"){
        using var response=await Send("initialize",Init(),token);var result=await Rpc(response);Assert.That(result["protocolVersion"]!.GetValue<string>(),Is.EqualTo(Protocol));
        Assert.That(result["serverInfo"]!["name"]!.GetValue<string>(),Is.EqualTo("passi-news"));Assert.That(result["serverInfo"]!["title"]!.GetValue<string>(),Is.EqualTo("Passi News"));Assert.That(result["serverInfo"]!["version"]!.GetValue<string>(),Is.EqualTo("1.0.0"));Assert.That(result["capabilities"]!["tools"],Is.Not.Null);
        using var initialized=await Send("notifications/initialized",new JsonObject(),token,null);Assert.That((int)initialized.StatusCode,Is.EqualTo(202));Assert.That(await initialized.Content.ReadAsByteArrayAsync(),Is.Empty);
    }
    [TestCase(null,401),TestCase("malformed",401),TestCase("expired",401),TestCase("wrongIssuer",401),TestCase("wrongAudience",401),TestCase("badSignature",401),TestCase("nonAdmin",403),TestCase("noEmail",403),TestCase("uriDenial",403)]
    public async Task RealJwtPolicyDeniesInvalidOrNonAdminIdentity(string? token,int status){using var response=await Send("initialize",Init(),token);Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);if(status==401)Assert.That(response.Headers.WwwAuthenticate.Any(x=>x.Scheme=="Bearer"),Is.True);}
    [TestCase("admin"),TestCase("caseAdmin"),TestCase("uriAdmin"),TestCase("secondary")]public Task RealJwtPolicyAllowsAdministrator(string token)=>Initialize(token);
    [Test]public async Task InitializeLoadsRealOwnedDiscoveryAndJwks(){await Initialize();Assert.That(receipts,Does.Contain("/openidc/.well-known/openid-configuration"));Assert.That(receipts,Does.Contain("/openidc/.well-known/jwks"));}
    [Test]public async Task ToolsListExposesProductionSevenToolNamesAndReadAnnotations(){
        await Initialize();using var response=await Send("tools/list",new JsonObject());var result=await Rpc(response);TestContext.WriteLine("MCP observed tools: "+result.ToJsonString());var tools=result["tools"]!.AsArray();Assert.That(tools.Select(x=>x!["name"]!.GetValue<string>()),Is.EquivalentTo(new[]{"list_posts","get_post","create_post","update_post","publish_post","unpublish_post","delete_post"}));
        foreach(var name in new[]{"list_posts","get_post"})Assert.That(tools.Single(x=>x!["name"]!.GetValue<string>()==name)!["annotations"]!["readOnlyHint"]!.GetValue<bool>(),Is.True);
        var get=tools.Single(x=>x!["name"]!.GetValue<string>()=="get_post")!;Assert.That(get["inputSchema"]!["properties"]!["slug"]!["type"]!.GetValue<string>(),Is.EqualTo("string"));Assert.That(get["inputSchema"]!["required"]!.AsArray().Select(x=>x!.GetValue<string>()),Does.Contain("slug"));
        // Full source-reviewed .NET schema, descriptions/defaults/annotations. Tool enumeration order is not a contract.
        var ordered=new JsonObject{["tools"]=new JsonArray(tools.OrderBy(x=>x!["name"]!.GetValue<string>(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray())};
        Assert.That(result.Select(x=>x.Key),Is.EquivalentTo(new[]{"tools"}));
        Assert.That(JsonNode.DeepEquals(ordered,JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,"mcp-tools-list-reference.v1.json")))),Is.True);
    }
    private static JsonObject Project(NewsPost post,bool body){var value=new JsonObject{["slug"]=post.Slug,["title"]=post.Title,["summary"]=post.Summary,["bodyMarkdown"]=body?post.BodyMarkdown:null,["published"]=post.PublishedAt!=null,["publishedAt"]=JsonSerializer.SerializeToNode(post.PublishedAt),["updatedAt"]=JsonSerializer.SerializeToNode(post.UpdatedAt),["url"]="/news/"+post.Slug};foreach(var key in value.Where(x=>x.Value is null).Select(x=>x.Key).ToArray())value.Remove(key);return value;}
    private static JsonNode TextResult(JsonObject result){Assert.That(result.Select(x=>x.Key),Is.EquivalentTo(new[]{"content"}));var content=result["content"]!.AsArray();Assert.That(content,Has.Count.EqualTo(1));Assert.That(content[0]!.AsObject().Select(x=>x.Key),Is.EquivalentTo(new[]{"type","text"}));Assert.That(content[0]!["type"]!.GetValue<string>(),Is.EqualTo("text"));return JsonNode.Parse(content[0]!["text"]!.GetValue<string>())!;}
    [Test]public async Task ListReadsAllDraftPublishedAndFutureRows(){        await Initialize();using var response=await Send("tools/call",new JsonObject{["name"]="list_posts",["arguments"]=new JsonObject()});var result=await Rpc(response);
        var expected=new JsonArray(posts.OrderByDescending(x=>x.PublishedAt==null).ThenByDescending(x=>x.PublishedAt).ThenByDescending(x=>x.CreatedAt).Select(x=>(JsonNode)Project(x,false)).ToArray());Assert.That(JsonNode.DeepEquals(TextResult(result),expected),Is.True,()=>"Actual MCP list result: "+result.ToJsonString());
    }
    [TestCase("post-00"),TestCase("post-59"),TestCase("post-62")]public async Task GetReadsFullStoredMarkdownIncludingDraft(string slug){
        await Initialize();using var response=await Send("tools/call",new JsonObject{["name"]="get_post",["arguments"]=new JsonObject{["slug"]=slug}});var result=await Rpc(response);Assert.That(JsonNode.DeepEquals(TextResult(result),Project(posts.Single(x=>x.Slug==slug),true)),Is.True,()=>"Actual MCP get result: "+result.ToJsonString());
    }
    [Test]public async Task MissingPostIsToolErrorWithoutMutation(){
        Assert.That(posts.Any(x=>x.Slug=="missing-owned-post"),Is.False);await Initialize();using var response=await Send("tools/call",new JsonObject{["name"]="get_post",["arguments"]=new JsonObject{["slug"]="missing-owned-post"}});var result=await Rpc(response);Assert.That(JsonNode.DeepEquals(result,new JsonObject{["isError"]=true,["content"]=new JsonArray(new JsonObject{["type"]="text",["text"]="An error occurred invoking 'get_post': News post 'missing-owned-post' not found"})}),Is.True,()=>result.ToJsonString());
    }
    private async Task<HttpResponseMessage> Public(string method,string path){using var request=new HttpRequestMessage(new HttpMethod(method),path);request.Headers.Accept.ParseAdd("application/json");return await client.SendAsync(request);}
    [Test]public async Task ProtectedResourceMetadataIsPublicAbsoluteAndStatic(){
        using var response=await Public("GET","/.well-known/oauth-protected-resource/mcp");Assert.That((int)response.StatusCode,Is.EqualTo(200));
        Assert.That(response.Content.Headers.ContentType?.MediaType,Is.EqualTo("application/json"));
        var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(body.Select(x=>x.Key),Is.EquivalentTo(new[]{"resource","authorization_servers","bearer_methods_supported","scopes_supported","resource_name"}));
        Assert.That(body["resource"]!.GetValue<string>(),Is.EqualTo(origin+"mcp"));
        Assert.That(body["authorization_servers"]!.AsArray().Select(x=>x!.GetValue<string>()),Is.EqualTo(new[]{origin+"openidc"}));
        Assert.That(body["bearer_methods_supported"]!.AsArray().Select(x=>x!.GetValue<string>()),Is.EqualTo(new[]{"header"}));
        Assert.That(body["scopes_supported"]!.AsArray().Select(x=>x!.GetValue<string>()),Is.EqualTo(new[]{"openid","profile","email"}));
        Assert.That(body["resource_name"]!.GetValue<string>(),Is.EqualTo("Passi News"));
    }
    [TestCase("GET","/.well-known/oauth-protected-resource")][TestCase("GET","/.well-known/oauth-protected-resource/unknown")][TestCase("HEAD","/.well-known/oauth-protected-resource/mcp/extra")]
    public async Task ProtectedResourceMetadataMatchesWellKnownPrefix(string method,string path){
        using var response=await Public(method,path);Assert.That((int)response.StatusCode,Is.EqualTo(200));Assert.That(response.Content.Headers.ContentType?.MediaType,Is.EqualTo("application/json"));
        var body=await response.Content.ReadAsStringAsync();if(method=="HEAD")Assert.That(body,Is.Empty);else Assert.That(JsonNode.Parse(body)!["resource"]!.GetValue<string>(),Is.EqualTo(origin+"mcp"));
    }
    [TestCase("GET")][TestCase("HEAD")]public async Task ProtectedResourceUnderMcpRootIs404(string method){
        using var response=await Public(method,"/mcp/.well-known/oauth-protected-resource");Assert.That((int)response.StatusCode,Is.EqualTo(404));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
    }
    [Test]public async Task MissingBearerChallengePointsAtProtectedResourceMetadata(){
        using var response=await Send("initialize",Init(),null);Assert.That((int)response.StatusCode,Is.EqualTo(401));
        Assert.That(response.Headers.WwwAuthenticate.Select(x=>x.ToString()),Has.Some.EndsWith("/.well-known/oauth-protected-resource/mcp\""));
    }
    [Test] public async Task InvalidGetArgumentsAreBindingErrorsWithoutMutation()
    {
        var before=await Snapshot();
        foreach(var arguments in new[]{"{}","{\"slug\":{}}","{\"slug\":42}"})
        {
            await Initialize();
            using var response=await Send("tools/call",new JsonObject{["name"]="get_post",["arguments"]=JsonNode.Parse(arguments)});
            var result=await Rpc(response);
            Assert.That(JsonNode.DeepEquals(result,new JsonObject{["isError"]=true,["content"]=new JsonArray(new JsonObject{["type"]="text",["text"]="An error occurred invoking 'get_post'."})}),Is.True,()=>result.ToJsonString());
            Assert.That(await Snapshot(),Is.EqualTo(before));
        }
    }

}

