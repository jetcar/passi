// Shared selected-host logout reference with actual Startup-observed memory cache.
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using RestSharp;
using Services;
using WebApp.Controllers;
using WebApp.News;
using WebApp.Services;

namespace BackendContractTests;
[TestFixture,NonParallelizable,Category("WebLogoutHttp")]
public sealed partial class WebLogoutHttpContractTests
{
    private NewsContractEnvironment env=null!;private JsonObject settings=null!;
    private string snapshot=null!,authName=null!,csrfName=null!;
    private IWebHost? host;private HttpClient client=null!;
    private readonly FieldInfo restField=typeof(MyRestClient).GetField("_client",BindingFlags.NonPublic|BindingFlags.Static)!;
    private object? priorRest;private RestClient? ownedRest;private bool replacedRest;private int outbound;

    // Actual Startup resolves this provider: diagnostic 045abfda2dfd4111a0624a07f81c822f.
    // Explicit registration reproduces the observed real provider in the selected host.
    static void RegisterObservedOrApprovedRealCache(IServiceCollection services) => services.AddDistributedMemoryCache();

    [OneTimeSetUp]public async Task Start()
    {
        env=new();settings=env.Config["context"]!.AsObject();snapshot=env.Config["baselineSnapshot"]!.GetValue<string>();
        Assert.That(settings["applicationName"]!.GetValue<string>(),Is.EqualTo("WebApp"));
        authName=settings["authCookieName"]!.GetValue<string>();csrfName=settings["csrfCookieName"]!.GetValue<string>();
        Assert.That(authName,Is.EqualTo(".AspNetCore.Cookies"));await State();
        Assert.That(Environment.GetEnvironmentVariable("PassiUrl"),Is.Null.Or.Empty);
        Assert.That(Environment.GetEnvironmentVariable("openIdcUrl"),Is.Null.Or.Empty);
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            var setup=new ServiceCollection();RegisterObservedOrApprovedRealCache(setup);
            Assert.That(setup.Any(x=>x.ServiceType==typeof(IDistributedCache)),Is.True,
                "Run actual Startup diagnostic first; no cache provider approved/registered for selected host.");
            var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
                ["NewsAdminEmails"]=NewsContextServices.AdminEmail,["PassiUrl"]="http://127.0.0.1:49191",["openIdcUrl"]="http://127.0.0.1:49191/openidc"
            }).Build();
            var settingsObject=new AppSetting(configuration){PrefferAppsettingFile=true};
            // Actual transport boundary tripwire, never an outbound socket/provider.
            // Restored even on setup failure; no global trust/certificate changes.
            priorRest=restField.GetValue(null);ownedRest=new RestClient(new RestClientOptions("http://127.0.0.1:49191"){
                ConfigureMessageHandler=_=>new NoOutbound(()=>Interlocked.Increment(ref outbound))});
            restField.SetValue(null,ownedRest);replacedRest=true;
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(s=>{
                foreach(var descriptor in setup)s.Add(descriptor);
                NewsContextServices.Add(s,env);s.AddSingleton(settingsObject);s.AddScoped<NewsService>();s.AddSingleton<NewsAdmins>();s.AddSingleton<NewsReactionRateLimiter>();
                s.AddSingleton<Google.Cloud.Diagnostics.Common.IManagedTracer>(Google.Cloud.Diagnostics.Common.NullManagedTracer.Instance);
                s.AddSingleton<IMyRestClient,MyRestClient>();s.AddSingleton<IOidcClient,OidcClient>();
                s.AddMvc(o=>{o.EnableEndpointRouting=false;o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());})
                    .ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(AuthenticationController).Assembly));p.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{
                app.UseCookiePolicy(new CookiePolicyOptions{Secure=CookieSecurePolicy.Always});app.UseAuthentication();app.UseMiddleware<CorrelationIdMiddleware>();app.UseMvc();
            }).Build();await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{UseCookies=false,UseProxy=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(30)};
    }
    private sealed class NoOutbound(Action attempted):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){attempted();return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest){Content=new StringContent("unexpected synthetic transport call")});}}
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>
    {public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature f){foreach(var t in f.Controllers.Where(x=>x!=typeof(AuthenticationController).GetTypeInfo()&&x!=typeof(WebApp.Controllers.ApiController).GetTypeInfo()&&x!=typeof(NewsController).GetTypeInfo()).ToArray())f.Controllers.Remove(t);}}
    private string? Auth(string? identity)=>identity==null?null:identity=="malformed"?"invalid":settings["cookies"]![identity]!.GetValue<string>();
    private async Task State(){Assert.That(await env.Snapshot(),Is.EqualTo(snapshot));Assert.That(outbound,Is.Zero,"Logout must not call provider/session transport");}
    private async Task<(string Token,string Cookie)> Pair(string? identity)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"/api/news/context");if(Auth(identity) is {} auth)request.Headers.TryAddWithoutValidation("Cookie",authName+"="+auth);
        using var response=await client.SendAsync(request);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));
        var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!;var cookie=response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];Assert.That(cookie,Does.StartWith(csrfName+"="));await State();return(body["csrfToken"]!.GetValue<string>(),cookie);
    }
    private async Task Logged(string? identity,bool expected)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"/api/userloggedin");if(Auth(identity) is {} auth)request.Headers.TryAddWithoutValidation("Cookie",authName+"="+auth);
        using var response=await client.SendAsync(request);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo(expected?"true":"false"));await State();
    }
    [OneTimeTearDown]public async Task Stop(){try{client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}}finally{if(replacedRest)restField.SetValue(null,priorRest);ownedRest?.Dispose();}}
}
