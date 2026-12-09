using System.Reflection;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Services;
using passi_webapi.Controllers;

namespace BackendContractTests;

// Deliberately isolates real production controllers and correlation middleware. This is
// NOT the production Startup: no database, Redis, outbound clients, hosted workers,
// authentication, tracing exporter, device adapters or infrastructure are started.
// Path mapping mirrors PassiApiStartup.Configure's /passiapi branch.
[TestFixture, Category("PublicHttpBlackBox")]
public sealed class PublicHttpContractTests
{
    private IWebHost? server;
    private HttpClient client = null!;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    internal static Fixture ReadFixture()
    {
        var fixture = JsonSerializer.Deserialize<Fixture>(
            File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "http-public.v1.json")), JsonOptions)!;
        if (fixture.Version != 1 || fixture.Cases.Length == 0 || fixture.CorrelationCases.Length == 0)
            throw new InvalidDataException("Unsupported or empty HTTP contract fixture.");
        return fixture;
    }

    public static IEnumerable<TestCaseData> HttpCases() => ReadFixture().Cases.Select(c => new TestCaseData(c).SetName(c.Id));
    public static IEnumerable<TestCaseData> CorrelationCases() => ReadFixture().CorrelationCases
        .Where(c => c.InputValues == null || c.InputValues.All(v => v.All(ch => ch <= 127)))
        .Select(c => new TestCaseData(c).SetName(c.Id));

    [OneTimeSetUp]
    public async Task Start()
    {
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            server = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
        {
            services.AddControllers().ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(StatusController).Assembly));
                parts.FeatureProviders.Add(new OnlyPublicControllers());
            });
        }).Configure(app => app.Map("/passiapi", branch =>
        {
            branch.UseRouting();
            branch.UseMiddleware<CorrelationIdMiddleware>();
            branch.UseEndpoints(endpoints => endpoints.MapControllers());
        })).Build();
            await server.StartAsync();
            address = new Uri(server.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(15),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        TestContext.Progress.WriteLine("Black-box HTTP target: " + address);
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client?.Dispose();
        if (server != null) { await server.StopAsync(); server.Dispose(); }
    }

    internal static Uri ValidateBaseUrl(string target)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var address) || address.Scheme != "http"
            || address.Host != "127.0.0.1" || address.Port <= 0 || address.Port == 80
            || address.AbsolutePath != "/" || address.Query != "" || address.Fragment != "" || address.UserInfo != "")
            throw new InvalidOperationException("HTTP parity requires an explicit http://127.0.0.1:<nondefault-port>/ base URL.");
        return address;
    }

    [TestCaseSource(nameof(HttpCases))]
    public async Task HttpContract(HttpCase c)
    {
        using var request = new HttpRequestMessage(new HttpMethod(c.Method), c.Path);
        if (c.RequestCorrelationId != null) request.Headers.TryAddWithoutValidation("X-Correlation-Id", c.RequestCorrelationId);
        if (c.Accept != null) request.Headers.TryAddWithoutValidation("Accept", c.Accept);
        var before = DateTime.UtcNow.Ticks;
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var after = DateTime.UtcNow.Ticks;
        Assert.That((int)response.StatusCode, Is.EqualTo(c.Status));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(c.ContentType));
        Assert.That(response.Content.Headers.Allow.ToArray(), Is.EqualTo(c.Allow ?? Array.Empty<string>()));
        if (c.BodyKind == "empty") Assert.That(body, Is.Empty);
        else if (c.BodyKind == "utc-dotnet-ticks")
        {
            using var json = JsonDocument.Parse(body);
            Assert.That(json.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(json.RootElement.GetInt64(), Is.InRange(before, after));
        }
        else Assert.Fail("Unknown body contract: " + c.BodyKind);
        AssertCorrelation(response, c.Correlation, c.RequestCorrelationId);
    }

    [TestCaseSource(nameof(CorrelationCases))]
    public async Task CorrelationContract(CorrelationCase c)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/Status");
        if (c.InputValues != null) request.Headers.TryAddWithoutValidation("X-Correlation-Id", c.InputValues);
        using var response = await client.SendAsync(request);
        Assert.That((int)response.StatusCode, Is.EqualTo(200));
        AssertCorrelation(response, c.Expected, c.InputValues is { Length: 1 } ? c.InputValues[0] : null);
    }

    internal static void AssertCorrelation(HttpResponseMessage response, string expected, string? input)
    {
        var exists = response.Headers.TryGetValues("X-Correlation-Id", out var values);
        if (expected == "absent") { Assert.That(exists, Is.False); return; }
        Assert.That(exists, Is.True);
        var actual = values!.Single();
        if (expected == "echo") Assert.That(actual, Is.EqualTo(input));
        else
        {
            Assert.That(expected, Is.EqualTo("generated"));
            Assert.That(Guid.TryParseExact(actual, "D", out _), Is.True);
            Assert.That(actual, Is.Not.EqualTo(input));
        }
    }

    public static IEnumerable<TestCaseData> MethodMatrix()
    {
        foreach (var endpoint in new[] { "Status", "Service/Time" })
        foreach (var method in new[] { "PUT", "PATCH", "DELETE", "TRACE", "CUSTOM" })
            yield return new TestCaseData(new HttpCase(endpoint + "-" + method, method,
                "/passiapi/api/" + endpoint, 405, null, "empty", "echo", "matrix-123", ["GET"], null))
                .SetName(endpoint + "-" + method);
        foreach (var path in new[] { "/", "/api/Service/Time", "/passiapiX", "/passiapi/", "/passiapi/api", "/passiapi/api/Service", "/passiapi/api/status/extra", "/passiapi/api/service/time/extra" })
        foreach (var method in new[] { "GET", "POST", "HEAD", "OPTIONS" })
            yield return new TestCaseData(new HttpCase(method + "-" + path, method, path, 404, null,
                "empty", path.StartsWith("/passiapi/", StringComparison.Ordinal) ? "echo" : "absent", "matrix-123", [], null))
                .SetName(method + "-" + path);
    }

    [TestCaseSource(nameof(MethodMatrix))]
    public Task MethodsAndMissingRoutes(HttpCase c) => HttpContract(c);

    [TestCase("application/json")]
    [TestCase("application/xml")]
    [TestCase("text/html")]
    [TestCase("*/*")]
    [TestCase("application/json;q=0")]
    public Task TimeContentNegotiation(string accept) => HttpContract(new HttpCase("accept-" + accept,
        "GET", "/passiapi/api/Service/Time", 200, "application/json; charset=utf-8", "utc-dotnet-ticks", "echo", "accept-case", [], accept));

    // Shared matrix across numeric, DTO and string outputs. Header values are supplied
    // individually so the server receives the real HTTP client's multi-value encoding.
    public sealed record AcceptCase(string Name, string[] Values, string ObjectType, string ErrorType);
    public static IEnumerable<TestCaseData> AcceptMatrix()
    {
        const string json = "application/json; charset=utf-8", text = "text/plain; charset=utf-8";
        foreach (var item in new[]
        {
            new AcceptCase("text-json", ["text/json"], "text/json; charset=utf-8", "text/json; charset=utf-8"),
            new AcceptCase("vendor-json", ["application/vendor+json"], json, text),
            new AcceptCase("suffix-wildcard", ["application/*+json"], json, text),
            new AcceptCase("json-excluded", ["application/json;q=0"], json, json),
            new AcceptCase("excluded-json-text-json", ["application/json;q=0, text/json;q=0.8"], "text/json; charset=utf-8", "text/json; charset=utf-8"),
            new AcceptCase("preferred-plain", ["text/plain;q=0.9, text/json;q=0.5"], "text/json; charset=utf-8", text),
            new AcceptCase("json-utf8-parameter", ["application/json; charset=utf-8"], json, text),
            new AcceptCase("json-utf16-parameter", ["application/json; charset=utf-16"], json, text),
            new AcceptCase("text-json-utf16-parameter", ["text/json; charset=utf-16"], json, text),
            new AcceptCase("multiple-header-values", ["text/plain;q=0.2", "application/vendor+json;q=0.8"], json, text),
            new AcceptCase("unsupported-xml", ["application/xml"], json, text),
            new AcceptCase("lower-wildcard-ignores-accept", ["text/json;q=0.9, */*;q=0.1"], json, text)
        }) yield return new TestCaseData(item);
    }

    [TestCaseSource(nameof(AcceptMatrix))]
    public async Task NumericAcceptMatrix(AcceptCase c)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/Service/Time");
        request.Headers.TryAddWithoutValidation("Accept", c.Values);
        request.Headers.Add("X-Correlation-Id", "negotiation-contract");
        var before = DateTime.UtcNow.Ticks;
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var after = DateTime.UtcNow.Ticks;
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(c.ObjectType), c.Name);
        using var json = JsonDocument.Parse(body);
        Assert.That(json.RootElement.GetInt64(), Is.InRange(before, after));
        AssertCorrelation(response, "echo", "negotiation-contract");
    }

    [TestCase("utf-16", "utf-16")]
    [TestCase("utf-16;q=1, *;q=1", "utf-16")]
    [TestCase("*;q=1, utf-16;q=1", "utf-16")]
    [TestCase("utf-8;q=0.9, utf-16;q=0.2", "utf-8")]
    [TestCase("utf-8;q=0.2, utf-16;q=0.9", "utf-16")]
    [TestCase("utf-16;q=0, unsupported;q=1", "utf-8")]
    [TestCase("utf-16;q=0", "utf-16")]
    [TestCase("utf-16;q=1, utf-8;q=1", "utf-8")]
    [TestCase("utf-8;q=1, utf-16;q=1", "utf-16")]
    public async Task NumericCharsetMatrix(string acceptCharset, string charset)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/Service/Time");
        request.Headers.Add("Accept-Charset", acceptCharset);
        var before = DateTime.UtcNow.Ticks;
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var after = DateTime.UtcNow.Ticks;
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=" + charset));
        using var json = JsonDocument.Parse(body);
        Assert.That(json.RootElement.GetInt64(), Is.InRange(before, after));
        await AssertBodyEncoding(response, body, charset);
    }

    internal static async Task AssertBodyEncoding(HttpResponseMessage response, string body, string charset)
    {
        var encoding = charset == "utf-16" ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8;
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(encoding.GetBytes(body)), "Exact body encoding, without a BOM.");
    }

    [TestCase("!")]
    [TestCase("/")]
    [TestCase("a,b")]
    [TestCase("a=b")]
    [TestCase("a:b")]
    [TestCase("a\tb")]
    public Task InvalidAsciiIdentifiersAreReplaced(string value) => CorrelationContract(new CorrelationCase(value, [value], "generated"));

    [TestCase("Status", "empty", null)]
    [TestCase("Service/Time", "utc-dotnet-ticks", "application/json; charset=utf-8")]
    public async Task GetIgnoresUnboundRequestBody(string endpoint, string kind, string? contentType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/" + endpoint)
        { Content = new StringContent("{\"synthetic\":\"ignored\"}", System.Text.Encoding.UTF8, "application/json") };
        var before = DateTime.UtcNow.Ticks;
        using var response = await client.SendAsync(request);
        Assert.That((int)response.StatusCode, Is.EqualTo(200));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(contentType));
        var body = await response.Content.ReadAsStringAsync();
        var after = DateTime.UtcNow.Ticks;
        if (kind == "empty") Assert.That(body, Is.Empty);
        else
        {
            using var json = JsonDocument.Parse(body);
            Assert.That(json.RootElement.GetInt64(), Is.InRange(before, after));
        }
        AssertCorrelation(response, "generated", null);
    }

    [Test]
    public async Task CorrelationIdsRemainIsolatedAcrossConcurrentRequests()
    {
        var generated = await Task.WhenAll(Enumerable.Range(0, 20).Select(async index =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/Status");
            var input = index % 2 == 0 ? "parallel-" + index : null;
            if (input != null) request.Headers.Add("X-Correlation-Id", input);
            using var response = await client.SendAsync(request);
            Assert.That((int)response.StatusCode, Is.EqualTo(200));
            AssertCorrelation(response, input == null ? "generated" : "echo", input);
            return response.Headers.GetValues("X-Correlation-Id").Single();
        }));
        Assert.That(generated.Distinct().Count(), Is.EqualTo(generated.Length));
    }

    private sealed class OnlyPublicControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            var allowed = new[] { typeof(StatusController).GetTypeInfo(), typeof(ServiceController).GetTypeInfo() };
            foreach (var controller in feature.Controllers.Where(c => !allowed.Contains(c)).ToArray()) feature.Controllers.Remove(controller);
        }
    }

    public sealed record Fixture(int Version, HttpCase[] Cases, CorrelationCase[] CorrelationCases);
    public sealed record HttpCase(string Id, string Method, string Path, int Status, string? ContentType,
        string BodyKind, string Correlation, string? RequestCorrelationId, string[]? Allow, string? Accept);
    public sealed record CorrelationCase(string Id, string[]? InputValues, string Expected);
}


