using System.Net;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ConfigurationManager;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpenIDC.Models;
using RedisClient;
using ServiceStack.Redis;

namespace BackendContractTests;

// Opt-in only. Never consult application Redis settings, flush databases, or delete
// unrelated keys. GetAndDelete consumes only synthetic records created for this run.
// RedisService has no database-index setting, so a dedicated loopback port using DB0
// is required rather than pretending a URL database suffix controls the service.
[TestFixture, NonParallelizable]
public sealed class RedisInteropTests
{
    private RedisService service = null!;
    private string host = null!;
    private int port;
    private string runId = null!;

    public static IEnumerable<TestCaseData> Cases()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "backend-contracts", "auth-primitives.v1.json")))
            directory = directory.Parent;
        if (directory == null) throw new FileNotFoundException("Cannot locate Redis compatibility fixture.");
        using var reader = new JsonTextReader(File.OpenText(Path.Combine(directory.FullName, "backend-contracts", "auth-primitives.v1.json")))
        { DateParseHandling = DateParseHandling.None, CloseInput = true };
        var fixture = JObject.Load(reader);
        if ((int?)fixture["schemaVersion"] != 1) throw new InvalidDataException("Unsupported Redis fixture version.");
        foreach (var item in fixture["redis"]!)
            yield return new TestCaseData(item).SetArgDisplayNames((string)item["name"]!);
    }

    [OneTimeSetUp]
    public void ConnectOnlyToExplicitDedicatedLoopbackInstance()
    {
        var endpoint = Environment.GetEnvironmentVariable("PASSI_CONTRACT_REDIS_URL");
        runId = Environment.GetEnvironmentVariable("PASSI_CONTRACT_RUN_ID") ?? "";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != "redis" || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.Port <= 0 || uri.Port == 6379
            || (uri.AbsolutePath != "/" && uri.AbsolutePath != "/0")
            || !IPAddress.TryParse(uri.Host, out var address) || !IPAddress.IsLoopback(address)
            || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !Regex.IsMatch(runId, "\\A[A-Za-z0-9_-]{8,80}\\z"))
        {
            Assert.Ignore("Real Redis interop requires a dedicated IPv4 loopback Redis port (not 6379), DB0, no URL credentials, and PASSI_CONTRACT_RUN_ID (8-80 safe characters). Set PASSI_CONTRACT_REDIS_URL and PASSI_CONTRACT_RUN_ID explicitly.");
        }
        host = uri!.Host;
        port = uri.Port;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppSetting:redis"] = host,
            ["AppSetting:redisPort"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["AppSetting:redisPassword"] = ""
        }).Build();
        service = new RedisService(new AppSetting(configuration) { PrefferAppsettingFile = true });
    }

    [TestCaseSource(nameof(Cases)), Category("RedisLocal")]
    public async Task RealServiceEncodingConsumptionAndExpiry(JToken fixture)
    {
        if ((string)fixture["type"]! == typeof(AuthorizationCode).FullName)
            await VerifyLocal<AuthorizationCode>(fixture);
        else if ((string)fixture["type"]! == typeof(RefreshToken).FullName)
            await VerifyLocal<RefreshToken>(fixture);
        else Assert.Fail("Unknown Redis model type.");
    }

    [TestCaseSource(nameof(Cases)), Category("SeedDotnet")]
    public void SeedDotnet(JToken fixture)
    {
        RequirePhase("SeedDotnet");
        if ((string)fixture["type"]! == typeof(AuthorizationCode).FullName) Seed<AuthorizationCode>(fixture);
        else if ((string)fixture["type"]! == typeof(RefreshToken).FullName) Seed<RefreshToken>(fixture);
        else Assert.Fail("Unknown Redis model type.");
    }

    [TestCaseSource(nameof(Cases)), Category("VerifyRust")]
    public void VerifyRust(JToken fixture)
    {
        RequirePhase("VerifyRust");
        if ((string)fixture["type"]! == typeof(AuthorizationCode).FullName) VerifyRustSeed<AuthorizationCode>(fixture);
        else if ((string)fixture["type"]! == typeof(RefreshToken).FullName) VerifyRustSeed<RefreshToken>(fixture);
        else Assert.Fail("Unknown Redis model type.");
    }

    private static void RequirePhase(string phase)
    {
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE") != phase)
            Assert.Ignore("Cross-language orchestration must explicitly set PASSI_CONTRACT_PHASE=" + phase);
    }

    private string Key<T>(JToken fixture, string direction) =>
        (typeof(T) == typeof(AuthorizationCode) ? "oidc:authcode:" : "oidc:refresh:")
        + runId + ":" + direction + ":" + (string)fixture["name"]!;

    private static T Model<T>(JToken fixture) => JsonConvert.DeserializeObject<T>(fixture["payload"]!.ToString())!;
    private static void AssertModel<T>(T? value, JToken fixture)
    {
        Assert.That(value, Is.Not.Null);
        Assert.That(JsonConvert.SerializeObject(value), Is.EqualTo(JsonConvert.SerializeObject(Model<T>(fixture))));
    }

    private void AssertRaw<T>(string key, JToken fixture)
    {
        using var raw = new ServiceStack.Redis.RedisClient(host, port);
        Assert.That(raw.GetValue(typeof(T).FullName + "." + key), Is.EqualTo((string)fixture["stored"]!));
    }

    private void Seed<T>(JToken fixture) where T : class
    {
        var key = Key<T>(fixture, "dotnet");
        Assert.That(service.Get<T>(key), Is.Null, "Use a fresh run ID; do not overwrite an existing cross-language record.");
        service.Add(key, Model<T>(fixture), TimeSpan.FromMinutes(10));
        AssertRaw<T>(key, fixture);
    }

    private void VerifyRustSeed<T>(JToken fixture) where T : class
    {
        var key = Key<T>(fixture, "rust");
        AssertRaw<T>(key, fixture);
        AssertModel(service.Get<T>(key), fixture);
        AssertModel(service.GetAndDelete<T>(key), fixture);
        Assert.That(service.GetAndDelete<T>(key), Is.Null);
    }

    private async Task VerifyLocal<T>(JToken fixture) where T : class
    {
        var key = Key<T>(fixture, "local-" + Guid.NewGuid().ToString("N"));
        Assert.That(service.Get<T>(key), Is.Null);
        Assert.That(service.GetAndDelete<T>(key), Is.Null);
        service.Add(key, Model<T>(fixture), TimeSpan.FromMinutes(1));
        AssertRaw<T>(key, fixture);
        AssertModel(service.Get<T>(key), fixture);
        // Dedicated threads ensure both consumers are ready before the barrier releases.
        using var barrier = new Barrier(2);
        Task<T> Consume() => Task.Factory.StartNew(() =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Consumer rendezvous timed out.");
            return service.GetAndDelete<T>(key);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var results = await Task.WhenAll(Consume(), Consume());
        Assert.That(results.Count(value => value != null), Is.EqualTo(1));
        AssertModel(results.Single(value => value != null), fixture);
        Assert.That(service.Get<T>(key), Is.Null);
        Assert.That(service.GetAndDelete<T>(key), Is.Null);

        var expiryKey = key + ":expiry";
        service.Add(expiryKey, Model<T>(fixture), TimeSpan.FromSeconds(2));
        AssertModel(service.Get<T>(expiryKey), fixture);
        using var raw = new ServiceStack.Redis.RedisClient(host, port);
        var fullKey = typeof(T).FullName + "." + expiryKey;
        long RemainingMilliseconds() => long.Parse(raw.Custom("PTTL", fullKey).Text, CultureInfo.InvariantCulture);
        string RedisTime() => string.Join(".", raw.Custom("TIME").Children.Select(part => part.Text));
        var initialTtl = RemainingMilliseconds();
        var serverTimeBefore = RedisTime();
        Assert.That(initialTtl, Is.InRange(0L, 2000L), "Redis must receive the requested 2000ms expiry.");
        var elapsed = Stopwatch.StartNew();
        var deadline = TimeSpan.FromMilliseconds(initialTtl) + TimeSpan.FromSeconds(3);
        // Redis expiry uses the server clock, whereas Task.Delay runs on the host.
        // Poll the server's millisecond TTL within a fixed tolerance for a VM clock
        // adjustment; never reinsert the key or retry a failed write to make it pass.
        var remaining = initialTtl;
        while (remaining >= 0 && elapsed.Elapsed < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(remaining + 1, 25, 100)));
            remaining = RemainingMilliseconds();
        }
        var diagnostics = $"initial PTTL={initialTtl}ms; final PTTL={remaining}ms; host elapsed={elapsed.Elapsed.TotalMilliseconds:F0}ms; Redis TIME={serverTimeBefore}->{RedisTime()}";
        TestContext.Progress.WriteLine(diagnostics);
        Assert.That(remaining, Is.EqualTo(-2), "Synthetic key did not expire within the bounded server-TTL observation: " + diagnostics);
        Assert.That(service.Get<T>(expiryKey), Is.Null, diagnostics);
        Assert.That(service.GetAndDelete<T>(expiryKey), Is.Null);
    }
}
