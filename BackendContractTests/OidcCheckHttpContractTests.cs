using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ConfigurationManager;
using Google.Cloud.Diagnostics.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using Services;
using Microsoft.EntityFrameworkCore;
using OpenIDC.Data;
using OpenIDC.Models;
using OpenIDC.Services;

namespace BackendContractTests;

// Real Redis-backed built-in ClientStore and production controller/transport.
// Includes certificate proof and real Redis authorization-code issuance; PostgreSQL
// fallback is opt-in; authorization-code consumption remains outside this reference.
// The HTTP dependency is loopback-only; no production backend is contacted.
[TestFixture, NonParallelizable, Category("OidcCheckHttp")]
public sealed partial class OidcCheckHttpContractTests
{
    private IHost? host, backend;
    private HttpClient client = null!;
    private string? savedPassiUrl;
    private object? savedRestClient;
    private bool replacedStatic;
    private static readonly FieldInfo RestClientField = typeof(MyRestClient).GetField("_client", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly ConcurrentQueue<Captured> captured = new();
    private readonly ConcurrentQueue<int> responseStatuses = new();
    private int backendStatus;
    private string backendBody = "";
    private string backendMedia = "application/json";
    private OpenIDC.Services.ClientStore clientStore = null!;
    private ServiceProvider? identityServices;
    private AppSetting? identitySettings;
    private string? registeredClientId;
    private ServiceStack.Redis.RedisClient rawRedis = null!;
    private string clientId = null!;
    private Dictionary<string, string> redisBefore = null!;
    private OpenIDC.Services.AuthorizationCodeStore codeStore = null!;
    private readonly Dictionary<string, (int Status, string Body)> routeResponses = new();
    private readonly HashSet<string> allowedNewCodeKeys = new();
    private record Captured(string Method, string Path, string Body, string? ContentType, string Trace);

    [OneTimeSetUp]
    public async Task Start()
    {
        var fixture = Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG");
        var backendUrl = Environment.GetEnvironmentVariable("PASSI_CONTRACT_CHECK_BACKEND_URL");
        if (string.IsNullOrEmpty(fixture) || string.IsNullOrEmpty(backendUrl)) Assert.Ignore("Explicit synthetic OIDC Check dependencies required.");
        using var config = JsonDocument.Parse(File.ReadAllText(fixture!));
        Assert.That(new Uri(config.RootElement.GetProperty("issuer").GetString()!).Host, Is.EqualTo("127.0.0.1"));
        var redisUrl = new Uri(Environment.GetEnvironmentVariable("PASSI_CONTRACT_CHECK_REDIS_URL")!);
        var run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_CHECK_RUN_ID")!;
        Assert.That(run, Does.Match("^[a-f0-9]{32}$"));
        Assert.That(redisUrl.Scheme, Is.EqualTo("redis")); Assert.That(redisUrl.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(redisUrl.Port, Is.GreaterThan(1024).And.Not.EqualTo(6379));
        Assert.That(redisUrl.AbsolutePath, Is.EqualTo("/0")); Assert.That(redisUrl.Query + redisUrl.Fragment, Is.Empty);
        Assert.That(redisUrl.UserInfo, Does.Match("^[a-f0-9]{32}$"));
        var redisSettings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["AppSetting:redis"] = redisUrl.Host, ["AppSetting:redisPort"] = redisUrl.Port.ToString(), ["AppSetting:redisPassword"] = redisUrl.UserInfo }).Build()) { PrefferAppsettingFile = true };
        var redisService = new RedisClient.RedisService(redisSettings);
        var identityUrl = Environment.GetEnvironmentVariable("PASSI_OIDC_POSTGRES_URL");
        if (string.IsNullOrEmpty(identityUrl))
        {
            clientStore = new OpenIDC.Services.ClientStore(redisService);
        }
        else
        {
            var pg = new Uri(identityUrl);
            var credentials = pg.UserInfo.Split(':');
            Assert.That(pg.Scheme, Is.EqualTo("postgresql"));
            Assert.That(pg.Host, Is.EqualTo("127.0.0.1"));
            Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
            Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_identity_contract_" + run));
            Assert.That(credentials, Has.Length.EqualTo(2));
            identitySettings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSetting:DbHost"] = pg.Host, ["AppSetting:DbPort"] = pg.Port.ToString(),
                ["AppSetting:IdentityDbName"] = pg.AbsolutePath[1..], ["AppSetting:DbUser"] = credentials[0],
                ["AppSetting:DbPassword"] = Uri.UnescapeDataString(credentials[1]), ["AppSetting:DbSslMode"] = "Disable"
            }).Build()) { PrefferAppsettingFile = true };
            using (var db = new OpenIdcDbContext(identitySettings))
            {
                await db.Database.MigrateAsync();
                registeredClientId = run + "-check-" + Guid.NewGuid().ToString("N")[..8];
                db.RegisteredClients.Add(new RegisteredClient
                {
                    Id = Guid.NewGuid(), ClientId = registeredClientId, ClientType = "web",
                    DisplayName = "Check contract registered client",
                    OwnerSubject = run, RedirectUris = ["https://client.example/callback"],
                    CreatedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow.AddHours(-1)
                });
                await db.SaveChangesAsync();
            }
            identityServices = new ServiceCollection()
                .AddScoped(_ => new OpenIdcDbContext(identitySettings))
                .AddSingleton<IRegisteredClientRepository, RegisteredClientRepository>()
                .BuildServiceProvider();
            clientStore = new OpenIDC.Services.ClientStore(redisService, identityServices.GetRequiredService<IRegisteredClientRepository>());
        }
        codeStore = new OpenIDC.Services.AuthorizationCodeStore(redisService);
        rawRedis = new ServiceStack.Redis.RedisClient(redisUrl.Host, redisUrl.Port, redisUrl.UserInfo);
        await SeedRegisteredCheckClients();
        clientId = run + "-client";
        await clientStore.CreateClientAsync(new OpenIDC.Models.OidcClient
        { ClientId = clientId, RedirectUris = ["https://client.example/callback", "http://127.0.0.1:12345/cb", "http://localhost:12345/cb", "http://[::1]:12345/cb"], IsPublicClient = true });
        await clientStore.CreateClientAsync(new OpenIDC.Models.OidcClient
        { ClientId = clientId + "-private", RedirectUris = ["http://127.0.0.1:12345/cb"], IsPublicClient = false });
        redisBefore = RedisSnapshot();
        var dependency = new Uri(backendUrl!);
        Assert.That(dependency.Scheme, Is.EqualTo("http")); Assert.That(dependency.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(dependency.Port, Is.GreaterThan(1024)); Assert.That(dependency.AbsolutePath, Is.EqualTo("/"));
        Assert.That(dependency.UserInfo + dependency.Query + dependency.Fragment, Is.Empty);
        // Bare HostBuilder deliberately excludes copied application settings and
        // inherited ASPNETCORE/Kestrel listeners; both endpoints are loopback-only.
        backend = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls(dependency.ToString()).Configure(app => app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            captured.Enqueue(new(context.Request.Method, context.Request.Path + context.Request.QueryString, await reader.ReadToEndAsync(), context.Request.ContentType, context.Request.Headers["custom_trace_id"].ToString()));
            var selected = routeResponses.GetValueOrDefault(context.Request.Path.Value!, (backendStatus, backendBody));
            context.Response.StatusCode = responseStatuses.TryDequeue(out var status) ? status : selected.Item1;
            context.Response.ContentType = backendMedia;
            await context.Response.WriteAsync(selected.Item2);
        }))).Build();
        await backend.StartAsync();
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            savedPassiUrl = Environment.GetEnvironmentVariable("PassiUrl");
            Environment.SetEnvironmentVariable("PassiUrl", null);
            savedRestClient = RestClientField.GetValue(null); RestClientField.SetValue(null, null); replacedStatic = true;
            var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["AppSetting:PassiUrl"] = dependency.ToString(), ["AppSetting:checkRequest"] = "/controlled-check" }).Build()) { PrefferAppsettingFile = true };
            host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(ApiController).Assembly)); parts.FeatureProviders.Add(new OnlyApi()); }).AddControllersAsServices();
                services.AddScoped(provider => new ApiController(new RandomGenerator(), new MyRestClient(settings, NullManagedTracer.Instance), settings, provider.GetRequiredService<ILogger<ApiController>>(), clientStore, codeStore, new ContractLoginRateLimiter(), new ContractLoginStartTokens()));
            }).Configure(app => app.Map("/openidc", branch =>
            { branch.UseMiddleware<CorrelationIdMiddleware>(); branch.UseRouting(); branch.UseEndpoints(endpoints => endpoints.MapControllers()); }))).Build();
            await host.StartAsync(); address = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(20) };
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client?.Dispose(); rawRedis?.Dispose(); identityServices?.Dispose();
        try { if (host != null) { await host.StopAsync(); host.Dispose(); } if (backend != null) { await backend.StopAsync(); backend.Dispose(); } }
        finally
        {
            if (replacedStatic)
            {
                var owned = RestClientField.GetValue(null); RestClientField.SetValue(null, savedRestClient);
                if (!ReferenceEquals(owned, savedRestClient)) (owned as IDisposable)?.Dispose();
                Environment.SetEnvironmentVariable("PassiUrl", savedPassiUrl);
            }
        }
    }
    private sealed class OnlyApi : IApplicationFeatureProvider<ControllerFeature>
    { public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) { foreach (var c in feature.Controllers.Where(c => c != typeof(ApiController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(c); } }

    [SetUp]
    public void Reset()
    {
        captured.Clear(); responseStatuses.Clear(); backendStatus = 400; backendMedia = "text/plain";
        routeResponses.Clear(); allowedNewCodeKeys.Clear(); redisBefore = RedisSnapshot();
        backendBody = "Waiting for response";
        identityBefore = IdentitySnapshot();
    }

    private Dictionary<string, string> RedisSnapshot()
    {
        var keys = rawRedis.GetAllKeys().OrderBy(k => k).ToArray();
        if (keys.Length == 0) return new();
        var values = rawRedis.MGet(keys);
        Assert.That(values, Has.Length.EqualTo(keys.Length));
        return keys.Select((key, index) => new KeyValuePair<string, string>(key,
            values[index] == null ? null! : Encoding.UTF8.GetString(values[index]))).ToDictionary();
    }

    [TearDown]
    public void ReadOnlyBranchesPreserveEveryStoredByte()
    {
        Assert.That(RedisSnapshot().Where(p => !allowedNewCodeKeys.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value), Is.EqualTo(redisBefore));
        Assert.That(IdentitySnapshot(), Is.EqualTo(identityBefore), "Every registered-client column, including audit timestamps, must remain unchanged");
    }

    private async Task<HttpResponseMessage> Request(string method = "GET", string? selectedClient = null,
        string? redirect = "https://client.example/callback", string? session = "session-proof", string? extra = null,
        string? accept = null, string? charset = null, bool failed = false)
    {
        var query = new List<string>();
        if (selectedClient != "<missing>") query.Add("client_id=" + Uri.EscapeDataString(selectedClient ?? clientId));
        if (redirect != null) query.Add("redirect_uri=" + Uri.EscapeDataString(redirect));
        if (session != null) query.Add("sessionId=" + Uri.EscapeDataString(session));
        if (extra != null) query.Add(extra);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/openidc/api/check?" + string.Join("&", query));
        request.Headers.Add("X-Correlation-Id", "check-contract");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer deliberately-invalid");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (method == "POST") request.Content = new StringContent("not-json", Encoding.UTF8, "text/plain");
        var response = await client.SendAsync(request);
        if (failed) Assert.That(response.Headers.Contains("X-Correlation-Id"), Is.False);
        else PublicHttpContractTests.AssertCorrelation(response, "echo", "check-contract");
        return response;
    }

    private void AssertCall(string session = "session-proof", int count = 1)
    {
        var calls = captured.ToArray(); Assert.That(calls, Has.Length.EqualTo(count));
        Assert.That(calls.All(c => c == calls[0]), Is.True);
        Assert.That(calls[0].Method, Is.EqualTo("GET"));
        Assert.That(calls[0].Path, Is.EqualTo("/controlled-check?sessionId=" + session));
        Assert.That(calls[0].Body, Is.Empty); Assert.That(calls[0].Trace, Is.Not.Empty);
        Assert.That(calls[0].ContentType, Is.Null);
    }

    private static async Task AssertReply(HttpResponseMessage response, string? error = null, string media = "application/json", string charset = "utf-8")
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(error == null ? HttpStatusCode.OK : HttpStatusCode.BadRequest), body);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        using var json = JsonDocument.Parse(body);
        Assert.That(json.RootElement.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { error == null ? "continue" : "errors" }));
        if (error == null) Assert.That(json.RootElement.GetProperty("continue").GetBoolean(), Is.True);
        else Assert.That(json.RootElement.GetProperty("errors").GetString(), Is.EqualTo(error));
        await PublicHttpContractTests.AssertBodyEncoding(response, body, charset);
    }

    [TestCase("GET")][TestCase("POST")]
    public async Task WaitingCallsRealTransportWithIgnoredBodyAndAuthorization(string method)
    { using var response = await Request(method); await AssertReply(response); AssertCall(); }

    [TestCase("missing")][TestCase("empty")][TestCase("whitespace")][TestCase("unknown")][TestCase("case")]
    public async Task InvalidClientPrecedesRedirectAndOutbound(string variant)
    {
        var id = variant switch { "missing" => "<missing>", "empty" => "", "whitespace" => " \t ", "case" => clientId.ToUpperInvariant(), _ => clientId + "-missing" };
        using var response = await Request(selectedClient: id, redirect: "not-a-uri");
        await AssertReply(response, "Invalid client_id"); Assert.That(captured, Is.Empty);
    }

    [Test]
    [Category("OidcCheckRegistered")]
    public async Task RegisteredClientFallsBackToIdentityPostgres()
    {
        if (registeredClientId == null) Assert.Ignore("Synthetic identity PostgreSQL is not enabled.");
        using var response = await Request(selectedClient: registeredClientId);
        await AssertReply(response); AssertCall();
    }

    [Test]
    [Category("OidcCheckRegistered")]
    public async Task RegisteredClientIdComparisonRemainsExact()
    {
        if (registeredClientId == null) Assert.Ignore("Synthetic identity PostgreSQL is not enabled.");
        using var response = await Request(selectedClient: registeredClientId.ToUpperInvariant());
        await AssertReply(response, "Invalid client_id"); Assert.That(captured, Is.Empty);
    }

    [TestCase(null)][TestCase("")][TestCase("relative")][TestCase("http://client.example/callback")]
    [TestCase("https://client.example/Callback")][TestCase("https://other.example/callback")][TestCase("https://client.example:8443/callback")]
    public async Task InvalidRedirectDoesNotCallDependency(string? redirect)
    {
        using var response = await Request(redirect: redirect);
        await AssertReply(response, "Invalid redirect_uri - must exactly match registered URI including protocol (http/https)");
        Assert.That(captured, Is.Empty);
    }

    [TestCase("https://CLIENT.example/callback")][TestCase("https://client.example:443/callback")]
    [TestCase("https://client.example/callback?other=1#fragment")]
    [TestCase("http://127.0.0.1:23456/cb")][TestCase("http://localhost:23456/cb")][TestCase("http://[::1]:23456/cb")]
    public async Task RegisteredUriComparisonAndPublicLoopbackPortRules(string redirect)
    { using var response = await Request(redirect: redirect); await AssertReply(response); AssertCall(); }

    [TestCase(12345, true)][TestCase(23456, false)]
    public async Task ConfidentialLoopbackRequiresRegisteredPort(int port, bool allowed)
    {
        using var response = await Request(selectedClient: clientId + "-private", redirect: $"http://127.0.0.1:{port}/cb");
        await AssertReply(response, allowed ? null : "Invalid redirect_uri - must exactly match registered URI including protocol (http/https)");
        if (allowed) AssertCall(); else Assert.That(captured, Is.Empty);
    }

    [TestCase("Waiting for response")][TestCase("prefix Waiting for response suffix")]
    [TestCase("{\"errors\":\"Waiting for response\"}")]
    public async Task WaitingDetectionUsesRawCaseSensitiveSubstring(string body)
    { backendBody = body; using var response = await Request(); await AssertReply(response); AssertCall(); }

    [TestCase("waiting for response")][TestCase("{\"errors\":\"denied\"}")][TestCase("plain failure")][TestCase("")]
    public async Task NonWaitingErrorPreservesRawBody(string body)
    { backendBody = body; using var response = await Request(); await AssertReply(response, body); AssertCall(); }

    [TestCase("{}")][TestCase("{\"publicCertThumbprint\":null,\"username\":\"owner\"}")]
    public async Task SuccessfulCheckWithoutCertificateFallsBackToOriginalBody(string body)
    { backendStatus = 200; backendBody = body; using var response = await Request(); await AssertReply(response, body); AssertCall(); }

    [TestCase("{")][TestCase("null")][TestCase("[]")]
    public async Task MalformedSuccessfulCheckIsUnhandledWithoutRetry(string body)
    {
        backendStatus = 200; backendBody = body; using var response = await Request(failed: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null); AssertCall();
    }

    [Test]
    public async Task RetryKeepsSameReadRequest()
    {
        responseStatuses.Enqueue(503); responseStatuses.Enqueue(400);
        using var response = await Request(); await AssertReply(response); AssertCall(count: 2);
    }

    [TestCase(null)][TestCase("")][TestCase(" \t ")]
    public async Task MissingSessionIsForwardedAsEmpty(string? session)
    { using var response = await Request(session: session); await AssertReply(response); AssertCall(""); }

    [TestCase("text/json", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    public async Task WaitingNegotiation(string accept, string charset)
    { using var response = await Request(accept: accept, charset: charset); await AssertReply(response, media: accept == "text/json" ? "text/json" : "application/json", charset: charset); AssertCall(); }

    [TestCase("HEAD")][TestCase("PUT")][TestCase("OPTIONS")]
    public async Task UnsupportedMethodsDoNotReadBackend(string method)
    {
        using var response = await Request(method); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET", "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(captured, Is.Empty);
    }
}

