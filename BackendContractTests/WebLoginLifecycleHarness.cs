// Shared HTTP contract with the actual observed MemoryDistributedCache provider.
// Startup diagnostic observed the real provider; no Redis or cache introspection.
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Google.Cloud.Diagnostics.Common;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using RestSharp;
using Services;
using WebApp.Services;
using AuthController=WebApp.Controllers.AuthenticationController;
using UserController=WebApp.Controllers.ApiController;

namespace BackendContractTests;
[TestFixture,NonParallelizable,Category("WebLoginLifecycleHttp")]
public sealed partial class WebLoginLifecycleHttpContractTests
{
    private NewsContractEnvironment env=null!;
    private JsonObject config=null!;
    private string configPath="",configHash="",baseline="",journal="",cookieName="";
    private Uri upstream=null!,address=null!;
    private IHost? provider,host;
    private ServiceProvider services=null!;
    private X509Certificate2 tls=null!,proofCertificate=null!;
    private RSA proofKey=null!;
    private readonly Dictionary<string,string?> saved=new();
    private static readonly FieldInfo RestField=typeof(MyRestClient).GetField("_client",BindingFlags.NonPublic|BindingFlags.Static)!;
    private object? previousRest; private bool restReplaced;
    private readonly ConcurrentQueue<Receipt> receipts=new();
    private readonly ConcurrentQueue<Exception> providerFailures=new();
    private readonly Dictionary<string,Plan> plans=new();
    private readonly Dictionary<string,Login> owned=new();
    private string discoveryMode="normal";
    private sealed record Receipt(string Method,string Path,string Body,string ContentType,string Authorization,string Trace);
    private sealed record Login(string State,string Nonce,string Challenge,string Return,string Redirect);
    private sealed record Plan(Login Login,string Code,string Session,string Mode,string Jwt,string PublicCertificate,string Signature);
    private static string B64(byte[] value)=>Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static Uri LocalHttps(string value)
    {
        var uri=new Uri(value);Assert.That(uri.Scheme,Is.EqualTo("https"));Assert.That(uri.Host,Is.EqualTo("127.0.0.1"));
        Assert.That(uri.Port,Is.GreaterThan(1024));Assert.That(uri.UserInfo+uri.Query+uri.Fragment,Is.Empty);return uri;
    }
    private string FileInEvidence(string name)
    {
        var path=Path.GetFullPath(config[name]!.GetValue<string>());var root=Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        Assert.That(Path.GetDirectoryName(path),Is.EqualTo(root));Assert.That(new FileInfo(path).Length,Is.InRange(1,65536));return path;
    }
    [OneTimeSetUp] public async Task Start()
    {
        configPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_WEB_LOGIN_CONFIG")??"";
        if(configPath.Length==0)Assert.Ignore("Explicit prepared Web login selected-host contract required.");
        // Fail before allocating resources if the actual cache prerequisite has not
        // been observed and this real adapter has not been explicitly selected.
        config=JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        Assert.That(config["adapter"]!.GetValue<string>(),Is.EqualTo("startup-observed-memory"));
        Assert.That(config["scope"]!.GetValue<string>(),Is.EqualTo("fresh-owned-login-state-only"));
        var diagnostic=FileInEvidence("cacheDiagnosticPath");
        Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(diagnostic))),Is.EqualTo(config["cacheDiagnosticSha256"]!.GetValue<string>()));
        Assert.That(config["cachePrerequisiteResolved"]!.GetValue<bool>(),Is.True,"Actual Startup diagnostic must be retained");
        env=new NewsContractEnvironment();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));
        baseline=env.Config["baselineSnapshot"]!.GetValue<string>();Assert.That(await env.Snapshot(),Is.EqualTo(baseline));
        cookieName=env.Config["context"]!["authCookieName"]!.GetValue<string>();
        upstream=LocalHttps(config["providerUrl"]!.GetValue<string>());Assert.That(upstream.AbsolutePath,Is.EqualTo("/"));
        tls=X509CertificateLoader.LoadPkcs12FromFile(FileInEvidence("tlsPfxPath"),config["tlsPassword"]!.GetValue<string>());
        Assert.That(tls.GetCertHashString(HashAlgorithmName.SHA256),Is.EqualTo(config["tlsSha256"]!.GetValue<string>()));
        proofKey=RSA.Create();proofKey.ImportFromPem(File.ReadAllText(FileInEvidence("proofKeyPath")));
        proofCertificate=X509CertificateLoader.LoadCertificate(File.ReadAllBytes(FileInEvidence("proofCertPath")));
        Assert.That(proofKey.ExportSubjectPublicKeyInfo(),Is.EqualTo(proofCertificate.GetRSAPublicKey()!.ExportSubjectPublicKeyInfo()));
        var registrations=new ServiceCollection();NewsContextServices.Add(registrations,env);
        services=registrations.BuildServiceProvider();
        journal=Path.Combine(Path.GetDirectoryName(configPath)!,"login-receipts-"+Guid.NewGuid().ToString("N")+".jsonl");
        configHash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(configPath)));
        provider=new HostBuilder().ConfigureWebHost(w=>w.UseKestrel(k=>k.Listen(IPAddress.Loopback,upstream.Port,l=>l.UseHttps(tls))).Configure(a=>a.Run(Serve))).Build();
        await provider.StartAsync();
        foreach(var name in new[]{"openIdcUrl","PassiUrl","ClientId","ClientSecret"})saved[name]=Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable("openIdcUrl",new Uri(upstream,"openidc").ToString());
        Environment.SetEnvironmentVariable("PassiUrl",new Uri(upstream,"passiapi/").ToString());
        Environment.SetEnvironmentVariable("ClientId","web-login-"+env.Run);Environment.SetEnvironmentVariable("ClientSecret","synthetic-unused-secret");
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if(string.IsNullOrEmpty(target))
        {
            previousRest=RestField.GetValue(null);restReplaced=true;
            RestField.SetValue(null,new RestClient(new RestClientOptions(new Uri(upstream,"passiapi/")){ConfigureMessageHandler=_=>new OriginOnly(upstream,tls)}));
            var settings=new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>()).Build()){PrefferAppsettingFile=true};
            host=new HostBuilder().ConfigureWebHost(w=>w.UseKestrel(k=>k.Listen(IPAddress.Loopback,0,l=>l.UseHttps(tls))).ConfigureServices(s=>{
                NewsContextServices.Add(s,env);s.AddDistributedMemoryCache();s.AddSession();s.AddSingleton(settings);
                s.AddSingleton<IMyRestClient>(_=>new MyRestClient(settings,NullManagedTracer.Instance));s.AddSingleton<IOidcClient,OidcClient>();
                s.AddMvc(o=>{o.EnableEndpointRouting=false;o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());})
                 .ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(AuthController).Assembly));p.FeatureProviders.Add(new OnlyControllers());});
            }).Configure(a=>{a.UseCookiePolicy(new CookiePolicyOptions{Secure=CookieSecurePolicy.Always});a.UseSession();a.UseAuthentication();a.UseMiddleware<CorrelationIdMiddleware>();a.UseMvc();})).Build();
            await host.StartAsync();Assert.That(host.Services.GetRequiredService<IDistributedCache>().GetType(),Is.EqualTo(typeof(Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache)));address=new Uri(host.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address=LocalHttps(target);

    }
    private sealed class OnlyControllers:IApplicationFeatureProvider<ControllerFeature>
    {public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature feature){foreach(var c in feature.Controllers.Where(t=>t!=typeof(AuthController).GetTypeInfo()&&t!=typeof(UserController).GetTypeInfo()).ToArray())feature.Controllers.Remove(c);}}
    private sealed class OriginOnly:DelegatingHandler
    {
        private readonly Uri origin;
        internal OriginOnly(Uri origin,X509Certificate2 cert){this.origin=origin;InnerHandler=new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,ServerCertificateCustomValidationCallback=(_,c,_,_)=>c!=null&&c.GetCertHashString(HashAlgorithmName.SHA256)==cert.GetCertHashString(HashAlgorithmName.SHA256)};}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)
        {if(request.RequestUri!.GetLeftPart(UriPartial.Authority)!=origin.GetLeftPart(UriPartial.Authority))throw new InvalidOperationException("Unowned outbound origin");return base.SendAsync(request,cancel);}
    }
    private readonly Dictionary<HttpClient,CookieContainer> browsers=new();
    private HttpClient Browser()
    {
        var jar=new CookieContainer();var browser=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,CookieContainer=jar,ServerCertificateCustomValidationCallback=(_,c,_,_)=>c!=null&&c.GetCertHashString(HashAlgorithmName.SHA256)==tls.GetCertHashString(HashAlgorithmName.SHA256)}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(25)};
        browsers.Add(browser,jar);return browser;
    }
    private string ReadCookie(HttpClient browser)
    {
        var http=new DefaultHttpContext();http.Request.Headers.Cookie=browsers[browser].GetCookieHeader(address);
        return new Microsoft.AspNetCore.Authentication.Cookies.ChunkingCookieManager().GetRequestCookie(http,cookieName)!;
    }
    [SetUp] public void Before(){Assert.That(providerFailures,Is.Empty,"Prior provider assertions must not be hidden by HTTP500");receipts.Clear();discoveryMode="normal";}
    [TearDown] public async Task After(){Assert.That(providerFailures.Select(e=>e.ToString()),Is.Empty,"Provider verification failed independently of application HTTP status");Assert.That(await env.Snapshot(),Is.EqualTo(baseline));Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(configPath))),Is.EqualTo(configHash));}
    private async Task Serve(HttpContext h)
    {
        try { await ServeChecked(h); }
        catch(Exception error)
        {
            // Kestrel would translate assertion failures to HTTP500, which some
            // negative app cases expect. Retain them as independent test failures.
            providerFailures.Enqueue(error);
            throw;
        }
    }
    private async Task ServeChecked(HttpContext h)
    {
        using var r=new StreamReader(h.Request.Body);var body=await r.ReadToEndAsync();var path=h.Request.Path.Value!;
        var receipt=new Receipt(h.Request.Method,path+h.Request.QueryString,body,h.Request.ContentType??"",h.Request.Headers.Authorization.ToString(),h.Request.Headers["custom_trace_id"].ToString());receipts.Enqueue(receipt);
        await File.AppendAllTextAsync(journal,JsonSerializer.Serialize(receipt)+Environment.NewLine);
        h.Response.ContentType="application/json";
        if(path=="/openidc/.well-known/openid-configuration")
        {
            Assert.That(h.Request.Method,Is.EqualTo("GET"));h.Response.StatusCode=discoveryMode=="400"?400:200;
            await h.Response.WriteAsync(discoveryMode=="400"?"synthetic discovery rejected":JsonSerializer.Serialize(discoveryMode=="missing"?new Dictionary<string,string>{{"token_endpoint",new Uri(upstream,"openidc/token").ToString()}}:new Dictionary<string,string>{{"authorization_endpoint",new Uri(upstream,"openidc/authorize").ToString()},{"token_endpoint",new Uri(upstream,"openidc/token").ToString()},{"jwks_uri",new Uri(upstream,"openidc/jwks").ToString()}}));return;
        }
        if(path=="/openidc/token")
        {
            Assert.That(h.Request.Method,Is.EqualTo("POST"));Assert.That(h.Request.Headers.Authorization.ToString(),Is.Empty);
            var form=QueryHelpers.ParseQuery(body);Assert.That(form.Keys,Is.EquivalentTo(new[]{"grant_type","code","redirect_uri","client_id","code_verifier"}));
            Assert.That(plans.TryGetValue(form["code"].ToString(),out var p),Is.True,"Only an owned code may be exchanged");
            Assert.That(form["grant_type"].ToString(),Is.EqualTo("authorization_code"));Assert.That(form["redirect_uri"].ToString(),Is.EqualTo(p!.Login.Redirect));
            Assert.That(form["client_id"].ToString(),Is.EqualTo("web-login-"+env.Run));Assert.That(form["code_verifier"].ToString(),Does.Match("^[A-Za-z0-9_-]{58}$"));Assert.That(B64(SHA256.HashData(Encoding.UTF8.GetBytes(form["code_verifier"].ToString()))),Is.EqualTo(p.Login.Challenge));
            if(p.Mode=="token400"){h.Response.StatusCode=400;await h.Response.WriteAsync("synthetic token rejection");return;}
            if(p.Mode=="malformed"){await h.Response.WriteAsync("{");return;}
            var token=new Dictionary<string,object>{{"access_token","access-"+p.Code},{"expires_in",3600},{"token_type","Bearer"}};
            ApplyBoundaryTokenFields(p,token);
            if(p.Mode!="missing-id")token["id_token"]=p.Jwt;if(p.Mode!="no-refresh")token["refresh_token"]="refresh-"+p.Code;
            await h.Response.WriteAsync(JsonSerializer.Serialize(token));return;
        }
        if(path=="/passiapi/api/Auth/session")
        {
            Assert.That(h.Request.Method,Is.EqualTo("GET"));var p=plans.Values.Single(x=>x.Session==h.Request.Query["sessionId"].ToString());
            Assert.That(h.Request.Query.Keys,Is.EquivalentTo(new[]{"sessionId","thumbprint","username"}));Assert.That(h.Request.Query["username"].ToString(),Is.EqualTo("owned-sub"));Assert.That(h.Request.Query["thumbprint"].ToString(),Is.EqualTo("owned-thumb"));
            h.Response.StatusCode=p.Mode=="session400"?400:200;
            await h.Response.WriteAsync(p.Mode=="session400"?"synthetic no session":JsonSerializer.Serialize(new{publicCert=p.PublicCertificate,signedHash=p.Signature,randomString="not-the-login-nonce"}));return;
        }
        h.Response.StatusCode=400;await h.Response.WriteAsync("Unowned path");Assert.Fail("Unexpected provider path "+path);
    }
    [OneTimeTearDown] public async Task Stop()
    {
        try{if(host!=null){await host.StopAsync();host.Dispose();}if(provider!=null){await provider.StopAsync();provider.Dispose();}}
        finally{if(restReplaced){var ownedRest=RestField.GetValue(null);RestField.SetValue(null,previousRest);(ownedRest as IDisposable)?.Dispose();}foreach(var kv in saved)Environment.SetEnvironmentVariable(kv.Key,kv.Value);services?.Dispose();tls?.Dispose();proofCertificate?.Dispose();proofKey?.Dispose();}
    }
}





