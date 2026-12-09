using Npgsql;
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

[TestFixture, NonParallelizable, Category("NewsAdminUpdateConcurrencyHttp")]
public sealed class NewsAdminUpdateConcurrencyHttpContractTests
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
    private async Task<HttpResponseMessage> Update(string? variant, string? body, string? type = "application/json", string csrf = "valid", string? accept = null, string slug = "post-00")
    {
        var pair = await Pair(csrf == "identityMismatch" ? null : variant);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/news/admin/posts/" + Uri.EscapeDataString(slug));
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-update-concurrency-" + env.Run);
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
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-update-concurrency-" + env.Run));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl, Is.Null);
        return response;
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

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, Json)!;
    private static void Equal(JsonNode? actual, JsonNode expected) => Assert.That(JsonNode.DeepEquals(actual, expected), Is.True, "Actual: " + actual + " Expected: " + expected);
    [Test]
    public async Task LoadedOriginalsDoNotOverwriteCompetingChanges()
    {
        await using var db = env.Database();
        var expected = (await db.NewsPosts.AsNoTracking().ToListAsync()).ToDictionary(p => p.Id, p => Node(p));
        var reactions = JsonSerializer.Serialize(await db.NewsReactions.AsNoTracking().OrderBy(p => p.PostId).ThenBy(p => p.VisitorId).ThenBy(p => p.Reaction).ToListAsync());
        var keys = JsonSerializer.Serialize(await db.DataProtectionKeys.AsNoTracking().OrderBy(p => p.Id).ToListAsync());
        Assert.That(await db.NewsReactions.AnyAsync(p => p.PostId == env.Id(0)), Is.True);
        async Task State()
        {
            await using var read = env.Database();
            var actual = await read.NewsPosts.AsNoTracking().ToListAsync();
            Assert.That(actual.Count, Is.EqualTo(expected.Count));
            foreach (var row in actual) Equal(Node(row), expected[row.Id]);
            Assert.That(JsonSerializer.Serialize(await read.NewsReactions.AsNoTracking().OrderBy(p => p.PostId).ThenBy(p => p.VisitorId).ThenBy(p => p.Reaction).ToListAsync()), Is.EqualTo(reactions));
            Assert.That(JsonSerializer.Serialize(await read.DataProtectionKeys.AsNoTracking().OrderBy(p => p.Id).ToListAsync()), Is.EqualTo(keys));
        }
        async Task<HttpRequestMessage> Request(JsonNode input, string slug)
        {
            var pair = await Pair("admin");
            var request = new HttpRequestMessage(HttpMethod.Put, "/api/news/admin/posts/" + Uri.EscapeDataString(slug));
            request.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" + Auth("admin") + "; " + pair.Cookie);
            request.Headers.TryAddWithoutValidation("RequestVerificationToken", pair.Token);
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-overlap-" + env.Run);
            request.Content = new StringContent(input.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            return request;
        }
        static JsonObject Input(JsonNode row) => new() {
            ["slug"] = row["slug"]!.DeepClone(), ["title"] = row["title"]!.DeepClone(),
            ["summary"] = row["summary"]?.DeepClone(), ["bodyMarkdown"] = row["bodyMarkdown"]!.DeepClone()
        };
        async Task<JsonNode> Success(HttpResponseMessage response, JsonNode projected, DateTime before, DateTime after)
        {
            var raw = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), raw);
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            Assert.That(response.Headers.Location, Is.Null);
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.CacheControl, Is.Null);
            Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-overlap-" + env.Run));
            var actual = JsonNode.Parse(raw)!;
            var updated = actual["updatedAt"]!.GetValue<DateTime>();
            Assert.That(updated.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(updated, Is.InRange(before, after));
            var wanted = projected.DeepClone(); wanted["updatedAt"] = JsonValue.Create(updated);
            Equal(actual, wanted);
            wanted["updatedAt"] = JsonValue.Create(new DateTime(updated.Ticks - updated.Ticks % 10, DateTimeKind.Utc));
            return wanted;
        }
        async Task WaitForUpdate(NpgsqlConnection observer, int blocker, Task<HttpResponseMessage> pending)
        {
            var until = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < until)
            {
                Assert.That(pending.IsCompleted, Is.False, "HTTP update must remain blocked before fixture competing write");
                await using var check = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock' AND query LIKE '%UPDATE%NewsPosts%' AND @blocker=ANY(pg_blocking_pids(pid)))", observer);
                check.Parameters.AddWithValue("blocker", blocker);
                if ((bool)(await check.ExecuteScalarAsync())!) return;
                await Task.Delay(20);
            }
            Assert.Fail("No HTTP NewsPosts UPDATE observed waiting on the owned SHARE lock within 8 seconds");
        }
        async Task FixtureWrite(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, JsonNode row)
        {
            await using var write = new NpgsqlCommand("UPDATE \"NewsPosts\" SET \"Slug\"=@slug,\"Title\"=@title,\"Summary\"=@summary,\"BodyMarkdown\"=@body WHERE \"Id\"=@id", connection, transaction);
            write.Parameters.AddWithValue("slug", row["slug"]!.GetValue<string>());
            write.Parameters.AddWithValue("title", row["title"]!.GetValue<string>());
            write.Parameters.AddWithValue("summary", row["summary"]?.GetValue<string>() ?? (object)DBNull.Value);
            write.Parameters.AddWithValue("body", row["bodyMarkdown"]!.GetValue<string>());
            write.Parameters.AddWithValue("id", id);
            Assert.That(await write.ExecuteNonQueryAsync(), Is.EqualTo(1));
        }
        await using var blocker = new NpgsqlConnection(env.Connection); await blocker.OpenAsync();
        await using var observer = new NpgsqlConnection(env.Connection); await observer.OpenAsync();
        // A waiting UPDATE proves the endpoint already loaded its originals (and checked any new slug).
        // The competing writer is an independent fixture transaction, not a second application SQL reader.
        var fields = new[] { "title", "summary", "bodyMarkdown", "slug" };
        for (var phase = 0; phase < 5; phase++)
        {
            var id = env.Id(0); var original = expected[id].DeepClone(); var input = Input(original);
            string? changed = phase < fields.Length ? fields[phase] : null;
            if (changed != null) input[changed] = "http-" + phase;
            var competing = original.DeepClone();
            foreach (var field in fields.Where(f => f != changed)) competing[field] = "fixture-" + phase + "-" + field.ToLowerInvariant();
            var projected = original.DeepClone(); if (changed != null) projected[changed] = input[changed]!.DeepClone();
            using var request = await Request(input, original["slug"]!.GetValue<string>());
            // A second real HTTP request overlaps phase 0, on a separate row. Its SQL may be pipelined.
            var other = expected[env.Id(61)].DeepClone(); var otherInput = Input(other); otherInput["title"] = "overlapping-http";
            using var otherRequest = phase == 0 ? await Request(otherInput, other["slug"]!.GetValue<string>()) : null;
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var acquire = new NpgsqlCommand("SET LOCAL lock_timeout='3s'; LOCK TABLE \"NewsPosts\" IN SHARE MODE", blocker, transaction)) await acquire.ExecuteNonQueryAsync();
            Task<HttpResponseMessage>? pending = null, second = null; var committed = false;
            var before = DateTime.UtcNow;
            try
            {
                pending = client.SendAsync(request);
                await WaitForUpdate(observer, blocker.ProcessID, pending);
                if (otherRequest != null)
                {
                    second = client.SendAsync(otherRequest);
                    await Task.Delay(100);
                    Assert.That(second.IsCompleted, Is.False, "Second HTTP request must overlap the blocked first request");
                    Assert.That(pending.IsCompleted, Is.False);
                }
                await FixtureWrite(blocker, transaction, id, competing);
                await transaction.CommitAsync(); committed = true;
            }
            finally { if (!committed) await transaction.RollbackAsync(); }
            using var response = await pending!.WaitAsync(TimeSpan.FromSeconds(10));
            var storedResponse = await Success(response, projected, before, DateTime.UtcNow);
            var merged = competing.DeepClone();
            if (changed != null) merged[changed] = input[changed]!.DeepClone();
            merged["updatedAt"] = storedResponse["updatedAt"]!.DeepClone(); expected[id] = merged;
            if (second != null)
            {
                using var secondResponse = await second.WaitAsync(TimeSpan.FromSeconds(10));
                other["title"] = "overlapping-http";
                expected[env.Id(61)] = await Success(secondResponse, other, before, DateTime.UtcNow);
            }
            await State(); snapshot = await env.Snapshot();
            using var readRequest = new HttpRequestMessage(HttpMethod.Get, "/api/news/admin/posts/" + merged["slug"]!.GetValue<string>());
            readRequest.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" + Auth("admin"));
            using var readResponse = await client.SendAsync(readRequest);
            Assert.That(readResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Equal(JsonNode.Parse(await readResponse.Content.ReadAsStringAsync()), merged);
            await State();
        }
        // Force a real unique-index conflict after the endpoint's availability check, without deleting rows.
        var collisionOriginal = expected[env.Id(0)].DeepClone();
        var collisionInput = Input(collisionOriginal); collisionInput["slug"] = "contended-unique"; collisionInput["title"] = "must-rollback";
        using var collisionRequest = await Request(collisionInput, collisionOriginal["slug"]!.GetValue<string>());
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            await using (var acquire = new NpgsqlCommand("SET LOCAL lock_timeout='3s'; LOCK TABLE \"NewsPosts\" IN SHARE MODE", blocker, transaction)) await acquire.ExecuteNonQueryAsync();
            Task<HttpResponseMessage>? pending = null; var committed = false;
            try
            {
                pending = client.SendAsync(collisionRequest);
                await WaitForUpdate(observer, blocker.ProcessID, pending);
                var winner = expected[env.Id(60)].DeepClone(); winner["slug"] = "contended-unique";
                await FixtureWrite(blocker, transaction, env.Id(60), winner);
                await transaction.CommitAsync(); committed = true; expected[env.Id(60)] = winner;
            }
            finally { if (!committed) await transaction.RollbackAsync(); }
            using var response = await pending!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.Location, Is.Null);
        }
        await State();
    }
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}verifier?.Dispose();}
}
