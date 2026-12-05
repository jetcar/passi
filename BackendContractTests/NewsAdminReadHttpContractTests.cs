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

[TestFixture, NonParallelizable, Category("NewsAdminReadHttp")]
public sealed class NewsAdminReadHttpContractTests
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
        { foreach (var type in feature.Controllers.Where(t => t != typeof(NewsController).GetTypeInfo() && t != typeof(NewsAdminController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    private string? Auth(string? variant) => variant == null ? null : variant == "malformed" ? "not-a-cookie" : settings["cookies"]![variant]!.GetValue<string>();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private async Task<HttpResponseMessage> Get(string path, string? variant, string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-admin-read-" + env.Run);
        if (Auth(variant) is { } auth) request.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" + auth);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-admin-read-" + env.Run));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl, Is.Null);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return response;
    }
    private static async Task<JsonNode> Body(HttpResponseMessage response, HttpStatusCode status)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(status), raw);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        return JsonNode.Parse(raw)!;
    }
    private static void Equal(JsonNode actual, object expected) => Assert.That(JsonNode.DeepEquals(actual, JsonSerializer.SerializeToNode(expected, Json)), Is.True,
        "Actual: " + actual.ToJsonString() + " Expected: " + JsonSerializer.Serialize(expected, Json));

    [TestCase(null, "posts"), TestCase(null, "posts/post-60")]
    [TestCase("malformed", "posts"), TestCase("malformed", "posts/post-60")]
    [TestCase("expired", "posts"), TestCase("expired", "posts/post-60")]
    [TestCase("unauthenticated", "posts"), TestCase("unauthenticated", "posts/post-60")]
    public async Task UnauthenticatedCannotRead(string? variant, string suffix)
    {
        using var response = await Get("/api/news/admin/" + suffix, variant);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), raw);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var body = JsonNode.Parse(raw)!.AsObject();
        Assert.That(body.Select(p => p.Key), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
        Assert.That(body["type"]!.GetValue<string>(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.2"));
        Assert.That(body["title"]!.GetValue<string>(), Is.EqualTo("Unauthorized"));
        Assert.That(body["status"]!.GetValue<int>(), Is.EqualTo(401));
        Assert.That(body["traceId"]!.GetValue<string>(), Is.Not.Empty);
    }
    [TestCase("member", "posts"), TestCase("member", "posts/post-60")]
    [TestCase("noEmail", "posts"), TestCase("noEmail", "posts/post-60")]
    [TestCase("emailPrecedence", "posts"), TestCase("emailPrecedence", "posts/post-60")]
    public async Task AuthenticatedNonAdminCannotRead(string variant, string suffix)
    {
        var path = "/api/news/admin/" + suffix;
        using var response = await Get(path, variant);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), raw);
        Assert.That(raw, Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.Location?.ToString(), Is.EqualTo(new Uri(client.BaseAddress!, "/Account/AccessDenied?ReturnUrl=" + Uri.EscapeDataString(path)).ToString()));
    }
    [TestCase("admin"), TestCase("upperAdmin"), TestCase("rawAdmin")]
    [TestCase("uppercaseSub"), TestCase("subIssuer"), TestCase("emailOnly")]
    public async Task AdministratorReadsAllFullRowsIncludingDrafts(string variant)
    {
        using var response = await Get("/api/news/admin/posts", variant);
        var body = (await Body(response, HttpStatusCode.OK)).AsArray();
        await using var db = env.Database();
        var expected = await db.NewsPosts.AsNoTracking().ToListAsync();
        Assert.That(body.Count, Is.EqualTo(63));
        var actualById = body.OrderBy(p => p!["id"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var expectedById = expected.OrderBy(p => p.Id.ToString(), StringComparer.Ordinal).ToArray();
        for (var i = 0; i < expected.Count; i++) Equal(actualById[i]!, expectedById[i]);
        // Equal sort keys have no promised database order; every row is still compared above.
        var ids = body.Select(p => Guid.Parse(p!["id"]!.GetValue<string>())).ToArray();
        var byId = expected.ToDictionary(p => p.Id);
        var actualKeys = ids.Select(id => (byId[id].PublishedAt == null, byId[id].PublishedAt, byId[id].CreatedAt));
        var expectedKeys = expected.OrderByDescending(p => p.PublishedAt == null).ThenByDescending(p => p.PublishedAt).ThenByDescending(p => p.CreatedAt)
            .Select(p => (p.PublishedAt == null, p.PublishedAt, p.CreatedAt));
        Assert.That(actualKeys, Is.EqualTo(expectedKeys));
        Assert.That(body.Take(3).All(p => p!["publishedAt"] == null), Is.True);
    }
    [TestCase("post-00", null), TestCase("post-60", null), TestCase("post-62", "application/xml")]
    public async Task AdministratorReadsFullPublishedOrDraft(string slug, string? accept)
    {
        using var response = await Get("/api/news/admin/posts/" + slug, "admin", accept);
        await using var db = env.Database();
        Equal(await Body(response, HttpStatusCode.OK), await db.NewsPosts.AsNoTracking().SingleAsync(p => p.Slug == slug));
    }
    [TestCase("missing"), TestCase("POST-60")]
    public async Task MissingOrCaseChangedSlugIsNotFound(string slug)
    {
        using var response = await Get("/api/news/admin/posts/" + slug, "admin");
        Equal(await Body(response, HttpStatusCode.NotFound), new { errors = "News post '" + slug + "' not found" });
    }
    [Test]
    public async Task RouteLiteralCasingAndTrailingSlashAreAccepted()
    {
        using var response = await Get("/API/NEWS/ADMIN/POSTS/post-60/", "admin");
        await using var db = env.Database();
        Equal(await Body(response, HttpStatusCode.OK), await db.NewsPosts.AsNoTracking().SingleAsync(p => p.Slug == "post-60"));
    }
    [TearDown] public async Task Unchanged() => Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } verifier?.Dispose(); }
}
