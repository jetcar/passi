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

namespace BackendContractTests;

// Selected production controller + actual outbound transport. The dependency is
// loopback-only, records requests, and never invokes real Start/push/device services.
[TestFixture, NonParallelizable, Category("OidcLoginHttp")]
public sealed class OidcLoginHttpContractTests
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
    private static readonly Guid Session = Guid.Parse("27d8c12d-95a6-42f2-9c73-c576cae32c91");
    private record Captured(string Method, string Path, string Body, string? ContentType, string Trace);

    [OneTimeSetUp]
    public async Task Start()
    {
        var fixture = Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG");
        var backendUrl = Environment.GetEnvironmentVariable("PASSI_CONTRACT_LOGIN_BACKEND_URL");
        if (string.IsNullOrEmpty(fixture) || string.IsNullOrEmpty(backendUrl)) Assert.Ignore("Explicit synthetic OIDC login dependency required.");
        using var config = JsonDocument.Parse(File.ReadAllText(fixture!));
        Assert.That(new Uri(config.RootElement.GetProperty("issuer").GetString()!).Host, Is.EqualTo("127.0.0.1"));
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
            context.Response.StatusCode = responseStatuses.TryDequeue(out var status) ? status : backendStatus;
            context.Response.ContentType = backendMedia;
            await context.Response.WriteAsync(backendBody);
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
            { ["AppSetting:PassiUrl"] = dependency.ToString(), ["AppSetting:startRequest"] = "/controlled-start" }).Build()) { PrefferAppsettingFile = true };
            host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(ApiController).Assembly)); parts.FeatureProviders.Add(new OnlyApi()); }).AddControllersAsServices();
                services.AddScoped(provider => new ApiController(new RandomGenerator(), new MyRestClient(settings, NullManagedTracer.Instance), settings, provider.GetRequiredService<ILogger<ApiController>>(), null!, null!, new ContractLoginRateLimiter(), new ContractLoginStartTokens()));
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
        client?.Dispose();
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
        captured.Clear(); responseStatuses.Clear(); backendStatus = 200; backendMedia = "application/json";
        backendBody = JsonSerializer.Serialize(new { sessionId = Session, registeredDevices = new[] { "phone", "É😀" } });
    }
    private async Task<HttpResponseMessage> Request(string method = "GET", string query = "username=owner&nonce=proof&client_id=SampleApp&redirect_uri=https%3A%2F%2Fclient.example%2Fcb", string path = "/openidc/api/login", string? accept = null, string? charset = null, string? body = null, bool unhandledFailure = false)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path + (query.Length == 0 ? "" : "?" + query));
        request.Headers.Add("X-Correlation-Id", "login-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
        var response = await client.SendAsync(request);
        // Kestrel clears response headers when the controller exception escapes.
        if (unhandledFailure) Assert.That(response.Headers.Contains("X-Correlation-Id"), Is.False);
        else PublicHttpContractTests.AssertCorrelation(response, "echo", "login-contract");
        return response;
    }
    private JsonDocument Outbound()
    {
        Assert.That(captured.Count, Is.EqualTo(1)); var request = captured.Single();
        Assert.That(request.Method, Is.EqualTo("POST")); Assert.That(request.Path, Is.EqualTo("/controlled-start"));
        Assert.That(request.ContentType, Does.StartWith("application/json")); Assert.That(request.Trace, Is.Not.Empty);
        return JsonDocument.Parse(request.Body);
    }
    private async Task AssertSuccess(HttpResponseMessage response, string? username = "owner", string? returnUrl = "https://client.example/cb", string? nonce = "proof", string caller = "SampleApp", string?[]? devices = null, Guid? session = null, string media = "application/json", string charset = "utf-8")
    {
        var text = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        using var doc = JsonDocument.Parse(text); var dto = doc.RootElement;
        Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "username", "rememberLogin", "returnUrl", "checkColor", "checkNumber", "sessionId", "randomString", "registeredDevices" }));
        Assert.That(dto.GetProperty("username").GetString(), Is.EqualTo(username)); Assert.That(dto.GetProperty("returnUrl").GetString(), Is.EqualTo(returnUrl));
        Assert.That(dto.GetProperty("rememberLogin").GetBoolean(), Is.False); Assert.That(dto.GetProperty("sessionId").GetGuid(), Is.EqualTo(session ?? Session));
        Assert.That(dto.GetProperty("registeredDevices").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(devices ?? ["phone", "É😀"]));
        var random = dto.GetProperty("randomString").GetString();
        if (nonce != null) Assert.That(random, Is.EqualTo(nonce)); else Assert.That(random, Does.Match("^[0-9]{10}$"));
        var color = dto.GetProperty("checkColor").GetString(); Assert.That(color, Is.AnyOf("blue", "green", "red", "yellow"));
        var number = dto.GetProperty("checkNumber").GetInt32(); Assert.That(number, Is.InRange(10, 99));
        using var sent = Outbound(); var output = sent.RootElement;
        Assert.That(output.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "username", "clientId", "returnUrl", "checkColor", "checkNumber", "randomString" }));
        Assert.That(output.GetProperty("username").GetString(), Is.EqualTo(username)); Assert.That(output.GetProperty("clientId").GetString(), Is.EqualTo(caller));
        Assert.That(output.GetProperty("returnUrl").GetString(), Is.EqualTo(returnUrl)); Assert.That(output.GetProperty("randomString").GetString(), Is.EqualTo(random));
        Assert.That(output.GetProperty("checkNumber").GetInt32(), Is.EqualTo(number));
        Assert.That(output.GetProperty("checkColor").GetInt32(), Is.EqualTo(color switch { "blue" => 1, "red" => 2, "green" => 3, _ => 4 }));
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset);
    }

    [TestCase("GET")][TestCase("POST")]
    public async Task LoginCallsRealBackendTransportAndCorrelatesGeneratedChallenge(string method)
    { using var response = await Request(method, body: "not-json"); await AssertSuccess(response); }

    [Test]
    public async Task CreatedBackendStatusIsStillSuccessfulLogin()
    { backendStatus = 201; using var response = await Request(); await AssertSuccess(response); }

    [Test]
    public async Task RealTransportRetriesTransientFailureWithSameChallenge()
    {
        responseStatuses.Enqueue(503); responseStatuses.Enqueue(200);
        using var response = await Request();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(captured.Count, Is.EqualTo(2));
        var calls = captured.ToArray(); Assert.That(calls[0], Is.EqualTo(calls[1]));
        captured.TryDequeue(out _); await AssertSuccess(response);
    }

    [Test]
    public async Task RealTransportExhaustsTenAttemptsThenReturnsBackendError()
    {
        backendStatus = 503; backendBody = "{\"errors\":\"dependency unavailable\"}";
        using var response = await Request();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(result.RootElement.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "errors" }));
        Assert.That(result.RootElement.GetProperty("errors").GetString(), Is.EqualTo("dependency unavailable"));
        var calls = captured.ToArray(); Assert.That(calls, Has.Length.EqualTo(10));
        Assert.That(calls.All(call => call == calls[0]), Is.True, "Retries must preserve the outgoing challenge and request.");
        Assert.That(calls[0].Method, Is.EqualTo("POST")); Assert.That(calls[0].Path, Is.EqualTo("/controlled-start"));
        Assert.That(calls[0].ContentType, Does.StartWith("application/json")); Assert.That(calls[0].Trace, Is.Not.Empty);
    }

    [TestCase("missing-client")][TestCase("empty-client")][TestCase("whitespace-client")][TestCase("missing-username")][TestCase("missing-redirect")][TestCase("unicode")][TestCase("duplicate")][TestCase("query-case")]
    public async Task QueryBindingPreservesControllerDefaults(string variant)
    {
        var query = "username=owner&nonce=proof&client_id=SampleApp&redirect_uri=https%3A%2F%2Fclient.example%2Fcb";
        string? username = "owner", redirect = "https://client.example/cb"; var caller = "SampleApp"; var nonce = "proof";
        switch (variant)
        {
            case "missing-client": query = query.Replace("&client_id=SampleApp", ""); break;
            case "empty-client": query = query.Replace("client_id=SampleApp", "client_id="); break;
            case "whitespace-client": query = query.Replace("client_id=SampleApp", "client_id=%20%09"); break;
            case "missing-username": query = query.Replace("username=owner&", ""); username = null; break;
            case "missing-redirect": query = query[..query.IndexOf("&redirect_uri", StringComparison.Ordinal)]; redirect = null; break;
            case "unicode": username = " É😀 "; nonce = "π proof"; caller = " arbitrary "; query = "username=" + Uri.EscapeDataString(username) + "&nonce=" + Uri.EscapeDataString(nonce) + "&client_id=" + Uri.EscapeDataString(caller) + "&redirect_uri=" + Uri.EscapeDataString(redirect!); break;
            case "duplicate": query += "&username=other&nonce=other&client_id=other&redirect_uri=other"; break;
            case "query-case": query = query.Replace("username=", "USERNAME=").Replace("nonce=", "NONCE="); break;
        }
        using var response = await Request(query: query); await AssertSuccess(response, username, redirect, nonce, caller);
    }

    [TestCase("missing")][TestCase("empty")][TestCase("whitespace")]
    public async Task MissingNonceUsesRealRandomGenerator(string variant)
    { using var response = await Request(query: "username=owner&client_id=SampleApp&redirect_uri=https%3A%2F%2Fclient.example%2Fcb" + (variant == "missing" ? "" : variant == "empty" ? "&nonce=" : "&nonce=%20%09")); await AssertSuccess(response, nonce: null); }

    [TestCase("null-devices")][TestCase("missing-devices")][TestCase("empty-object")][TestCase("null-element")]
    public async Task SuccessfulBackendDefaultsAreProjected(string variant)
    {
        backendBody = variant switch { "null-devices" => "{\"sessionId\":\"" + Session + "\",\"registeredDevices\":null}", "missing-devices" => "{\"sessionId\":\"" + Session + "\"}", "null-element" => "{\"sessionId\":\"" + Session + "\",\"registeredDevices\":[null,\"\"]}", _ => "{}" };
        using var response = await Request(); await AssertSuccess(response, devices: variant == "null-element" ? [null, ""] : [], session: variant == "empty-object" ? Guid.Empty : Session);
    }

    [TestCase("{")][TestCase("null")][TestCase("[]")][TestCase("{\"sessionId\":\"bad\"}")][TestCase("{\"registeredDevices\":1}")]
    public async Task MalformedSuccessfulBackendResponseFailsWithoutRetry(string payload)
    {
        backendBody = payload; using var response = await Request(unhandledFailure: true); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null); using var sent = Outbound();
    }

    [TestCase("{\"errors\":\" denied \"}", " denied ")][TestCase("\" denied \"", " denied ")]
    [TestCase("", "Internal error")][TestCase(" \t ", "Internal error")][TestCase("null", "null")]
    [TestCase("&lt;denied&gt;", "<denied>")][TestCase("plain failure", "plain failure")][TestCase("{bad", "{bad")]
    public async Task BackendBadRequestUsesExactErrorFallback(string payload, string expected)
    {
        backendStatus = 400; backendBody = payload; backendMedia = "text/plain";
        using var response = await Request(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.That(doc.RootElement.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "errors" }));
        Assert.That(doc.RootElement.GetProperty("errors").GetString(), Is.EqualTo(expected)); using var sent = Outbound();
    }

    [TestCase("text/json", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    public async Task OutputNegotiation(string accept, string charset)
    { using var response = await Request(accept: accept, charset: charset); await AssertSuccess(response, media: accept == "text/json" ? "text/json" : "application/json", charset: charset); }

    [TestCase("HEAD")][TestCase("PUT")][TestCase("PATCH")][TestCase("OPTIONS")]
    public async Task UnsupportedMethodsNeverCallBackend(string method)
    { using var response = await Request(method); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed)); Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET", "POST" })); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(captured, Is.Empty); }

    [TestCase("/openidc/API/LOGIN/")][TestCase("/openidc/api/%6cogin")]
    public async Task RouteLiteralsAreCaseInsensitiveAndDecoded(string path)
    { using var response = await Request(path: path); await AssertSuccess(response); }

    [TestCase("primitive-devices")][TestCase("uppercase-properties")]
    public async Task SuccessfulBackendUsesNewtonsoftPropertyAndStringConversions(string variant)
    {
        backendBody = variant == "primitive-devices"
            ? "{\"sessionId\":\"" + Session + "\",\"registeredDevices\":[42,true,null]}"
            : "{\"SESSIONID\":\"" + Session + "\",\"REGISTEREDDEVICES\":[\"phone\",\"É😀\"]}";
        using var response = await Request();
        await AssertSuccess(response, devices: variant == "primitive-devices" ? ["42", "true", null] : null);
    }

    [TestCase("null-session")][TestCase("invalid-first-session")][TestCase("no-content")]
    public async Task SuccessfulTransportStillRejectsInvalidBackendDto(string variant)
    {
        backendBody = variant switch
        {
            "null-session" => "{\"sessionId\":null}",
            "invalid-first-session" => "{\"sessionId\":\"bad\",\"sessionId\":\"" + Session + "\"}",
            _ => ""
        };
        if (variant == "no-content") backendStatus = 204;
        using var response = await Request(unhandledFailure: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        using var sent = Outbound();
    }

    [TestCase("{\"errors\":42}", "42")]
    [TestCase("{\"errors\":true}", "true")]
    [TestCase("{\"errors\":null}", "{\"errors\":null}")]
    [TestCase("{\"errors\":\" \\t \"}", "{\"errors\":\" \\t \"}")]
    public Task BackendErrorDtoCoercionAndEmptyMemberFallback(string payload, string expected) =>
        BackendBadRequestUsesExactErrorFallback(payload, expected);

    [Test]
    public async Task AnonymousLoginIgnoresMalformedBearerHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "/openidc/api/login?username=owner&nonce=proof&client_id=SampleApp&redirect_uri=https%3A%2F%2Fclient.example%2Fcb");
        request.Headers.Add("X-Correlation-Id", "login-contract");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer definitely-not-a-token");
        using var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "login-contract");
        Assert.That(response.Headers.Contains("WWW-Authenticate"), Is.False);
        await AssertSuccess(response);
    }
}
