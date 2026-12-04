// Frozen shared reference: smarthome-bff-parity-6dcdbe6f779d4b4dbf38e014ff659745, 52 cases.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Services;
using WebApp.Services;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("SmartHomeBffHttp")]
public sealed class SmartHomeBffHttpContractTests
{
    private NewsContractEnvironment env = null!;
    private JsonObject settings = null!, contextSettings = null!;
    private string snapshot = null!, configHash = null!, authName = null!, csrfName = null!, journal = null!;
    private Uri upstreamUri = null!;
    private IWebHost? host, upstream;
    private ServiceProvider verifier = null!;
    private X509Certificate2 certificate = null!;
    private HttpClient client = null!;
    private readonly ConcurrentQueue<Receipt> seen = new();
    private readonly object journalLock = new();
    private Plan plan = new();
    private string currentCase = "not-started";
    private const string Home = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string RawJson = "{ \"label\":\"é😀\", \"n\":1.00e+2, \"n\":3 }";
    private sealed record Plan(int Status = 200, string Body = "{\"owned\":\"é😀\"}", bool Abort = false, int DelayMs = 0, string ContentType = "text/plain", bool Redirect = false);
    private sealed record Receipt(string Case, string Method, string Target, int Port, string Authorization, string Cookie, string Csrf, string Trace, string ContentType, string BodyBase64);
    private sealed class OnlySmartHome : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(t => t != typeof(WebApp.Controllers.SmartHomeController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }

    [OneTimeSetUp]
    public async Task Start()
    {
        env = new NewsContractEnvironment(); settings = env.Config["smartHomeBff"]!.AsObject(); contextSettings = env.Config["context"]!.AsObject();
        Assert.That(contextSettings["applicationName"]!.GetValue<string>(), Is.EqualTo("WebApp"));
        Assert.That(contextSettings["scheme"]!.GetValue<string>(), Is.EqualTo("Cookies"));
        Assert.That(contextSettings["keySource"]!.GetValue<string>(), Is.EqualTo("database"));
        snapshot = env.Config["baselineSnapshot"]!.GetValue<string>(); Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        configHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(env.ConfigPath)));
        authName = contextSettings["authCookieName"]!.GetValue<string>(); csrfName = contextSettings["csrfCookieName"]!.GetValue<string>();
        Assert.That(authName, Is.EqualTo(".AspNetCore.Cookies")); Assert.That(csrfName, Does.StartWith(".AspNetCore.Antiforgery."));
        foreach (var name in new[] { "SmartHomeApiBaseUrl", "PublicUrlBase", "IdentityUrlBase", "PassiUrl", "openIdcUrl" })
            Assert.That(Environment.GetEnvironmentVariable(name), Is.Null.Or.Empty, "Runner must isolate " + name);
        upstreamUri = new Uri(settings["upstreamUrl"]!.GetValue<string>());
        Assert.That(upstreamUri.Scheme, Is.EqualTo("https")); Assert.That(upstreamUri.Host, Is.EqualTo("127.0.0.1")); Assert.That(upstreamUri.Port, Is.GreaterThan(1024));
        Assert.That(upstreamUri.AbsolutePath, Is.EqualTo("/passiapi///")); Assert.That(upstreamUri.UserInfo + upstreamUri.Query + upstreamUri.Fragment, Is.Empty);
        var directory = Path.GetFullPath(Path.GetDirectoryName(env.ConfigPath)!);
        var pfx = Path.GetFullPath(settings["tlsPfxPath"]!.GetValue<string>());
        Assert.That(pfx, Is.EqualTo(Path.Combine(directory, "smarthome-bff-tls.pfx")));
        certificate = X509CertificateLoader.LoadPkcs12FromFile(pfx, settings["tlsPassword"]!.GetValue<string>());
        Assert.That(certificate.GetCertHashString(HashAlgorithmName.SHA256), Is.EqualTo(settings["tlsSha256"]!.GetValue<string>()));
        journal = Path.Combine(directory, "smarthome-bff-receipts-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var services = new ServiceCollection(); NewsContextServices.Add(services, env); verifier = services.BuildServiceProvider();
        upstream = new WebHostBuilder().UseKestrel(o => o.Listen(IPAddress.Loopback, upstreamUri.Port, listen => listen.UseHttps(certificate)))
            .Configure(app => app.Run(Respond)).Build(); await upstream.StartAsync();
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL"); Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var appSettings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["SmartHomeApiBaseUrl"] = upstreamUri.AbsoluteUri, ["PublicUrlBase"] = "https://synthetic.invalid", ["IdentityUrlBase"] = "https://synthetic.invalid"
            }).Build()) { PrefferAppsettingFile = true };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(s => {
                NewsContextServices.Add(s, env); s.AddSingleton(appSettings);
                s.AddHttpClient<SmartHomeClient>(c => c.Timeout = TimeSpan.FromSeconds(10)).ConfigurePrimaryHttpMessageHandler(TrustedHandler);
                s.AddMvc(o => { o.EnableEndpointRouting = false; o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()); })
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(WebApp.Controllers.SmartHomeController).Assembly)); parts.FeatureProviders.Add(new OnlySmartHome()); });
            }).Configure(app => { app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always }); app.UseAuthentication(); app.UseMiddleware<CorrelationIdMiddleware>(); app.UseMvc(); }).Build();
            await host.StartAsync(); address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(25) };
    }

    private HttpClientHandler TrustedHandler() => new() {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ServerCertificateCustomValidationCallback = (request, leaf, _, errors) => request.RequestUri is { } uri &&
            uri.Scheme == "https" && uri.Host == "127.0.0.1" && uri.Port == upstreamUri.Port && leaf != null &&
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
            leaf.GetCertHashString(HashAlgorithmName.SHA256) == settings["tlsSha256"]!.GetValue<string>() &&
            leaf.NotBefore.ToUniversalTime() <= DateTime.UtcNow && leaf.NotAfter.ToUniversalTime() >= DateTime.UtcNow
    };

    private async Task Respond(HttpContext http)
    {
        var current = plan; using var body = new MemoryStream(); await http.Request.Body.CopyToAsync(body);
        var receipt = new Receipt(currentCase, http.Request.Method,
            http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget!, http.Connection.LocalPort,
            http.Request.Headers.Authorization.ToString(), http.Request.Headers.Cookie.ToString(), http.Request.Headers["RequestVerificationToken"].ToString(),
            http.Request.Headers["custom_trace_id"].ToString(), http.Request.ContentType ?? "", Convert.ToBase64String(body.ToArray()));
        seen.Enqueue(receipt); lock (journalLock) File.AppendAllText(journal, JsonSerializer.Serialize(receipt) + Environment.NewLine);
        if (current.Abort) { http.Abort(); return; }
        if (current.DelayMs > 0) { try { await Task.Delay(current.DelayMs, http.RequestAborted); } catch (OperationCanceledException) { return; } }
        http.Response.StatusCode = current.Status; http.Response.ContentType = current.ContentType;
        if (current.Redirect) http.Response.Headers.Location = upstreamUri.GetLeftPart(UriPartial.Authority) + "/must-not-follow";
        if (current.Status is not 204 and not 304) await http.Response.WriteAsync(current.Body);
    }
    [SetUp] public void Reset() { seen.Clear(); plan = new(); currentCase = TestContext.CurrentContext.Test.Name; }
    [TearDown] public async Task Unchanged()
    {
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(env.ConfigPath))), Is.EqualTo(configHash));
    }
    [OneTimeTearDown] public async Task Stop()
    { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } if (upstream != null) { await upstream.StopAsync(); upstream.Dispose(); } verifier?.Dispose(); certificate?.Dispose(); }
    private string? Auth(string? variant) => variant == null ? null : variant == "malformed" ? "malformed" :
        settings["cookies"]![variant]?.GetValue<string>() ?? contextSettings["cookies"]![variant]!.GetValue<string>();
    private async Task<HttpResponseMessage> Send(string method, string path, string? variant = "withToken", string? body = null, (string Token, string Cookie)? csrf = null, string media = "application/json")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path + (path.Contains('?') ? "&" : "?") + "access_token=incoming-query-must-not-win");
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, media);
        var cookies = new List<string>(); if (Auth(variant) is { } auth) cookies.Add(authName + "=" + auth); if (csrf != null) cookies.Add(csrfName + "=" + csrf.Value.Cookie);
        if (cookies.Count != 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (csrf != null) request.Headers.TryAddWithoutValidation("RequestVerificationToken", csrf.Value.Token);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer incoming-header-must-not-win");
        request.Headers.TryAddWithoutValidation("custom_trace_id", "incoming-trace-must-not-forward");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "smarthome-bff-" + env.Run);
        return await client.SendAsync(request);
    }
    private (string Token, string Cookie) LocalCsrf(string? variant)
    {
        using var scope = verifier.CreateScope(); var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var ticket = variant is null or "malformed" ? null : NewsContextServices.Format(verifier).Unprotect(Auth(variant)!);
        http.User = ticket != null && ticket.Properties.ExpiresUtc > DateTimeOffset.UtcNow ? ticket.Principal : new ClaimsPrincipal(new ClaimsIdentity());
        var tokens = scope.ServiceProvider.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);
        return (tokens.RequestToken!, tokens.CookieToken!);
    }
    private async Task<(string Token, string Cookie)> Csrf(string variant = "withToken", string? existing = null)
    {
        plan = new();
        using var response = await Send("GET", "/api/smarthome/csrf", variant, csrf: existing == null ? null : ("ignored-for-get", existing));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store, no-cache"));
        Assert.That(response.Headers.Pragma.ToString(), Is.EqualTo("no-cache"));
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(node.Select(p => p.Key), Is.EquivalentTo(new[] { "token" })); var token = node["token"]!.GetValue<string>();
        string cookie;
        if (existing == null) {
            Assert.That(response.Headers.GetValues("X-Frame-Options").Single(), Is.EqualTo("SAMEORIGIN"));
            var parsed = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(response.Headers.GetValues("Set-Cookie").Single());
            Assert.That(parsed.Name.Value, Is.EqualTo(csrfName)); Assert.That(parsed.Secure && parsed.HttpOnly, Is.True);
            Assert.That(parsed.Path.Value, Is.EqualTo("/")); Assert.That(parsed.SameSite, Is.EqualTo(Microsoft.Net.Http.Headers.SameSiteMode.Strict)); cookie = parsed.Value.Value!;
        } else { Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.Contains("X-Frame-Options"), Is.False); cookie = existing; }
        using var scope = verifier.CreateScope(); var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = NewsContextServices.Format(verifier).Unprotect(Auth(variant)!)!.Principal };
        http.Request.Method = "POST"; http.Request.Headers.Cookie = csrfName + "=" + cookie; http.Request.Headers["RequestVerificationToken"] = token;
        Assert.That(await scope.ServiceProvider.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http), Is.True);
        AssertReceipt(seen.ToArray()[^1], "GET", "access", null); return (token, cookie);
    }
    private void AssertReceipt(Receipt receipt, string method, string relative, string? body)
    {
        Assert.That(receipt.Method, Is.EqualTo(method)); Assert.That(receipt.Target, Is.EqualTo("/passiapi/api/smarthome/" + relative));
        Assert.That(receipt.Port, Is.EqualTo(upstreamUri.Port)); Assert.That(receipt.Authorization, Is.EqualTo("Bearer " + SmartHomeBffPreparationTests.AccessToken));
        Assert.That(receipt.Cookie, Is.Empty); Assert.That(receipt.Csrf, Is.Empty); Assert.That(receipt.Trace, Is.Empty);
        Assert.That(Convert.FromBase64String(receipt.BodyBase64), Is.EqualTo(body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body)));
        Assert.That(receipt.ContentType, Is.EqualTo(body == null ? "" : "application/json; charset=utf-8"));
    }
    private static async Task Forwarded(HttpResponseMessage response, int status, string body)
    {
        Assert.That((int)response.StatusCode, Is.EqualTo(status)); Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(status == 204 ? "" : body));
        Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store"));
        Assert.That(response.Headers.Pragma.ToString(), Is.EqualTo("no-cache"));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
    }
    private static async Task Problem(HttpResponseMessage response, int status, string title, string section)
    {
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject(); Assert.That(node["traceId"]!.GetValue<string>(), Is.Not.Empty); node.Remove("traceId");
        Assert.That(JsonNode.DeepEquals(node, new JsonObject { ["type"] = "https://tools.ietf.org/html/rfc9110#section-" + section, ["title"] = title, ["status"] = status }), Is.True);
    }

    [Test] public async Task CsrfChecksAccessThenIssuesIndependentlyValidToken()
    { var first = await Csrf(); var second = await Csrf(existing: first.Cookie); Assert.That(second.Token, Is.Not.EqualTo(first.Token)); Assert.That(seen.Count, Is.EqualTo(2)); }
    [TestCase("access", 200)][TestCase("", 201)]
    public async Task ReadOperationsForwardExactlyOnce(string relative, int status)
    { plan = new(Status: status); using var response = await Send("GET", "/api/smarthome" + (relative == "" ? "" : "/" + relative)); await Forwarded(response, status, plan.Body); Assert.That(seen.Count, Is.EqualTo(1)); AssertReceipt(seen.Single(), "GET", relative, null); }
    [TestCase("homes")][TestCase("enrollment")][TestCase("revoke")][TestCase("power")]
    public async Task FourWriteOperationsUseSavedBearerAndRealCsrf(string operation)
    {
        var csrf = await Csrf(); var before = seen.Count;
        var relative = operation == "homes" ? "homes" : operation == "power" ? $"homes/{Home}/devices/Plug.Main%3A01/power" : $"homes/{Home}/{operation}";
        var route = operation == "homes" ? "homes" : operation == "power" ? $"homes/{Home.ToUpperInvariant()}/devices/Plug.Main:01/power" : $"homes/{Home.ToUpperInvariant()}/{operation}";
        var body = operation is "homes" or "power" ? " \n" + RawJson + " \t" : "not-json-but-unbound";
        plan = new(Status: operation == "revoke" ? 204 : 201);
        using var response = await Send("POST", "/api/smarthome/" + route, body: body, csrf: csrf);
        await Forwarded(response, plan.Status, plan.Body); Assert.That(seen.Count, Is.EqualTo(before + 1));
        AssertReceipt(seen.Last(), "POST", relative, operation is "homes" or "power" ? RawJson : null);
    }
    [Test] public async Task PowerPreservesEncodedUnicodeDevice()
    {
        var csrf = await Csrf(); using var response = await Send("POST", $"/api/smarthome/homes/{Home}/devices/{Uri.EscapeDataString("Lamp.é😀")}/power", body: "true", csrf: csrf);
        await Forwarded(response, 200, plan.Body); Assert.That(seen.Count, Is.EqualTo(2)); AssertReceipt(seen.Last(), "POST", $"homes/{Home}/devices/{Uri.EscapeDataString("Lamp.é😀")}/power", "true");
    }
    [TestCase(null)][TestCase("malformed")][TestCase("expiredToken")][TestCase("unauthenticatedToken")][TestCase("member")][TestCase("emptyToken")][TestCase("onlyRefresh")]
    public async Task ReadsRequireAuthenticatedSavedToken(string? variant)
    {
        foreach (var path in new[] { "/api/smarthome", "/api/smarthome/access", "/api/smarthome/csrf" }) {
            using var response = await Send("GET", path, variant); await Problem(response, 401, "Unauthorized", "15.5.2"); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); }
        Assert.That(seen, Is.Empty);
    }
    [TestCase(null)][TestCase("expiredToken")][TestCase("emptyToken")][TestCase("onlyRefresh")]
    public async Task WritesReachAuthenticationOnlyWithCorrectlyBoundCsrf(string? variant)
    {
        var csrf = LocalCsrf(variant);
        foreach (var path in new[] { "homes", $"homes/{Home}/enrollment", $"homes/{Home}/revoke", $"homes/{Home}/devices/plug/power" }) {
            using var response = await Send("POST", "/api/smarthome/" + path, variant, "{}", csrf); await Problem(response, 401, "Unauthorized", "15.5.2"); }
        Assert.That(seen, Is.Empty);
    }
    [TestCase("missing")][TestCase("tampered")][TestCase("other-principal")]
    public async Task EveryWriteRejectsInvalidCsrfBeforeForwarding(string mode)
    {
        var good = LocalCsrf(mode == "other-principal" ? "secondToken" : "withToken");
        (string Token, string Cookie)? csrf = mode == "missing" ? null : mode == "tampered" ? ("invalid-token", good.Cookie) : good;
        foreach (var path in new[] { "homes", $"homes/{Home}/enrollment", $"homes/{Home}/revoke", $"homes/{Home}/devices/plug/power" }) {
            using var response = await Send("POST", "/api/smarthome/" + path, body: "{}", csrf: csrf); await Problem(response, 400, "Bad Request", "15.5.1"); }
        Assert.That(seen, Is.Empty);
    }
    [TestCase(201)][TestCase(204)][TestCase(401)][TestCase(403)][TestCase(500)]
    public async Task CsrfOnlyMintsAfterExactly200(int status)
    { plan = new(Status: status); using var response = await Send("GET", "/api/smarthome/csrf"); await Forwarded(response, status, plan.Body); Assert.That(seen.Count, Is.EqualTo(1)); AssertReceipt(seen.Single(), "GET", "access", null); }
    [TestCase(200)][TestCase(201)][TestCase(204)][TestCase(400)][TestCase(401)][TestCase(403)][TestCase(500)]
    public async Task ForwardedStatusesNeverRetry(int status)
    { plan = new(Status: status); using var response = await Send("GET", "/api/smarthome/access"); await Forwarded(response, status, plan.Body); Assert.That(seen.Count, Is.EqualTo(1)); }
    [TestCase(301)][TestCase(302)][TestCase(303)][TestCase(307)][TestCase(308)]
    public async Task RedirectsNeverFollowOrRelay(int status)
    { plan = new(Status: status, Body: "must-not-relay", Redirect: true); using var response = await Send("GET", "/api/smarthome/access"); await Unavailable(response); Assert.That(seen.Count, Is.EqualTo(1)); }
    private static async Task Unavailable(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway)); Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store")); Assert.That(response.Headers.Pragma.ToString(), Is.EqualTo("no-cache"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"error\":\"home_service_unavailable\"}"));
    }
    [TestCase(false)][TestCase(true)]
    public async Task AbortDoesNotRetry(bool write)
    {
        var csrf = write ? await Csrf() : ((string Token, string Cookie)?)null; var before = seen.Count; plan = new(Abort: true);
        using var response = await Send(write ? "POST" : "GET", write ? "/api/smarthome/homes" : "/api/smarthome/access", body: write ? "{}" : null, csrf: csrf);
        await Unavailable(response); Assert.That(seen.Count, Is.EqualTo(before + 1));
    }
    [Test] public async Task TimedOutWriteProducesOneReceiptWithoutRetry()
    {
        var csrf = await Csrf(); var before = seen.Count; plan = new(DelayMs: 12000);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Send("POST", "/api/smarthome/homes", body: "{}", csrf: csrf);
        elapsed.Stop();
        Assert.That(elapsed.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(9)).And.LessThan(TimeSpan.FromSeconds(20)),
            "The actual ten-second typed-client timeout must elapse, not an immediate synthetic failure.");
        await Unavailable(response); Assert.That(seen.Count, Is.EqualTo(before + 1));
    }
    [TestCase(4096)][TestCase(4097)]
    public async Task KnownLengthJsonHonors4096ByteLimit(int length)
    {
        var csrf = await Csrf(); var before = seen.Count;
        // ASCII makes the byte boundary independent of UTF-16/string length.
        var body = "{\"x\":\"" + new string('a', length - 8) + "\"}";
        Assert.That(Encoding.UTF8.GetByteCount(body), Is.EqualTo(length));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/smarthome/homes") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        Assert.That(request.Content.Headers.ContentLength, Is.EqualTo(length), "Exercise known length, not chunked transfer.");
        request.Headers.TryAddWithoutValidation("Cookie", authName + "=" + Auth("withToken") + "; " + csrfName + "=" + csrf.Cookie);
        request.Headers.TryAddWithoutValidation("RequestVerificationToken", csrf.Token);
        using var response = await client.SendAsync(request);
        if (length == 4096)
        {
            await Forwarded(response, 200, plan.Body); Assert.That(seen.Count, Is.EqualTo(before + 1));
            AssertReceipt(seen.Last(), "POST", "homes", body);
        }
        else
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(413));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.Contains("Cache-Control"), Is.False);
            Assert.That(response.Headers.Contains("Pragma"), Is.False);
            Assert.That(response.Headers.Contains("X-Correlation-ID"), Is.False);
            Assert.That(seen.Count, Is.EqualTo(before));
        }
    }
    [Test] public async Task InvalidCsrfPrecedesMalformedJsonBinding()
    {
        var cookie = LocalCsrf("withToken").Cookie;
        using var response = await Send("POST", "/api/smarthome/homes", body: "{broken", csrf: ("tampered", cookie));
        // AutoValidateAntiforgeryToken is an authorization filter, before model
        // binding. Exact400 envelope remains the same staged assumption as the
        // existing invalid-CSRF tests, not a JSON parser diagnostic.
        await Problem(response, 400, "Bad Request", "15.5.1");
        Assert.That(seen, Is.Empty);
    }
    [TestCase("[]")][TestCase("true")][TestCase("42")][TestCase("\"text\"")]
    public async Task JsonElementAcceptsNonObjectValues(string body)
    {
        var csrf = await Csrf(); using var response = await Send("POST", "/api/smarthome/homes", body: body, csrf: csrf);
        await Forwarded(response, 200, plan.Body); Assert.That(seen.Count, Is.EqualTo(2)); AssertReceipt(seen.Last(), "POST", "homes", body);
    }
    [TestCase("homes/not-a-guid/enrollment")][TestCase("homes/not-a-guid/revoke")][TestCase("homes/not-a-guid/devices/plug/power")]
    public async Task InvalidGuidNeverContactsUpstream(string path)
    { using var response = await Send("POST", "/api/smarthome/" + path, body: "{}", csrf: LocalCsrf("withToken")); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound)); Assert.That(seen, Is.Empty); }
}
