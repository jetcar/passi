// Frozen .NET reference: mailler-auth-parity-ea70fb57f60f403ab31aeae8bba78d08; Rust pair pending.
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailler.Api.Configuration;
using Mailler.Api.Controllers;
using Mailler.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using NUnit.Framework;
namespace BackendContractTests;

[TestFixture,NonParallelizable,Category("MaillerAuthBoundaryHttp")]
public sealed class MaillerAuthBoundaryHttpContractTests
{
    private MaillerReadEnvironment env=null!;
    private JsonObject config=null!;
    private string configHash=null!;
    private IWebHost? host;
    private HttpClient client=null!;
    [OneTimeSetUp] public async Task Start()
    {
        env=new();configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_CONFIG_SHA256")!;
        Assert.That(configHash,Does.Match("^[A-F0-9]{64}$"));Frozen();
        config=JsonNode.Parse(File.ReadAllText(env.ConfigPath))!.AsObject();
        Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));
        Assert.That(config["applicationName"]!.GetValue<string>(),Is.EqualTo("Mailler.Api"));
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target))
        {
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services=>{
                env.Services(services);
                // Explicit unconfigured OIDC branch. No remote handler/provider is registered.
                services.AddSingleton(new RuntimeOptions{FrontendUrl="http://127.0.0.1:49199",DisableSmtpListener=true,AutoMigrate=false});
                services.AddScoped<AppUrlBuilder>();
                services.AddControllers().AddJsonOptions(o=>o.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower)
                    .ConfigureApplicationPartManager(parts=>{parts.ApplicationParts.Clear();parts.ApplicationParts.Add(new AssemblyPart(typeof(AuthController).Assembly));parts.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{
                app.Use(async(context,next)=>{
                    if(context.Request.Method!="GET" || (context.Request.Path!="/auth/login"&&context.Request.Path!="/auth/logout"&&context.Request.Path!="/auth/me"))throw new InvalidOperationException("Auth boundary route escape");
                    await next();
                });
                app.UseRouting();app.UseAuthentication();app.UseAuthorization();app.UseEndpoints(e=>e.MapControllers());
            }).Build();
            await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(15)};
    }
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>
    {public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature feature){foreach(var t in feature.Controllers.Where(t=>t!=typeof(AuthController).GetTypeInfo()).ToArray())feature.Controllers.Remove(t);}}
    private void Frozen()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(env.ConfigPath))),Is.EqualTo(configHash));
    private void Preserved(){Frozen();Assert.That(JsonNode.DeepEquals(env.Snapshot(),config["snapshot"]),Is.True,"All public rows and persisted keys unchanged");}
    [SetUp] public void Before()=>Preserved();
    [TearDown] public void After()=>Preserved();
    private async Task<HttpResponseMessage> Get(string path,string? identity)
    {
        Assert.That(path.Split('?')[0],Is.AnyOf("/auth/login","/auth/logout","/auth/me"));Preserved();
        using var request=new HttpRequestMessage(HttpMethod.Get,path);
        if(identity!=null)request.Headers.TryAddWithoutValidation("Cookie",identity=="tampered"?config["cookieName"]!.GetValue<string>()+"=bad":config["cookies"]![identity]!.GetValue<string>());
        return await client.SendAsync(request);
    }
    private static async Task<JsonNode> Json(HttpResponseMessage response,int status)
    {
        Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Headers.Location,Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }
    [TestCase("",null),TestCase("","owner"),TestCase("?rememberFor30Days=true",null),TestCase("?rememberFor30Days=true","owner")]
    [TestCase("?rememberFor30Days=false",null),TestCase("?rememberFor30Days=false","owner"),TestCase("?rememberFor30Days=TRUE",null),TestCase("?rememberFor30Days=TRUE","owner")]
    public async Task UnconfiguredLoginRemainsUnavailable(string query,string? identity)
    {
        using var response=await Get("/auth/login"+query,identity);
        Assert.That(JsonNode.DeepEquals(await Json(response,503),new JsonObject{["error"]="OIDC is not configured"}),Is.True);
        Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);Preserved();
    }
    [TestCase(null),TestCase("owner"),TestCase("tampered"),TestCase("expired"),TestCase("unresolved")]
    public async Task PublicLogoutOnlyExpiresAuthenticationCookie(string? identity)
    {
        using var response=await Get("/auth/logout",identity);
        Assert.That(JsonNode.DeepEquals(await Json(response,200),new JsonObject{["message"]="Logged out successfully"}),Is.True);
        var header=SetCookieHeaderValue.Parse(response.Headers.GetValues("Set-Cookie").Single());
        Assert.That(header.Name.ToString(),Is.EqualTo(config["cookieName"]!.GetValue<string>()));Assert.That(header.Value.ToString(),Is.Empty);
        Assert.That(header.Expires,Is.EqualTo(DateTimeOffset.UnixEpoch));Assert.That(header.Path.ToString(),Is.EqualTo("/"));
        Assert.That(header.HttpOnly,Is.True);Assert.That(header.Secure,Is.False);Assert.That(header.SameSite,Is.EqualTo(Microsoft.Net.Http.Headers.SameSiteMode.Lax));
        Assert.That(header.Domain.HasValue,Is.False);Assert.That(header.MaxAge,Is.Null);Preserved();
    }
    [Test] public async Task LogoutDoesNotRevokePreviouslyIssuedTicket()
    {
        using var before=await Get("/auth/me","owner");var identity=await Json(before,200);
        Assert.That(identity["authenticated"]!.GetValue<bool>(),Is.True);
        using var logout=await Get("/auth/logout","owner");await Json(logout,200);
        using var replay=await Get("/auth/me","owner");Assert.That(JsonNode.DeepEquals(await Json(replay,200),identity),Is.True);
        using var anonymous=await Get("/auth/me",null);Assert.That(JsonNode.DeepEquals(await Json(anonymous,401),new JsonObject{["authenticated"]=false}),Is.True);Preserved();
    }
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}}
}
