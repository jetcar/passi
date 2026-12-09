using System.Net;
using System.Text.Json;
using ConfigurationManager;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using OpenIDC.Data;
using OpenIDC.Models;
using OpenIDC.Services;

namespace BackendContractTests;

public sealed partial class OidcLogoutHttpContractTests
{
    private ClientStore? logoutClientStore;
    private ServiceProvider? logoutServices;
    private ServiceStack.Redis.RedisClient? logoutRedis;
    private AppSetting? logoutSettings;
    private readonly Dictionary<string, string> logoutClients = new();
    private string? logoutPgBefore;
    private Dictionary<string, string>? logoutRedisBefore;

    private async Task SetupLogoutStores()
    {
        var url = Environment.GetEnvironmentVariable("PASSI_CONTRACT_LOGOUT_REDIS_URL");
        if (string.IsNullOrEmpty(url)) return;
        var run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_LOGOUT_RUN_ID")!;
        var redis = new Uri(url);
        Assert.That(run, Does.Match("^[a-f0-9]{32}$"));
        Assert.That(redis.Scheme, Is.EqualTo("redis")); Assert.That(redis.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(redis.Port, Is.GreaterThan(1024).And.Not.EqualTo(6379));
        Assert.That(redis.AbsolutePath, Is.EqualTo("/0")); Assert.That(redis.Query + redis.Fragment, Is.Empty);
        Assert.That(redis.UserInfo, Does.Match("^[a-f0-9]{32}$"));
        var pg = new Uri(Environment.GetEnvironmentVariable("PASSI_OIDC_POSTGRES_URL")!);
        Assert.That(Environment.GetEnvironmentVariable("PASSI_CONTRACT_IDENTITY_RUN_ID"), Is.EqualTo(run));
        Assert.That(pg.Scheme, Is.EqualTo("postgresql")); Assert.That(pg.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
        Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_identity_contract_" + run));
        Assert.That(pg.UserInfo, Does.Match("^passi_contract:[a-f0-9]{32}$")); Assert.That(pg.Query + pg.Fragment, Is.Empty);
        AppSetting Settings(Dictionary<string, string?> values) => new(new ConfigurationBuilder().AddInMemoryCollection(values).Build()) { PrefferAppsettingFile = true };
        var redisSettings = Settings(new() { ["AppSetting:redis"] = redis.Host, ["AppSetting:redisPort"] = redis.Port.ToString(), ["AppSetting:redisPassword"] = redis.UserInfo });
        logoutSettings = Settings(new() { ["AppSetting:DbHost"] = pg.Host, ["AppSetting:DbPort"] = pg.Port.ToString(), ["AppSetting:IdentityDbName"] = pg.AbsolutePath[1..], ["AppSetting:DbUser"] = "passi_contract", ["AppSetting:DbPassword"] = pg.UserInfo.Split(':')[1], ["AppSetting:DbSslMode"] = "Disable" });
        logoutServices = new ServiceCollection().AddScoped(_ => new OpenIdcDbContext(logoutSettings)).AddSingleton<IRegisteredClientRepository, RegisteredClientRepository>().BuildServiceProvider();
        logoutClientStore = new ClientStore(new RedisClient.RedisService(redisSettings), logoutServices.GetRequiredService<IRegisteredClientRepository>());
        logoutRedis = new(redis.Host, redis.Port, redis.UserInfo);
        using var db = new OpenIdcDbContext(logoutSettings);
        await db.Database.MigrateAsync();
        foreach (var variant in new[] { "app", "web", "WEB", "empty", "shadow", "null-cache", "redis", "redis-empty", "redis-null" })
        {
            var id = "logout-" + Guid.NewGuid().ToString("N"); logoutClients.Add(variant, id);
            if (!variant.StartsWith("redis")) db.RegisteredClients.Add(new RegisteredClient { Id = Guid.NewGuid(), ClientId = id, ClientType = variant == "web" ? "web" : variant == "WEB" ? "WEB" : "app", DisplayName = "Synthetic logout " + variant, OwnerSubject = run, ClientSecretHash = new string('b', 64), RedirectUris = variant == "empty" ? [] : ["https://client.example/callback", "http://127.0.0.1:12345/cb"], CreatedAt = DateTime.UtcNow.AddDays(-2), UpdatedAt = DateTime.UtcNow.AddDays(-1) });
            if (variant.StartsWith("redis") || variant == "shadow")
                await logoutClientStore.CreateClientAsync(new OidcClient { ClientId = id, IsPublicClient = true, RedirectUris = variant == "redis-empty" ? [] : variant == "redis-null" ? null! : ["https://redis.example/callback"] });
            if (variant == "null-cache") logoutRedis.SetValue("OpenIDC.Models.OidcClient.oidc:client:" + id, "null");
        }
        await db.SaveChangesAsync();
        logoutPgBefore = LogoutPgSnapshot(); logoutRedisBefore = LogoutRedisSnapshot();
    }

    private string LogoutPgSnapshot()
    {
        using var db = new OpenIdcDbContext(logoutSettings!);
        return JsonSerializer.Serialize(db.RegisteredClients.AsNoTracking().OrderBy(x => x.ClientId).ToArray());
    }
    private Dictionary<string, string> LogoutRedisSnapshot()
    {
        // One atomic, read-only snapshot avoids per-key round trips and expiry races.
        const string script = "local result = {}; for _, key in ipairs(redis.call('KEYS', '*')) do " +
            "table.insert(result, key); table.insert(result, redis.call('GET', key)); " +
            "table.insert(result, tostring(redis.call('PEXPIRETIME', key))); end; return result";
        var values = logoutRedis!.Custom("EVAL_RO", script, 0).Children;
        var result = new Dictionary<string, string>();
        for (var i = 0; i < values.Count; i += 3)
            result.Add(values[i].Text, values[i + 1].Text + "|expiry=" + values[i + 2].Text);
        return result;
    }
    [TearDown]
    public void LogoutStoresRemainUnchanged()
    {
        if (logoutRedisBefore == null) return;
        Assert.That(LogoutRedisSnapshot(), Is.EqualTo(logoutRedisBefore), "Every Redis key, raw value and absolute expiry must remain unchanged");
        Assert.That(LogoutPgSnapshot(), Is.EqualTo(logoutPgBefore), "Every registered-client column and audit timestamp must remain unchanged");
    }
    [TestCase("redis-only", false)] [TestCase("redis-only", true)]
    [TestCase("app", false)] [TestCase("app", true)]
    [TestCase("web", false)] [TestCase("web", true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task RegisteredLogoutObservesNaturalCacheExpiry(string variant, bool concurrent)
    {
        Assert.That(logoutClientStore, Is.Not.Null);
        var id = variant == "redis-only" ? "logout-expiry-" + Guid.NewGuid().ToString("N") : logoutClients[variant];
        var key = "OpenIDC.Models.OidcClient.oidc:client:" + id;
        Assert.That(logoutRedis!.ContainsKey(key), Is.False, "Only a fresh fixture key may receive a short expiry");
        using var browser = Browser();
        // Reuse a form obtained before expiration: authorization is resolved at POST time.
        var form = await Form(browser, "?client_id=" + Uri.EscapeDataString(id));
        async Task Post(string redirect, string expected)
        {
            var fields = form.Fields.Where(x => x.Key != "post_logout_redirect_uri").ToList();
            fields.Add(new("post_logout_redirect_uri", redirect));
            using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(fields));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Found));
            Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(expected));
        }
        async Task Check(bool expired)
        {
            const string cached = "https://redis.example/callback";
            const string persisted = "https://client.example/callback";
            if (concurrent)
                await Task.WhenAll(Enumerable.Range(0, 4).Select(i => i % 2 == 0
                    ? Post(cached, expired ? "/" : cached)
                    : Post(persisted, expired && variant != "redis-only" ? persisted : "/")));
            else
            {
                await Post(cached, expired ? "/" : cached);
                await Post(persisted, expired && variant != "redis-only" ? persisted : "/");
            }
        }
        await logoutClientStore!.CreateClientAsync(new OidcClient { ClientId = id, IsPublicClient = true, RedirectUris = ["https://redis.example/callback"] });
        logoutRedis.Custom("PEXPIRE", key, 8000);
        var before = LogoutRedisSnapshot();
        await Check(false);
        Assert.That(LogoutRedisSnapshot(), Is.EqualTo(before), "Reads must preserve cached bytes and absolute expiry");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (logoutRedis.ContainsKey(key) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.That(logoutRedis.Custom("PTTL", key).Text, Is.EqualTo("-2"), "Observe natural expiration before testing fallback");
        await Check(true);
        await Check(true); // Repeated reads must not recreate or refresh the expired cache entry.
        LogoutStoresRemainUnchanged();
    }

    [TestCase("{", 500)]
    [TestCase("[]", 500)]
    [TestCase("42", 500)]
    [TestCase("\"not-an-object\"", 500)]
    [TestCase("{\"RedirectUris\":{}}", 500)]
    [TestCase("{\"RedirectUris\":\"https://client.example/callback\"}", 500)]
    [TestCase("{\"RedirectUris\":[{}]}", 500)]
    [TestCase("{\"RedirectUris\":[[]]}", 500)]
    [TestCase("{\"RedirectUris\":[\"https://client.example/callback\",{}]}", 500)]
    [TestCase("{}", 302)]
    [TestCase("{\"RedirectUris\":null}", 302)]
    [TestCase("true", 500)]
    [TestCase("{\"RedirectUris\":true}", 500)]
    [TestCase("{\"RedirectUris\":[null]}", 302)]
    [TestCase("{\"redirecturis\":[\"https://client.example/callback\"]}", 302, "https://client.example/callback")]
    [TestCase("{\"REDIRECTURIS\":[\"https://client.example/callback\"]}", 302, "https://client.example/callback")]
    [TestCase("{\"RedirectUris\":[42]}", 302, "42")]
    [TestCase("{\"RedirectUris\":[-42]}", 302, "-42")]
    [TestCase("{\"RedirectUris\":[null,true,42,1.5,\"https://client.example/callback\"]}", 302, "https://client.example/callback")]
    [TestCase("{\"UnknownField\":{\"nested\":[]},\"RedirectUris\":[\"https://client.example/callback\"]}", 302, "https://client.example/callback")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task MalformedCachedLogoutClientDoesNotFallBack(string payload, int status, string? acceptedRedirect = null)
    {
        Assert.That(logoutClientStore, Is.Not.Null);
        var id = "logout-corrupt-" + Guid.NewGuid().ToString("N");
        using (var db = new OpenIdcDbContext(logoutSettings!))
        {
            db.RegisteredClients.Add(new RegisteredClient { Id = Guid.NewGuid(), ClientId = id,
                ClientType = "app", DisplayName = "Synthetic corrupt cache", OwnerSubject = "fixture",
                RedirectUris = ["https://client.example/callback"], CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var key = "OpenIDC.Models.OidcClient.oidc:client:" + id;
        Assert.That(logoutRedis!.ContainsKey(key), Is.False);
        // Keep the genuine outer ServiceStack string envelope, varying only the model payload.
        logoutRedis.SetValue(key, JsonSerializer.Serialize(payload));
        logoutPgBefore = LogoutPgSnapshot(); logoutRedisBefore = LogoutRedisSnapshot();
        using var browser = Browser();
        var form = await Form(browser, "?client_id=" + Uri.EscapeDataString(id));
        async Task Post(string redirect, int expectedStatus, string? location)
        {
            var fields = form.Fields.Where(x => x.Key != "post_logout_redirect_uri").ToList();
            fields.Add(new("post_logout_redirect_uri", redirect));
            using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(fields));
            Assert.That((int)response.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(location));
            LogoutStoresRemainUnchanged();
        }
        var requested = acceptedRedirect ?? "https://client.example/callback";
        await Post(requested, status, status == 302 ? acceptedRedirect ?? "/" : null);
        await Post(requested, status, status == 302 ? acceptedRedirect ?? "/" : null);
        await Post("/local-after-corrupt-cache", 302, "/local-after-corrupt-cache");
        await RegisteredLogout("app", "https://client.example/callback", "https://client.example/callback");
    }

    private async Task RegisteredLogout(string variant, string redirect, string expected)
    {
        Assert.That(logoutClientStore, Is.Not.Null, "Explicit isolated logout stores required");
        using var browser = Browser();
        var id = logoutClients.GetValueOrDefault(variant, variant == "empty-id" ? "" : "unknown");
        var form = await Form(browser, "?client_id=" + Uri.EscapeDataString(id) + "&post_logout_redirect_uri=" + Uri.EscapeDataString(redirect));
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Found));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(expected));
    }
    [TestCase("app", "https://client.example/callback", true)]
    [TestCase("web", "https://client.example/callback", true)]
    [TestCase("WEB", "https://client.example/callback", true)]
    [TestCase("app", "http://127.0.0.1:12345/cb", true)]
    [TestCase("app", "http://127.0.0.1:54321/cb", false)]
    [TestCase("app", "https://client.example:443/callback", false)]
    [TestCase("app", "https://CLIENT.example/callback", false)]
    [TestCase("app", "https://client.example/Callback", false)]
    [TestCase("app", "https://client.example/callback?x=1", false)]
    [TestCase("app", "https://client.example/callback#fragment", false)]
    [TestCase("app", "http://client.example/callback", false)]
    [TestCase("app", "https://client.example/callback/", false)]
    [TestCase("empty", "https://client.example/callback", false)]
    [TestCase("shadow", "https://client.example/callback", false)]
    [TestCase("shadow", "https://redis.example/callback", true)]
    [TestCase("null-cache", "https://client.example/callback", true)]
    [TestCase("redis", "https://redis.example/callback", true)]
    [TestCase("redis-empty", "https://redis.example/callback", false)]
    [TestCase("redis-null", "https://redis.example/callback", false)]
    [TestCase("unknown", "https://client.example/callback", false)]
    [TestCase("empty-id", "https://client.example/callback", false)]
    [TestCase("unknown", "/local", true)]
    [Category("OidcLogoutRegisteredHttp")]
    public Task RegisteredLogoutAllowlist(string variant, string redirect, bool accepted) => RegisteredLogout(variant, redirect, accepted ? redirect : "/");

    [TestCase("app", false)] [TestCase("web", false)] [TestCase("app", true)] [TestCase("web", true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task RepeatedRegisteredLogout(string variant, bool concurrent)
    {
        if (concurrent) await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RegisteredLogout(variant, "https://client.example/callback", "https://client.example/callback")));
        else for (var i = 0; i < 4; i++) await RegisteredLogout(variant, "https://client.example/callback", "https://client.example/callback");
    }

    [TestCase("form-client", true)] [TestCase("empty-client", false)] [TestCase("query-client", true)] [TestCase("form-redirect", true)] [TestCase("empty-redirect", false)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task RegisteredLogoutParameterPrecedence(string variant, bool accepted)
    {
        Assert.That(logoutClientStore, Is.Not.Null);
        using var browser = Browser(); var form = await Form(browser);
        var id = logoutClients["app"]; const string redirect = "https://client.example/callback";
        var query = "?client_id=" + (variant == "form-client" ? "unknown" : id) + "&post_logout_redirect_uri=" + Uri.EscapeDataString(variant == "form-redirect" ? "https://evil.example/" : redirect);
        if (variant != "query-client") form.Fields.Add(new("client_id", variant == "empty-client" ? "" : id));
        if (variant is "form-redirect" or "empty-redirect") form.Fields.Add(new("post_logout_redirect_uri", variant == "empty-redirect" ? "" : redirect));
        using var response = await browser.PostAsync(form.Action + query, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Found)); Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(accepted ? redirect : "/"));
    }
}
