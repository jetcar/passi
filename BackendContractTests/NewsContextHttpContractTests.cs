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

internal static class NewsContextServices
{
    internal const string AdminEmail = "admin@news.example.test";
    internal static void Add(IServiceCollection services, NewsContractEnvironment env)
    {
        services.AddLogging();
        services.AddScoped(_ => env.Database());
        services.AddDataProtection().SetApplicationName("WebApp")
            .AddKeyManagementOptions(o => { o.AutoGenerateKeys = true; o.NewKeyLifetime = TimeSpan.FromDays(7); })
            .UseCryptographicAlgorithms(new AuthenticatedEncryptorConfiguration { EncryptionAlgorithm = EncryptionAlgorithm.AES_256_CBC, ValidationAlgorithm = ValidationAlgorithm.HMACSHA256 })
            .PersistKeysToDbContext<WebAppDbContext>();
        services.AddAntiforgery();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => {
            o.LoginPath = "/login"; o.LogoutPath = "/logout";
            o.ExpireTimeSpan = TimeSpan.FromDays(30); o.SlidingExpiration = true;
        });
    }
    internal static TicketDataFormat Format(IServiceProvider services) => new(services.GetRequiredService<IDataProtectionProvider>()
        .CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));
}

[TestFixture, NonParallelizable, Category("NewsContextPreparation")]
public sealed class NewsContextPreparationTests
{
    [Test]
    public async Task PrepareSyntheticDatabaseProtectionAndCookieTickets()
    {
        var env = new NewsContractEnvironment();
        Assert.That(env.Config["context"], Is.Null);
        Assert.That(await env.Snapshot(), Is.EqualTo(env.Config["baselineSnapshot"]!.GetValue<string>()));
        await using (var db = env.Database()) Assert.That(await db.DataProtectionKeys.CountAsync(), Is.Zero);
        var registrations = new ServiceCollection(); NewsContextServices.Add(registrations, env);
        using var services = registrations.BuildServiceProvider();
        var format = NewsContextServices.Format(services);
        var cookies = new JsonObject();
        var variants = new Dictionary<string, Claim[]> {
            ["uppercaseSub"] = [new("SUB", "must-not-win"), new(ClaimTypes.NameIdentifier, "news-uppercase-id"), new(ClaimTypes.Email, NewsContextServices.AdminEmail)],
            ["subIssuer"] = [new(ClaimTypes.NameIdentifier, "must-not-win"), new("sub", "news-preferred-sub", ClaimValueTypes.String, "https://issuer.news.example.test"), new(ClaimTypes.Email, NewsContextServices.AdminEmail)],
            ["emailOnly"] = [new(ClaimTypes.Email, NewsContextServices.AdminEmail, ClaimValueTypes.String, "https://issuer.news.example.test")],
            ["expired"] = [new(ClaimTypes.NameIdentifier, "news-expired"), new(ClaimTypes.Email, NewsContextServices.AdminEmail)],
            ["admin"] = [new(ClaimTypes.NameIdentifier, "news-admin"), new(ClaimTypes.Email, NewsContextServices.AdminEmail)],
            ["upperAdmin"] = [new(ClaimTypes.NameIdentifier, "news-admin-upper"), new(ClaimTypes.Email, NewsContextServices.AdminEmail.ToUpperInvariant())],
            ["rawAdmin"] = [new(ClaimTypes.NameIdentifier, "news-admin-raw"), new("email", NewsContextServices.AdminEmail)],
            ["member"] = [new(ClaimTypes.NameIdentifier, "news-member"), new(ClaimTypes.Email, "member@news.example.test")],
            ["noEmail"] = [new(ClaimTypes.NameIdentifier, "news-no-email")],
            ["emailPrecedence"] = [new(ClaimTypes.NameIdentifier, "news-precedence"), new(ClaimTypes.Email, "member@news.example.test"), new("email", NewsContextServices.AdminEmail)],
            ["unauthenticated"] = [new(ClaimTypes.Email, NewsContextServices.AdminEmail)]
        };
        foreach (var (name, claims) in variants)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, name == "unauthenticated" ? null : "Cookies"));
            var properties = new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = name == "expired" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddDays(1), AllowRefresh = false };
            cookies[name] = format.Protect(new AuthenticationTicket(principal, properties, "Cookies"));
        }
        env.Config["context"] = new JsonObject {
            ["applicationName"] = "WebApp", ["keySource"] = "database", ["scheme"] = "Cookies",
            ["authCookieName"] = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies").Cookie.Name,
            ["csrfCookieName"] = services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name,
            ["cookies"] = cookies, ["adminEmails"] = NewsContextServices.AdminEmail
        };
        await using (var db = env.Database()) Assert.That(await db.DataProtectionKeys.CountAsync(), Is.EqualTo(1));
        env.Config["baselineSnapshot"] = await env.Snapshot();
        File.WriteAllText(env.ConfigPath, env.Config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

[TestFixture, NonParallelizable, Category("NewsContextHttp")]
public sealed class NewsContextHttpContractTests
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
        { foreach (var type in feature.Controllers.Where(t => t != typeof(NewsController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    private string? Auth(string? variant) => variant == null ? null : variant == "malformed" ? "not-a-cookie" : settings["cookies"]![variant]!.GetValue<string>();
    private async Task<(string Token, string Cookie)> Context(string? variant = null, string? cookie = null, bool newCookie = true, string path = "/api/news/context")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-context-" + env.Run);
        var pairs = new List<string>(); if (Auth(variant) is { } auth) pairs.Add(authCookieName + "=" + auth); if (cookie != null) pairs.Add(csrfCookieName + "=" + cookie);
        if (pairs.Count > 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", pairs));
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Headers.GetValues("X-Correlation-ID"), Is.EqualTo(new[] { "news-context-" + env.Run }));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(response.Headers.CacheControl!.ToString(), Is.EqualTo("no-store, no-cache"));
        Assert.That(response.Headers.Pragma.ToString(), Is.EqualTo("no-cache"));
        if (newCookie) Assert.That(response.Headers.GetValues("X-Frame-Options"), Is.EqualTo(new[] { "SAMEORIGIN" }));
        else Assert.That(response.Headers.Contains("X-Frame-Options"), Is.False);
        Assert.That(response.Headers.Location, Is.Null);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(body.Select(x => x.Key), Is.EquivalentTo(new[] { "csrfToken", "csrfHeaderName", "isAdmin" }));
        Assert.That(body["csrfHeaderName"]!.GetValue<string>(), Is.EqualTo("RequestVerificationToken"));
        Assert.That(body["isAdmin"]!.GetValue<bool>(), Is.EqualTo(variant is "admin" or "upperAdmin" or "rawAdmin" or "uppercaseSub" or "subIssuer" or "emailOnly"));
        var token = body["csrfToken"]!.GetValue<string>(); Assert.That(token, Does.Match("\\A[A-Za-z0-9_-]+\\z"));
        Assert.That(token.Length, Is.GreaterThan(80));
        if (newCookie)
        {
            var headers = response.Headers.GetValues("Set-Cookie").ToArray(); Assert.That(headers, Has.Length.EqualTo(1));
            var parsed = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(headers[0]);
            Assert.That(parsed.Name.Value, Is.EqualTo(csrfCookieName)); Assert.That(parsed.Path.Value, Is.EqualTo("/"));
            Assert.That(parsed.Secure && parsed.HttpOnly, Is.True); Assert.That(parsed.SameSite, Is.EqualTo(Microsoft.Net.Http.Headers.SameSiteMode.Strict));
            Assert.That(parsed.Domain.HasValue, Is.False); Assert.That(parsed.Expires, Is.Null); Assert.That(parsed.MaxAge, Is.Null);
            cookie = parsed.Value.Value!; Assert.That(cookie, Does.Match("\\A[A-Za-z0-9_-]+\\z")); Assert.That(cookie, Is.Not.EqualTo(token));
        }
        else Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(await Validate(token, cookie!, variant), Is.True, "Real .NET antiforgery validates response cookie/token and identity.");
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return (token, cookie!);
    }
    private async Task<bool> Validate(string token, string cookie, string? variant)
    {
        using var scope = verifier.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = "POST";
        context.Request.Headers.Cookie = csrfCookieName + "=" + cookie;
        context.Request.Headers["RequestVerificationToken"] = token;
        if (Auth(variant) is { } auth && NewsContextServices.Format(verifier).Unprotect(auth) is { } ticket && ticket.Properties.ExpiresUtc >= DateTimeOffset.UtcNow) context.User = ticket.Principal;
        return await scope.ServiceProvider.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context);
    }
    [TestCase("uppercaseSub"), TestCase("subIssuer"), TestCase("emailOnly"), TestCase(null), TestCase("expired"), TestCase("admin"), TestCase("upperAdmin"), TestCase("rawAdmin"), TestCase("member"), TestCase("noEmail"), TestCase("emailPrecedence"), TestCase("unauthenticated"), TestCase("malformed")]
    public async Task ContextReflectsRealCookieIdentity(string? variant) => await Context(variant);
    [TestCase(null), TestCase("admin")]
    public async Task ExistingCookieIsReusedWithFreshRequestTokens(string? variant)
    {
        var first = await Context(variant); var next = await Context(variant, first.Cookie, false);
        Assert.That(next.Cookie, Is.EqualTo(first.Cookie)); Assert.That(next.Token, Is.Not.EqualTo(first.Token));
        Assert.That(await Validate(first.Token, next.Cookie, variant), Is.True);
    }
    [TestCase("bad"), TestCase(""), TestCase("AAAA")]
    public async Task InvalidCookieIsReplaced(string bad) => await Context(cookie: bad);
    [Test]
    public async Task IdentityChangeReusesCookieButRebindsRequestToken()
    {
        var anonymous = await Context(); var admin = await Context("admin", anonymous.Cookie, false);
        Assert.That(await Validate(anonymous.Token, admin.Cookie, "admin"), Is.False);
        Assert.That(await Validate(admin.Token, admin.Cookie, null), Is.False);
        Assert.That(await Validate(admin.Token, admin.Cookie, "member"), Is.False);
        var other = await Context(); Assert.That(other.Cookie, Is.Not.EqualTo(admin.Cookie));
        Assert.That(await Validate(admin.Token, other.Cookie, "admin"), Is.False);
        var changed = admin.Token[..40] + (admin.Token[40] == 'A' ? 'B' : 'A') + admin.Token[41..];
        Assert.That(await Validate(changed, admin.Cookie, "admin"), Is.False);
    }
    [TestCase("auth"), TestCase("request")]
    public async Task WrongTokenPurposeOrKindCannotBecomeCookie(string kind)
    {
        var pair = await Context("admin");
        var invalid = kind == "auth" ? Auth("admin")! : pair.Token;
        var repaired = await Context("admin", invalid);
        Assert.That(repaired.Cookie, Is.Not.EqualTo(invalid));
    }
    [Test]
    public async Task CaseInsensitiveContextRoute() => await Context(path: "/API/NEWS/CONTEXT/");
    [TearDown] public async Task Unchanged() => Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } verifier?.Dispose(); }
}
