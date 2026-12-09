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

[TestFixture, NonParallelizable, Category("NewsAdminPreviewHttp")]
public sealed class NewsAdminPreviewHttpContractTests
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


    private async Task<(string Token, string Cookie)> Pair(string? variant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/news/context");
        if (Auth(variant) is { } auth) request.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" + auth);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        Assert.That(cookie, Does.StartWith(csrfCookieName + "="));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return (body["csrfToken"]!.GetValue<string>(), cookie);
    }
    private async Task<HttpResponseMessage> Preview(string? variant, string? body, string? type = "application/json", string csrf = "valid", string? accept = null)
    {
        var pair = await Pair(csrf == "identityMismatch" ? null : variant);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/news/admin/preview");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-preview-" + env.Run);
        var cookies = new List<string>();
        if (Auth(variant) is { } auth) cookies.Add(authCookieName + "=" + auth);
        if (csrf != "missingCookie") cookies.Add(pair.Cookie);
        request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (csrf != "missingHeader") request.Headers.TryAddWithoutValidation("RequestVerificationToken", csrf == "tampered" ? "not-a-token" : pair.Token);
        if (body != null) {
            request.Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
            if (type != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-preview-" + env.Run));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl, Is.Null);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return response;
    }
    private static async Task Success(HttpResponseMessage response, string html)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), raw);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(raw), new JsonObject { ["html"] = html }), Is.True, raw);
    }
    private static async Task Problem(HttpResponseMessage response, int status, JsonObject? errors = null)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That((int)response.StatusCode, Is.EqualTo(status), raw);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var body = JsonNode.Parse(raw)!.AsObject();
        Assert.That(body["traceId"]!.GetValue<string>(), Is.Not.Empty);
        body.Remove("traceId");
        var title = errors != null ? "One or more validation errors occurred." : status switch { 401 => "Unauthorized", 415 => "Unsupported Media Type", _ => "Bad Request" };
        var section = status switch { 401 => "15.5.2", 415 => "15.5.16", _ => "15.5.1" };
        var expected = new JsonObject { ["type"] = "https://tools.ietf.org/html/rfc9110#section-" + section, ["title"] = title, ["status"] = status };
        if (errors != null) expected["errors"] = errors.DeepClone();
        Assert.That(JsonNode.DeepEquals(body, expected), Is.True, "Actual: " + raw + " Expected: " + expected);
    }
    private static JsonObject Errors(string field, string message) => new() { [field] = new JsonArray(message) };
    internal static IEnumerable<TestCaseData> Corpus() => NewsDetailCorpus.Cases.Select(c => new TestCaseData(c.Markdown, c.Html).SetName("PreviewMarkdown_" + c.Name));
    [TestCaseSource(nameof(Corpus))]
    public async Task Markdown(string markdown, string html)
    {
        using var response = await Preview("admin", JsonSerializer.Serialize(new { bodyMarkdown = markdown }));
        await Success(response, html);
    }
    [TestCase("{}"), TestCase("{\"bodyMarkdown\":null}"), TestCase("{\"bodyMarkdown\":\"\"}"), TestCase("{\"other\":1}")]
    public async Task EmptyOrMissingMarkdown(string body) { using var response = await Preview("admin", body); await Success(response, ""); }
    [TestCase("upperAdmin"), TestCase("rawAdmin"), TestCase("uppercaseSub"), TestCase("subIssuer"), TestCase("emailOnly")]
    public async Task LegitimateAdminAliases(string variant) { using var response = await Preview(variant, "{\"bodyMarkdown\":\"**ok**\"}"); await Success(response, "<p><strong>ok</strong></p>\n"); }
    [TestCase(null), TestCase("malformed"), TestCase("expired"), TestCase("unauthenticated")]
    public async Task UnauthenticatedWithValidCsrf(string? variant) { using var response = await Preview(variant, "{}"); await Problem(response, 401); }
    [TestCase("member"), TestCase("noEmail"), TestCase("emailPrecedence")]
    public async Task NonAdminWithValidCsrf(string variant)
    {
        using var response = await Preview(variant, "{}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.Location?.ToString(), Is.EqualTo(new Uri(client.BaseAddress!, "/Account/AccessDenied?ReturnUrl=%2Fapi%2Fnews%2Fadmin%2Fpreview").ToString()));
    }
    [TestCase("admin", "missingHeader"), TestCase("admin", "missingCookie"), TestCase("admin", "tampered")]
    [TestCase("member", "tampered"), TestCase(null, "tampered"), TestCase("admin", "identityMismatch")]
    public async Task AntiforgeryBeforeBindingAndAuthorization(string? variant, string csrf) { using var response = await Preview(variant, "{", csrf: csrf); await Problem(response, 400); }
    [TestCase(null), TestCase(""), TestCase("null")]
    public async Task EmptyRequestBody(string? body) { using var response = await Preview("admin", body); if (body == null) await Problem(response, 415); else await Problem(response, 400, Errors("", "A non-empty request body is required.")); }
    [TestCase("text/plain"), TestCase("application/xml"), TestCase(null)]
    public async Task UnsupportedBodyContentType(string? type) { using var response = await Preview("admin", "{}", type); await Problem(response, 415); }
    [TestCase("text/json"), TestCase("application/vnd.example+json")]
    public async Task JsonContentTypes(string type) { using var response = await Preview("admin", "{\"BodyMarkdown\":\"ok\"}", type, accept: "application/xml"); await Success(response, "<p>ok</p>\n"); }
    [TestCase("{\"bodyMarkdown\":\"old\",\"BodyMarkdown\":\"new\"}")]
    [TestCase("{\"BodyMarkdown\":\"old\",\"bodyMarkdown\":\"new\"}")]
    [TestCase("{\"bodyMarkdown\":\"old\",\"BodyMarkdown\":\"ignored\",\"bodyMarkdown\":\"new\"}")]
    public async Task LastCaseInsensitivePropertyWins(string body) { using var response = await Preview("admin", body); await Success(response, "<p>new</p>\n"); }
    [TestCase("admin", "{", "$")]
    [TestCase("member", "{", "$")]
    [TestCase(null, "{", "$")]
    [TestCase("admin", "[]", "$")]
    [TestCase("admin", "true", "$")]
    [TestCase("admin", "{\"bodyMarkdown\":123}", "$.bodyMarkdown")]
    [TestCase("admin", "{\"bodyMarkdown\":[]}", "$.bodyMarkdown")]
    public async Task InvalidJsonBeforeAuthorization(string? variant, string body, string field)
    {
        using var response = await Preview(variant, body);
                var message = body switch {
            "{" => "Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 1.",
            "[]" => "The JSON value could not be converted to WebApp.Controllers.NewsAdminController+PreviewRequest. Path: $ | LineNumber: 0 | BytePositionInLine: 1.",
            "true" => "The JSON value could not be converted to WebApp.Controllers.NewsAdminController+PreviewRequest. Path: $ | LineNumber: 0 | BytePositionInLine: 4.",
            "{\"bodyMarkdown\":123}" => "The JSON value could not be converted to System.String. Path: $.bodyMarkdown | LineNumber: 0 | BytePositionInLine: 19.",
            "{\"bodyMarkdown\":[]}" => "The JSON value could not be converted to System.String. Path: $.bodyMarkdown | LineNumber: 0 | BytePositionInLine: 17.",
            _ => throw new InvalidOperationException("Uncharacterized case")
        };
        await Problem(response, 400, Errors(field, message));
    }
    [TearDown] public async Task Unchanged() => Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } verifier?.Dispose(); }
}

