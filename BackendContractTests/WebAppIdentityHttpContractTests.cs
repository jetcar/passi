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

[TestFixture, NonParallelizable, Category("WebAppIdentityHttp")]
public sealed class WebAppIdentityHttpContractTests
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
        { foreach (var type in feature.Controllers.Where(t => t != typeof(WebApp.Controllers.ApiController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    [TestCase("anonymous")]
    [TestCase("malformed")]
    [TestCase("expired")]
    [TestCase("unauthenticated")]
    [TestCase("admin")]
    [TestCase("member")]
    [TestCase("ordered")]
    [TestCase("emptyAuthenticated")]
    [TestCase("firstUnauthenticated")]
    [TestCase("firstAuthenticated")]
    [TestCase("customAuthentication")]
    public Task CookieIdentityProjection(string variant) => Verify(variant);

    [TestCase("application/json")]
    [TestCase("text/json")]
    [TestCase("application/xml")]
    [TestCase("*/*")]
    public Task Negotiation(string accept) => Verify("ordered", accept: accept);

    [TestCase("/API/USERINFO", "/API/USERLOGGEDIN")]
    [TestCase("/api/userinfo/", "/api/userloggedin/")]
    [TestCase("/api/userinfo?ignored=1", "/api/userloggedin?ignored=1")]
    public Task Routes(string info, string logged) => Verify("ordered", info: info, logged: logged);

    [TestCase("POST", "/api/userinfo")]
    [TestCase("PUT", "/api/userinfo")]
    [TestCase("POST", "/api/userloggedin")]
    [TestCase("PUT", "/api/userloggedin")]
    public async Task UnsupportedMethod(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }
    [Test]
    public async Task CookieNameCaseAndLastDuplicate()
    {
        await Verify("ordered", cookieOverride: authCookieName.ToUpperInvariant() + "=" + Cookie("ordered"));
        await Verify("malformed", cookieOverride: authCookieName + "=" + Cookie("ordered") + "; " + authCookieName + "=not-a-cookie");
        await Verify("ordered", cookieOverride: authCookieName + "=not-a-cookie; " + authCookieName + "=" + Cookie("ordered"));
    }
    private string? Cookie(string variant) => variant switch {
        "anonymous" => null, "malformed" => "not-a-cookie",
        "expired" or "unauthenticated" or "admin" or "member" => settings["cookies"]![variant]!.GetValue<string>(),
        _ => env.Config["identityCookies"]![variant]!.GetValue<string>()
    };
    private async Task Verify(string variant, string? accept = null, string info = "/api/userinfo", string logged = "/api/userloggedin", string? cookieOverride = null)
    {
        var authenticated = variant is not ("anonymous" or "malformed" or "expired" or "unauthenticated" or "firstUnauthenticated");
        var claims = variant switch {
            "admin" => new[] { (ClaimTypes.NameIdentifier, "news-admin"), (ClaimTypes.Email, NewsContextServices.AdminEmail) },
            "member" => new[] { (ClaimTypes.NameIdentifier, "news-member"), (ClaimTypes.Email, "member@news.example.test") },
            "ordered" => WebAppIdentityPreparationTests.OrderedClaims,
            "firstAuthenticated" => new[] { ("first", "visible") },
            "customAuthentication" => new[] { ("custom:name", "custom identity") },
            _ => Array.Empty<(string, string)>()
        };
        foreach (var (path, isInfo) in new[] { (info, true), (logged, false) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            var cookie = cookieOverride ?? (Cookie(variant) is { } value ? authCookieName + "=" + value : null);
            if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", "webapp-identity-" + env.Run);
            using var response = await client.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), raw);
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(accept == "text/json" ? "text/json; charset=utf-8" : "application/json; charset=utf-8"));
            Assert.That(response.Headers.Location, Is.Null);
            Assert.That(response.Headers.CacheControl, Is.Null);
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("webapp-identity-" + env.Run));
            var expected = isInfo ? JsonSerializer.SerializeToNode(claims.Select(c => new { type = c.Item1, value = c.Item2 })) : JsonValue.Create(authenticated);
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(raw), expected), Is.True, "Actual: " + raw + " Expected: " + expected);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
    }
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}verifier?.Dispose();}
}

[TestFixture, NonParallelizable, Category("WebAppIdentityPreparation")]
public sealed class WebAppIdentityPreparationTests
{
    internal static readonly (string, string)[] OrderedClaims = [
        ("sub", "synthetic-user"), (ClaimTypes.Name, "Name <&> é😀"), ("role", "reader"),
        ("role", "writer"), ("Role", "case-distinct"), ("empty", ""),
        ("custom", "{\"looks\":\"json\"}"), (ClaimTypes.Email, "identity@example.test"),
        ("line", "one\ntwo\tthree"), ("role", "reader")
    ];
    [Test]
    public async Task PrepareAdditionalRealCookieIdentities()
    {
        var env = new NewsContractEnvironment();
        Assert.That(env.Config["identityCookies"], Is.Null);
        var before = await env.Snapshot();
        var services = new ServiceCollection(); NewsContextServices.Add(services, env);
        using var provider = services.BuildServiceProvider(); var format = NewsContextServices.Format(provider);
        var principals = new Dictionary<string, ClaimsPrincipal> {
            ["ordered"] = new(new ClaimsIdentity(OrderedClaims.Select(c => new Claim(c.Item1, c.Item2, ClaimValueTypes.String, "https://identity.example.test")), "Cookies")),
            ["emptyAuthenticated"] = new(new ClaimsIdentity([], "Cookies")),
            ["firstUnauthenticated"] = new(new[] { new ClaimsIdentity([new Claim("first", "hidden")]), new ClaimsIdentity([new Claim("second", "also hidden")], "Cookies") }),
            ["firstAuthenticated"] = new(new[] { new ClaimsIdentity([new Claim("first", "visible")], "Cookies"), new ClaimsIdentity([new Claim("second", "hidden")], "Cookies") }),
            ["customAuthentication"] = new(new ClaimsIdentity([new Claim("custom:name", "custom identity")], "synthetic-custom", "custom:name", "custom:role"))
        };
        var cookies = new JsonObject();
        foreach (var (name, principal) in principals)
            cookies[name] = format.Protect(new AuthenticationTicket(principal, new AuthenticationProperties {
                IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1), AllowRefresh = false
            }, "Cookies"));
        Assert.That(await env.Snapshot(), Is.EqualTo(before));
        env.Config["identityCookies"] = cookies;
        File.WriteAllText(env.ConfigPath, env.Config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
