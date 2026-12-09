using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Services;
using WebApp;
using WebApp.Controllers;
using WebApp.News;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("WebAppStatusHttp")]
public sealed class WebAppStatusHttpContractTests
{
    private NewsContractEnvironment env = null!;
    private JsonObject settings = null!;
    private string snapshot = null!, csrfCookieName = null!, authCookieName = null!;
    private IWebHost? host;
    private HttpClient client = null!;
    private ServiceProvider verifier = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        env = new NewsContractEnvironment(); settings = env.Config["context"]!.AsObject();
        Assert.That(settings["applicationName"]!.GetValue<string>(), Is.EqualTo("WebApp"));
        Assert.That(settings["keySource"]!.GetValue<string>(), Is.EqualTo("database"));
        Assert.That(settings["scheme"]!.GetValue<string>(), Is.EqualTo("Cookies"));
        Assert.That(settings["adminEmails"]!.GetValue<string>(), Is.EqualTo(NewsContextServices.AdminEmail));
        snapshot = env.Config["baselineSnapshot"]!.GetValue<string>();
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        csrfCookieName = settings["csrfCookieName"]!.GetValue<string>(); authCookieName = settings["authCookieName"]!.GetValue<string>();
        Assert.That(authCookieName, Is.EqualTo(".AspNetCore.Cookies"));
        Assert.That(csrfCookieName, Does.StartWith(".AspNetCore.Antiforgery."));
        var registrations = new ServiceCollection(); NewsContextServices.Add(registrations, env);
        verifier = registrations.BuildServiceProvider();
        Assert.That(verifier.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name, Is.EqualTo(csrfCookieName));
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var appSettings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["NewsAdminEmails"] = NewsContextServices.AdminEmail }).Build()) { PrefferAppsettingFile = true };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services => {
                NewsContextServices.Add(services, env);
                services.AddSingleton(appSettings); services.AddScoped<NewsService>(); services.AddSingleton<NewsAdmins>();
                services.AddSingleton<NewsReactionRateLimiter>();
                services.AddMvc(o => { o.EnableEndpointRouting = false; o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()); })
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(NewsController).Assembly)); parts.FeatureProviders.Add(new OnlyNews()); });
            }).Configure(app => {
                app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
                app.UseAuthentication(); app.UseMiddleware<CorrelationIdMiddleware>(); app.UseMvc();
            }).Build();
            await host.StartAsync(); address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
    }
    private sealed class OnlyNews : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(t => t != typeof(WebApp.Controllers.StatusController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    // PROVISIONAL: exact literals must pass the real .NET controller first.
    [TestCase("anonymous")][TestCase("malformed")][TestCase("expired")]
    [TestCase("unauthenticated")][TestCase("admin")][TestCase("member")]
    public Task PublicStatusDoesNotRequireAuthentication(string identity) => VerifyStatus(identity);

    [TestCase("application/json")][TestCase("application/xml")][TestCase("text/json")]
    public Task EmptyStatusIgnoresAccept(string accept) => VerifyStatus("anonymous", accept: accept);

    [TestCase("/API/STATUS/")][TestCase("/api/Status?ignored=x&ignored=y")]
    public Task StatusRouteAndIgnoredQuery(string path) => VerifyStatus("anonymous", path: path);

    [TestCase("POST")][TestCase("PUT")][TestCase("DELETE")][TestCase("OPTIONS")]
    public async Task UnsupportedMethodsNeverReachStatus(string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/api/Status");
        request.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" + settings["cookies"]!["admin"]!.GetValue<string>());
        using var response = await client.SendAsync(request);
        // Legacy MVC routing unlike endpoint-routing may produce404; capture .NET first.
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }

    private async Task VerifyStatus(string identity, string path = "/api/Status", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (identity != "anonymous") request.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" +
            (identity == "malformed" ? "not-a-cookie" : settings["cookies"]![identity]!.GetValue<string>()));
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "webapp-status-" + env.Run);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.CacheControl, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("webapp-status-" + env.Run));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client?.Dispose();
        if (host != null) { await host.StopAsync(); host.Dispose(); }
        verifier?.Dispose();
    }
}
