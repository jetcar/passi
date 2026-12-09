using System.Net;
using System.Text;
using System.Text.Json;
using Models;
using NodaTime;
using NUnit.Framework;
using Microsoft.EntityFrameworkCore;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private SessionTempRecord SeedActive(UserDb user, int order = 1, SessionStatus? sqlStatus = null,
        bool expiredSql = false, bool cached = true)
    {
        using var db = Database();
        var id = Guid.NewGuid();
        var expiry = DateTime.UtcNow.AddMinutes(expiredSql ? -5 : 5);
        db.Sessions.Add(new SimpleSessionDb
        {
            Guid = id, UserId = user.Id, Status = sqlStatus, ExpirationTime = Instant.FromDateTimeUtc(expiry),
            SignedHashNew = "synthetic-active-signature"
        });
        db.SaveChanges();
        var created = Instant.FromUtc(2020, 1, 1, 0, 0) + Duration.FromSeconds(order);
        db.Database.ExecuteSqlInterpolated($"UPDATE \"Sessions\" SET \"CreationTime\"={created} WHERE \"Guid\"={id}");
        var value = new SessionTempRecord
        {
            Guid = id, UserId = user.Id, UserGuid = user.Guid, Email = user.EmailHash,
            ClientId = "synthetic-active-client", RandomString = "synthetic-active-challenge", CheckColor = "blue",
            CheckNumber = 42, ReturnUrl = "https://client.example:8443/path?x=1", Status = sqlStatus,
            PublicCertThumbprint = "synthetic-active-thumb", ExpirationTime = expiry, ErrorMessage = "synthetic-active-error"
        };
        if (cached) redis.Add(id.ToString(), value, TimeSpan.FromMinutes(2));
        return value;
    }

    private async Task<HttpResponseMessage> ActiveRequest(string? input, string media = "application/json", string? accept = null, string? charset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/GetActiveSession");
        if (input != null) request.Content = new StringContent(input, Encoding.UTF8, media);
        if (accept != null) request.Headers.Add("Accept", accept);
        if (charset != null) request.Headers.Add("Accept-Charset", charset);
        request.Headers.Add("X-Correlation-Id", "active-contract");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "active-contract");
        return response;
    }

    private async Task AssertActive(string? device, SessionTempRecord? expected, IEnumerable<SessionTempRecord> tracked,
        int color = 1, string? host = "client.example", string? accept = null, string? charset = null, string contentType = "application/json", string? input = null)
    {
        var records = tracked.ToArray();
        var before = records.Select(r => PersistentSessionSnapshot(r.Guid)).ToArray();
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var keys = records.Select(r => typeof(SessionTempRecord).FullName + "." + r.Guid).ToArray();
        var cacheBefore = keys.Select(raw.GetValue).ToArray();
        // Absolute expiry detects renewal without assuming Redis wall time is monotonic.
        var expiryBefore = keys.Select(k => long.Parse(raw.Custom("PEXPIRETIME", k).Text)).ToArray();
        using var response = await ActiveRequest(input ?? JsonSerializer.Serialize(new { deviceId = device }), accept: accept, charset: charset);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        if (expected == null)
        {
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(text, Is.Empty);
        }
        else
        {
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(contentType + "; charset=" + (charset ?? "utf-8")));
            using var body = JsonDocument.Parse(text);
            var root = body.RootElement;
            Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[]
                { "sender", "confirmationColor", "confirmationNumber", "sessionId", "expirationTime", "randomString", "returnHost", "accountGuid" }));
            Assert.That(root.GetProperty("sender").GetString(), Is.EqualTo(expected.ClientId));
            Assert.That(root.GetProperty("confirmationColor").GetInt32(), Is.EqualTo(color));
            if (expected.CheckNumber.HasValue) Assert.That(root.GetProperty("confirmationNumber").GetInt32(), Is.EqualTo(expected.CheckNumber));
            else Assert.That(root.GetProperty("confirmationNumber").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(root.GetProperty("sessionId").GetString(), Is.EqualTo(expected.Guid.ToString()));
            Assert.That(root.GetProperty("accountGuid").GetString(), Is.EqualTo(expected.UserGuid.ToString()));
            Assert.That(root.GetProperty("randomString").GetString(), Is.EqualTo(expected.RandomString));
            Assert.That(root.GetProperty("returnHost").GetString(), Is.EqualTo(host));
            var timestamp = expected.ExpirationTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.') + "Z";
            Assert.That(root.GetProperty("expirationTime").GetString(), Is.EqualTo(timestamp));
            await PublicHttpContractTests.AssertBodyEncoding(response, text, charset ?? "utf-8");
        }
        for (var index = 0; index < records.Length; index++)
        {
            Assert.That(PersistentSessionSnapshot(records[index].Guid), Is.EqualTo(before[index]));
            Assert.That(raw.GetValue(keys[index]), Is.EqualTo(cacheBefore[index]));
            var expiry = long.Parse(raw.Custom("PEXPIRETIME", keys[index]).Text);
            Assert.That(expiry, Is.EqualTo(expiryBefore[index]));
        }
    }

    [TestCase("linked")]
    [TestCase("other-linked")]
    [TestCase("primary-only")]
    [TestCase("unknown")]
    public async Task ActiveSessionRequiresExplicitDeviceLink(string kind)
    {
        var f = SeedSync();
        var user = kind == "other-linked" ? f.OtherLinked : kind == "primary-only" ? f.PrimaryOnly : f.Linked;
        var session = SeedActive(user);
        await AssertActive(kind == "unknown" ? "unknown" : f.Device, kind is "primary-only" or "unknown" ? null : session, [session]);
    }

    [TestCase(null, false, true)]
    [TestCase(SessionStatus.Error, false, true)]
    [TestCase(SessionStatus.Confirmed, false, false)]
    [TestCase(SessionStatus.Canceled, false, false)]
    [TestCase((SessionStatus)99, false, true)]
    [TestCase(null, true, false)]
    public async Task ActiveSessionUsesSqlStatusAndExpiry(SessionStatus? status, bool expired, bool eligible)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked, sqlStatus: status, expiredSql: expired);
        await AssertActive(f.Device, eligible ? session : null, [session]);
    }

    [TestCase("newest")]
    [TestCase("newest-excluded")]
    [TestCase("newest-cache-absent")]
    public async Task ActiveSessionSelectsLatestEligibleWithoutCacheFallback(string scenario)
    {
        var f = SeedSync();
        var older = SeedActive(f.Linked, order: 1);
        var newer = SeedActive(f.OtherLinked, order: 2, sqlStatus: scenario == "newest-excluded" ? SessionStatus.Confirmed : SessionStatus.Error,
            cached: scenario != "newest-cache-absent");
        await AssertActive(f.Device, scenario == "newest" ? newer : scenario == "newest-excluded" ? older : null, [older, newer]);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ActiveSessionDoesNotRecheckCachedExpiryOrCanceledStatus(bool expiredCache)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        if (expiredCache) session.ExpirationTime = DateTime.UtcNow.AddDays(-1);
        else session.Status = SessionStatus.Canceled;
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        await AssertActive(f.Device, session, [session]);
    }

    [TestCase("blue", 1)]
    [TestCase("red", 2)]
    [TestCase("green", 3)]
    [TestCase("yellow", 4)]
    [TestCase("17", 17)]
    [TestCase("-1", -1)]
    [TestCase(" blue ", 1)]
    [TestCase("blue, red", 3)]
    [TestCase("2147483647", 2147483647)]
    [TestCase("-2147483648", -2147483648)]
    public async Task ActiveSessionParsesDotnetColorEnum(string value, int expected)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        session.CheckColor = value;
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        await AssertActive(f.Device, session, [session], color: expected);
    }

    [TestCase("Blue")]
    [TestCase("")]
    [TestCase(null)]
    [TestCase("2147483648")]
    [TestCase("-2147483649")]
    [TestCase("1,2")]
    public async Task ActiveSessionInvalidColorUsesErrorMiddleware(string? color)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        session.CheckColor = color;
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        var before = PersistentSessionSnapshot(session.Guid);
        using var response = await ActiveRequest(JsonSerializer.Serialize(new { deviceId = f.Device }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var body = JsonDocument.Parse(text);
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
        Assert.That(PersistentSessionSnapshot(session.Guid), Is.EqualTo(before));
        Assert.That(redis.Get<SessionTempRecord>(session.Guid.ToString()).CheckColor, Is.EqualTo(color));
    }

    [TestCase("https://EXAMPLE.com:8443/a?x=1", "example.com")]
    [TestCase("not a url", "not a url")]
    [TestCase("/relative", "/relative")]
    [TestCase(null, null)]
    [TestCase("mailto:user@example.com", "example.com")]
    [TestCase("https://MÜNCHEN.de/a", "münchen.de")]
    [TestCase("https://xn--mnchen-3ya.de/a", "xn--mnchen-3ya.de")]
    [TestCase("https://[::1]:443/x", "[::1]")]
    [TestCase("https://[fe80::1%25eth0]/", "[fe80::1]")]
    [TestCase("urn:example:abc", "")]
    [TestCase("file:///C:/x", "")]
    [TestCase("//server/share", "server")]
    [TestCase("http://127.1", "127.0.0.1")]
    [TestCase("mailto:example.com", "example.com")]
    [TestCase("https://%65xample.com", "https://%65xample.com")]
    [TestCase("https://[fe80::1%25eth0]:bad/x", "https://[fe80::1%25eth0]:bad/x")]
    [TestCase("https://[fe80::1%25eth0]:99999/x", "https://[fe80::1%25eth0]:99999/x")]
    [TestCase("1bad://[fe80::1%25eth0]/x", "1bad://[fe80::1%25eth0]/x")]
    [TestCase("https://example.com\\@evil.com/x", "https://example.com\\@evil.com/x")]
    public async Task ActiveSessionReturnsUriHostOrOriginalValue(string? url, string? expectedHost)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        session.ReturnUrl = url;
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        await AssertActive(f.Device, session, [session], host: expectedHost);
    }

    [Test]
    public async Task ActiveSessionPreservesNullableDtoFields()
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        session.ClientId = null; session.CheckNumber = null; session.RandomString = null; session.ReturnUrl = null;
        session.UserGuid = Guid.Empty;
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        await AssertActive(f.Device, session, [session], host: null);
    }

    [TestCase("{}", "application/json", 200, null)]
    [TestCase("{\"deviceId\":null}", "application/json", 200, null)]
    [TestCase("{\"deviceId\":null,\"guids\":123}", "application/json", 200, null)]
    [TestCase(null, "application/json", 415, null)]
    [TestCase("", "application/json", 400, "")]
    [TestCase("null", "application/json", 400, "")]
    [TestCase("{", "application/json", 400, "$")]
    [TestCase("{\"deviceId\":42}", "application/json", 400, "$.deviceId")]
    [TestCase("{\"deviceId\":42,\"DeviceId\":\"unknown\"}", "application/json", 400, "$.deviceId")]
    [TestCase("{}", "text/plain", 415, null)]
    public async Task ActiveSessionBodyBinding(string? input, string media, int status, string? key)
    {
        using var response = await ActiveRequest(input, media);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That((int)response.StatusCode, Is.EqualTo(status), text);
        if (status == 200)
        {
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(text, Is.Empty);
        }
        else
        {
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            AssertSyncProblem(text, status, key);
        }
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    public async Task ActiveSessionOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Auth/GetActiveSession", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/json", null, "text/json")]
    [TestCase("application/xml", null, "application/json")]
    [TestCase("application/json", "utf-16", "application/json")]
    public async Task ActiveSessionNegotiatesDto(string accept, string? charset, string contentType)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        await AssertActive(f.Device, session, [session], accept: accept, charset: charset, contentType: contentType);
    }

    [Test]
    public async Task ActiveSessionReturnsCachedGuidEvenWhenDifferentFromSelectedSqlKey()
    {
        var f = SeedSync();
        var selected = SeedActive(f.Linked);
        var cached = Newtonsoft.Json.JsonConvert.DeserializeObject<SessionTempRecord>(Newtonsoft.Json.JsonConvert.SerializeObject(selected))!;
        cached.Guid = Guid.NewGuid();
        redis.Add(selected.Guid.ToString(), cached, TimeSpan.FromMinutes(2));
        await AssertActive(f.Device, cached, [selected]);
    }

    [TestCase("uppercase")]
    [TestCase("duplicate-last-valid")]
    [TestCase("duplicate-last-unknown")]
    public async Task ActiveSessionDevicePropertyCaseAndDuplicateOrder(string variant)
    {
        var f = SeedSync();
        var session = SeedActive(f.Linked);
        var value = JsonSerializer.Serialize(f.Device);
        var input = variant switch
        {
            "uppercase" => "{\"DEVICEID\":" + value + "}",
            "duplicate-last-valid" => "{\"deviceId\":\"unknown\",\"DeviceId\":" + value + "}",
            _ => "{\"deviceId\":" + value + ",\"DeviceId\":\"unknown\"}"
        };
        await AssertActive(f.Device, variant == "duplicate-last-unknown" ? null : session, [session], input: input);
    }

    [TestCase(31, 200)]
    [TestCase(32, 400)]
    public async Task ActiveSessionIgnoredPropertyStillEnforcesJsonDepth(int depth, int status)
    {
        var input = "{\"guids\":" + new string('[', depth) + "0" + new string(']', depth) + "}";
        using var response = await ActiveRequest(input);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        if (status == 200) Assert.That(text, Is.Empty);
        else AssertSyncProblem(text, 400, "$.guids");
    }
}
