using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NUnit.Framework;
using passi_webapi.DeviceSecurity;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private sealed class ContractNotificationRecorder : NotificationsService.IFirebaseService
    {
        public string SendNotification(string clientToken, string title, string body, string notification, Guid sessionId)
        {
            if (clientToken.StartsWith("contract-fail-", StringComparison.Ordinal)) throw new InvalidOperationException("Synthetic notification failure");
            var directory = NotificationDirectory();
            File.WriteAllText(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), JsonSerializer.Serialize(new
                { token = clientToken, title, payload = body, host = notification, sessionId }));
            return "";
        }
    }

    private static string NotificationDirectory()
    {
        var path = Environment.GetEnvironmentVariable("PASSI_CONTRACT_NOTIFICATION_DIR");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("An absolute PASSI_CONTRACT_NOTIFICATION_DIR is required for Start contracts.");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record StartFixture(UserDb User, DeviceDb[] Devices);
    private StartFixture SeedStart(string variant = "linked")
    {
        _ = NotificationDirectory();
        using var db = Database();
        var unique = Guid.NewGuid().ToString("N");
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + ":start:" + unique };
        var first = new DeviceDb { DeviceId = unique, Platform = "contract", NotificationToken = "contract-token-" + unique };
        if (variant is "blank-device" or "unicode-blank-device") { first.DeviceId = variant == "blank-device" ? "   " : "\u0085"; first.Platform = unique; }
        if (variant == "short") first.DeviceId = unique[..8];
        if (variant == "ten") first.DeviceId = unique[..10];
        if (variant == "eleven") first.DeviceId = unique[..11];
        if (variant == "blank-platform") first.Platform = "  ";
        if (variant == "no-token") first.NotificationToken = null!;
        if (variant == "blank-token") first.NotificationToken = string.Concat(unique.Select(c => " \t\r\n"[c % 4]));
        if (variant == "failure") first.NotificationToken = "contract-fail-" + unique;
        var devices = new List<DeviceDb>();
        db.Users.Add(user);
        if (variant != "no-devices")
        {
            devices.Add(first);
            db.Devices.Add(first);
            if (variant == "primary") user.Device = first;
            else db.UserDevices.Add(new UserDeviceDb { User = user, Device = first });
            if (variant == "linked-and-primary") user.Device = first;
            if (variant is "two" or "duplicate-id" or "fallback")
            {
                var second = new DeviceDb { DeviceId = variant is "duplicate-id" or "fallback" ? first.DeviceId : unique + "2", Platform = "other", NotificationToken = "contract-second-" + unique };
                devices.Add(second);
                db.Devices.Add(second);
                if (variant == "fallback") { first.NotificationToken = null!; user.Device = second; }
                else db.UserDevices.Add(new UserDeviceDb { User = user, Device = second });
            }
        }
        if (variant != "no-cert") db.Certificates.Add(new CertificateDb { User = user, Thumbprint = unique, PublicCert = "not-parsed-by-start" });
        db.SaveChanges();
        return new(user, devices.ToArray());
    }

    private static string StartBody(StartFixture f, int color = 1, int? number = 42, string url = "https://CLIENT.example/path") => JsonSerializer.Serialize(new
        { username = f.User.EmailHash, clientId = "synthetic-client", randomString = "challenge-é😀", returnUrl = url, checkColor = color, checkNumber = number });

    private async Task<HttpResponseMessage> StartRequest(string body, string media = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/Start");
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "start-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "start-contract");
        return response;
    }

    private static JsonElement[] StartNotifications(Guid id) => Directory.EnumerateFiles(NotificationDirectory(), "*.json")
        .Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone())
        .Where(value => value.GetProperty("sessionId").GetGuid() == id).ToArray();

    private async Task<Guid> AssertStarted(HttpResponseMessage response, StartFixture f, string[] names, int color = 1, int? number = 42, string url = "https://CLIENT.example/path")
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        using var body = JsonDocument.Parse(text);
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "sessionId", "registeredDevices" }));
        var id = body.RootElement.GetProperty("sessionId").GetGuid();
        Assert.That(id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(body.RootElement.GetProperty("registeredDevices").EnumerateArray().Select(e => e.GetString()), Is.EquivalentTo(names));
        using var db = Database();
        var sql = db.Sessions.AsNoTracking().Single(s => s.Guid == id);
        var cached = redis.Get<SessionTempRecord>(id.ToString());
        Assert.That(sql.UserId, Is.EqualTo(f.User.Id));
        Assert.That(sql.Status, Is.Null);
        Assert.That(sql.SignedHashNew, Is.Null);
        Assert.That(sql.ModifiedById, Is.Null);
        Assert.That(cached.Guid, Is.EqualTo(id));
        Assert.That(cached.UserId, Is.EqualTo(f.User.Id));
        Assert.That(cached.UserGuid, Is.EqualTo(f.User.Guid));
        Assert.That(cached.Email, Is.EqualTo(f.User.EmailHash));
        Assert.That(cached.ClientId, Is.EqualTo("synthetic-client"));
        Assert.That(cached.RandomString, Is.EqualTo("challenge-é😀"));
        Assert.That(cached.CheckColor, Is.EqualTo(((WebApiDto.Auth.Color)color).ToString()));
        Assert.That(cached.CheckNumber, Is.EqualTo(number));
        Assert.That(cached.ReturnUrl, Is.EqualTo(url));
        Assert.That(cached.Status, Is.Null);
        Assert.That(cached.ErrorMessage, Is.Null);
        Assert.That(cached.PublicCertThumbprint, Is.Null);
        Assert.That((cached.ExpirationTime - DateTime.UtcNow).TotalSeconds, Is.InRange(105, 121));
        Assert.That(Math.Abs((cached.ExpirationTime - sql.ExpirationTime.ToDateTimeUtc()).Ticks), Is.LessThan(10));
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        Assert.That(long.Parse(raw.Custom("PTTL", typeof(SessionTempRecord).FullName + "." + id).Text), Is.InRange(105000L, 121000L));
        return id;
    }

    private static string StartDisplay(DeviceDb d) => (string.IsNullOrWhiteSpace(d.Platform) ? "Registered device" : d.Platform) + " (" + (d.DeviceId.Length <= 10 ? d.DeviceId : d.DeviceId[..8]) + ")";

    private string StartAccountSnapshot(StartFixture f)
    {
        using var db = Database();
        var ids = f.Devices.Select(d => d.Id).ToArray();
        return JsonSerializer.Serialize(new
        {
            User = db.Users.AsNoTracking().Where(u => u.Id == f.User.Id).Select(u => new { u.Id, u.Guid, u.EmailHash, u.DeviceId, u.CreationTime, u.ModifiedTime, u.ModifiedById }).Single(),
            Devices = db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).OrderBy(d => d.Id).Select(d => new { d.Id, d.DeviceId, d.Platform, d.NotificationToken, d.CreationTime, d.ModifiedTime, d.ModifiedById }).ToArray(),
            Links = db.UserDevices.AsNoTracking().Where(l => l.UserId == f.User.Id).OrderBy(l => l.Id).Select(l => new { l.Id, l.DeviceId, l.UserId, l.CreationTime, l.ModifiedTime, l.ModifiedById }).ToArray(),
            Certificates = db.Certificates.AsNoTracking().Where(c => c.UserId == f.User.Id).Select(c => new { c.Thumbprint, c.PublicCert, c.UserId, c.CreationTime, c.ModifiedTime, c.ModifiedById }).ToArray()
        });
    }

    [TestCase("linked")]
    [TestCase("primary")]
    [TestCase("linked-and-primary")]
    [TestCase("two")]
    [TestCase("short")]
    [TestCase("ten")]
    [TestCase("eleven")]
    [TestCase("blank-platform")]
    [TestCase("no-token")]
    [TestCase("blank-token")]
    [TestCase("fallback")]
    public async Task StartRegisteredDevicesAndNotificationGrants(string variant)
    {
        var f = SeedStart(variant);
        var accountBefore = StartAccountSnapshot(f);
        var expectedDevices = variant == "fallback" ? f.Devices.Take(1).ToArray() : f.Devices;
        using var response = await StartRequest(StartBody(f));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        var id = await AssertStarted(response, f, expectedDevices.Select(StartDisplay).ToArray());
        var notifications = StartNotifications(id);
        var targets = f.Devices.Where(d => !string.IsNullOrWhiteSpace(d.NotificationToken)).ToArray();
        Assert.That(notifications.Length, Is.EqualTo(targets.Length));
        using var db = Database();
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        foreach (var target in targets)
        {
            var note = notifications.Single(n => n.GetProperty("token").GetString() == target.NotificationToken);
            Assert.That(note.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "token", "title", "payload", "host", "sessionId" }));
            Assert.That(note.GetProperty("title").GetString(), Is.EqualTo("Passi login"));
            Assert.That(note.GetProperty("host").GetString(), Is.EqualTo("client.example"));
            using var payload = JsonDocument.Parse(note.GetProperty("payload").GetString()!);
            var p = payload.RootElement;
            Assert.That(p.EnumerateObject().Select(v => v.Name), Is.EquivalentTo(new[] { "Sender", "SessionId", "ReturnHost", "AccountGuid", "DeviceId", "UnlinkToken", "ApiBaseUrl" }));
            Assert.That(p.GetProperty("Sender").GetString(), Is.EqualTo("synthetic-client"));
            Assert.That(p.GetProperty("SessionId").GetGuid(), Is.EqualTo(id));
            Assert.That(p.GetProperty("AccountGuid").GetGuid(), Is.EqualTo(f.User.Guid));
            Assert.That(p.GetProperty("DeviceId").GetString(), Is.EqualTo(target.DeviceId));
            Assert.That(p.GetProperty("ReturnHost").GetString(), Is.EqualTo("client.example"));
            Assert.That(p.GetProperty("ApiBaseUrl").GetString(), Is.EqualTo("https://contract.example/passiapi"));
            var token = p.GetProperty("UnlinkToken").GetString()!;
            Assert.That(token, Does.Match("^[0-9A-F]{64}$"));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            var grant = redis.Get<DeviceUnlinkGrant>(hash);
            Assert.That(grant.UserId, Is.EqualTo(f.User.Id));
            Assert.That(grant.DeviceId, Is.EqualTo(target.Id));
            Assert.That(grant.UserDeviceId, Is.EqualTo(db.UserDevices.Where(l => l.UserId == f.User.Id && l.DeviceId == target.Id).Select(l => (long?)l.Id).SingleOrDefault()));
            Assert.That((grant.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds, Is.InRange(880, 901));
            Assert.That(long.Parse(raw.Custom("PTTL", typeof(DeviceUnlinkGrant).FullName + "." + hash).Text), Is.InRange(880000L, 901000L));
        }
        Assert.That(StartAccountSnapshot(f), Is.EqualTo(accountBefore));
    }

    [TestCase("no-devices")]
    [TestCase("no-cert")]
    [TestCase("blank-device")]
    [TestCase("unicode-blank-device")]
    public async Task StartRejectsUnusableAccount(string variant)
    {
        var f = SeedStart(variant);
        using var response = await StartRequest(StartBody(f));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("No registered devices available for login approval"));
        using var db = Database();
        Assert.That(db.Sessions.Any(s => s.UserId == f.User.Id), Is.False);
    }

    [TestCase(0, null)]
    [TestCase(-1, -1)]
    [TestCase(99, 1000)]
    [TestCase(4, int.MaxValue)]
    public async Task StartNumericValuesArePreserved(int color, int? number)
    {
        var f = SeedStart("no-token");
        using var response = await StartRequest(StartBody(f, color, number));
        await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray(), color, number);
    }

    [TestCase("missing")]
    [TestCase("null")]
    [TestCase("empty")]
    [TestCase("whitespace")]
    public async Task StartRequiredStrings(string variant)
    {
        var properties = new[] { "Username", "ClientId", "RandomString", "ReturnUrl" };
        var json = variant == "missing" ? "{}" : JsonSerializer.Serialize(properties.ToDictionary(p => p,
            _ => variant == "null" ? null : variant == "empty" ? "" : " \t"));
        using var response = await StartRequest(json);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(text);
        var root = body.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
        Assert.That(root.GetProperty("title").GetString(), Is.EqualTo("One or more validation errors occurred."));
        Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(400));
        Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        var errors = root.GetProperty("errors");
        Assert.That(errors.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(properties));
        foreach (var p in properties) Assert.That(errors.GetProperty(p).EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "The " + p + " field is required." }));
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("{\"checkColor\":\"1\"}", "$.checkColor")]
    [TestCase("{\"checkColor\":\"blue\"}", "$.checkColor")]
    [TestCase("{\"checkColor\":null}", "$.checkColor")]
    [TestCase("{\"checkNumber\":1.5}", "$.checkNumber")]
    [TestCase("{\"checkNumber\":2147483648}", "$.checkNumber")]
    [TestCase("{\"username\":123,\"Username\":\"valid\"}", "$.username")]
    public async Task StartInvalidBody(string json, string key)
    {
        using var response = await StartRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, key);
    }

    [Test]
    public async Task StartUnknownUsername()
    {
        var f = new StartFixture(new UserDb { EmailHash = run + ":unknown:" + Guid.NewGuid() }, []);
        using var response = await StartRequest(StartBody(f));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("username not found"));
    }

    [Test]
    public async Task StartMissingColorQuotedNumberAndDuplicateStrings()
    {
        var f = SeedStart("no-token");
        var json = "{\"USERNAME\":" + JsonSerializer.Serialize(f.User.EmailHash) + ",\"ClientId\":\"wrong\",\"clientId\":\"synthetic-client\",\"randomString\":\"challenge-é😀\",\"returnUrl\":\"https://CLIENT.example/path\",\"checkNumber\":\"42\",\"unknown\":true}";
        using var response = await StartRequest(json, "application/vendor+json");
        await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray(), 0);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("PUT")]
    public async Task StartOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Auth/Start", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    public async Task StartUnsupportedMedia(string media)
    {
        using var response = await StartRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("text/json", "text/json; charset=utf-8")]
    [TestCase("application/vendor+json", "application/json; charset=utf-8")]
    public async Task StartResponseNegotiation(string accept, string expected)
    {
        var f = SeedStart("no-token");
        using var response = await StartRequest(StartBody(f), accept: accept);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(expected));
        await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray());
    }

    [TestCase("relative/path", "relative/path")]
    [TestCase("mailto:user@example.com", "example.com")]
    [TestCase("https://MÜNCHEN.de/x", "münchen.de")]
    public async Task StartReturnHost(string url, string host)
    {
        var f = SeedStart();
        using var response = await StartRequest(StartBody(f, url: url));
        var id = await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray(), url: url);
        Assert.That(StartNotifications(id).Single().GetProperty("host").GetString(), Is.EqualTo(host));
    }

    [TestCase("123456😀abc", "123456😀")]
    [TestCase("😀😀😀😀😀", "😀😀😀😀😀")]
    [TestCase("\uFEFF", "\uFEFF")]
    public async Task StartDeviceDisplayUsesUtf16(string deviceId, string shortId)
    {
        var f = SeedStart("no-token");
        using (var db = Database())
        {
            var device = db.Devices.Single(d => d.Id == f.Devices[0].Id);
            device.DeviceId = deviceId;
            device.Platform = " padded " + Guid.NewGuid().ToString("N");
            f.Devices[0].Platform = device.Platform;
            db.SaveChanges();
        }
        using var response = await StartRequest(StartBody(f));
        await AssertStarted(response, f, new[] { f.Devices[0].Platform + " (" + shortId + ")" });
    }

    [Test]
    public async Task StartDuplicateDeviceIdentifierFirstLinkedRowWins()
    {
        var f = SeedStart("duplicate-id");
        using var response = await StartRequest(StartBody(f));
        var id = await AssertStarted(response, f, new[] { StartDisplay(f.Devices[0]) });
        Assert.That(StartNotifications(id).Select(n => n.GetProperty("token").GetString()), Is.EqualTo(new[] { f.Devices[0].NotificationToken }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StartNotificationFailureRetainsCreatedState(bool secondFails)
    {
        var f = SeedStart(secondFails ? "two" : "failure");
        if (secondFails)
        {
            using var update = Database();
            update.Devices.Single(d => d.Id == f.Devices[1].Id).NotificationToken = "contract-fail-" + Guid.NewGuid().ToString("N");
            update.SaveChanges();
        }
        using var response = await StartRequest(StartBody(f));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.EqualTo("Synthetic notification failure"));
        using var db = Database();
        var sql = db.Sessions.AsNoTracking().Single(s => s.UserId == f.User.Id);
        Assert.That(sql.Status, Is.Null);
        Assert.That(redis.Get<SessionTempRecord>(sql.Guid.ToString()).Status, Is.Null);
        Assert.That(StartNotifications(sql.Guid).Length, Is.EqualTo(secondFails ? 1 : 0));
        // A failed send still follows grant issuance. Read-only scan of synthetic
        // dedicated store discovers that otherwise unreturned random token's grant.
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var grants = raw.ScanAllKeys(typeof(DeviceUnlinkGrant).FullName + ".*")
            .Select(k => redis.Get<DeviceUnlinkGrant>(k[(typeof(DeviceUnlinkGrant).FullName!.Length + 1)..]))
            .Where(g => g != null && g.UserId == f.User.Id).ToArray();
        Assert.That(grants.Length, Is.EqualTo(secondFails ? 2 : 1));
    }

    [Test]
    public async Task StartConcurrentRequestsCreateDistinctSessions()
    {
        var f = SeedStart("no-token");
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => StartRequest(StartBody(f))));
        var ids = new List<Guid>();
        foreach (var response in responses)
            using (response) ids.Add(await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray()));
        Assert.That(ids.Distinct().Count(), Is.EqualTo(4));
        using var db = Database();
        Assert.That(db.Sessions.Count(s => s.UserId == f.User.Id), Is.EqualTo(4));
    }

    [TestCase("+42", 200, 42)]
    [TestCase("-0", 200, 0)]
    [TestCase("00", 200, 0)]
    [TestCase(" 42", 400, 0)]
    [TestCase("42 ", 400, 0)]
    [TestCase("1e2", 400, 0)]
    public async Task StartQuotedNumberBoundary(string number, int status, int expected)
    {
        var f = SeedStart("no-token");
        var json = StartBody(f).Replace("\"checkNumber\":42", "\"checkNumber\":" + JsonSerializer.Serialize(number));
        using var response = await StartRequest(json);
        var text = await response.Content.ReadAsStringAsync();
        TestContext.Out.WriteLine("OBS quoted number " + JsonSerializer.Serialize(number) + " status " + (int)response.StatusCode + " " + text);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        if (status == 200) await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray(), number: expected);
        else AssertSyncProblem(text, 400, "$.checkNumber");
    }

    [Test]
    public async Task StartDisplaySplittingSurrogateUsesReplacement()
    {
        var f = SeedStart("no-token");
        using (var db = Database())
        {
            var device = db.Devices.Single(d => d.Id == f.Devices[0].Id);
            device.DeviceId = "1234567😀abc";
            device.Platform = Guid.NewGuid().ToString("N");
            f.Devices[0].Platform = device.Platform;
            db.SaveChanges();
        }
        using var response = await StartRequest(StartBody(f));
        await AssertStarted(response, f, new[] { f.Devices[0].Platform + " (1234567�)" });
    }

    [Test]
    public async Task StartPrimaryTokenFallbackAllowsBlankPrimaryIdentifier()
    {
        var f = SeedStart("fallback");
        using (var db = Database())
        {
            var primary = db.Devices.Single(d => d.Id == f.Devices[1].Id);
            primary.DeviceId = " \t";
            primary.Platform = Guid.NewGuid().ToString("N");
            db.SaveChanges();
        }
        using var response = await StartRequest(StartBody(f));
        var id = await AssertStarted(response, f, new[] { StartDisplay(f.Devices[0]) });
        var note = StartNotifications(id).Single();
        Assert.That(note.GetProperty("token").GetString(), Is.EqualTo(f.Devices[1].NotificationToken));
        using var payload = JsonDocument.Parse(note.GetProperty("payload").GetString()!);
        Assert.That(payload.RootElement.GetProperty("DeviceId").GetString(), Is.EqualTo(" \t"));
        var token = payload.RootElement.GetProperty("UnlinkToken").GetString()!;
        var grant = redis.Get<DeviceUnlinkGrant>(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))));
        Assert.That(grant.DeviceId, Is.EqualTo(f.Devices[1].Id));
        Assert.That(grant.UserDeviceId, Is.Null);
    }

    [Test]
    public async Task StartIdentifierDeduplicationIsCaseSensitive()
    {
        var f = SeedStart("two");
        using (var db = Database())
        {
            var first = db.Devices.Single(d => d.Id == f.Devices[0].Id);
            var second = db.Devices.Single(d => d.Id == f.Devices[1].Id);
            first.DeviceId = "case-a-" + Guid.NewGuid().ToString("N");
            f.Devices[0].DeviceId = first.DeviceId;
            second.DeviceId = first.DeviceId.ToUpperInvariant();
            f.Devices[1].DeviceId = second.DeviceId;
            db.SaveChanges();
        }
        using var response = await StartRequest(StartBody(f));
        var id = await AssertStarted(response, f, f.Devices.Select(StartDisplay).ToArray());
        Assert.That(StartNotifications(id).Length, Is.EqualTo(2));
    }

    [Test]
    public async Task StartPendingWorkflowThroughActiveCheckAndCancel()
    {
        var f = SeedStart("no-token");
        using var start = await StartRequest(StartBody(f));
        var id = await AssertStarted(start, f, f.Devices.Select(StartDisplay).ToArray());
        using var activeRequest = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/GetActiveSession")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { deviceId = f.Devices[0].DeviceId }), Encoding.UTF8, "application/json")
        };
        using var active = await client.SendAsync(activeRequest);
        Assert.That(active.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var activeBody = JsonDocument.Parse(await active.Content.ReadAsStringAsync());
        Assert.That(activeBody.RootElement.GetProperty("sessionId").GetGuid(), Is.EqualTo(id));
        Assert.That(activeBody.RootElement.GetProperty("randomString").GetString(), Is.EqualTo("challenge-é😀"));
        using var pending = await Request("/passiapi/api/Auth/check?sessionId=" + id);
        Assert.That(pending.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await pending.Content.ReadAsStringAsync(), Is.EqualTo("Waiting for response"));
        using var cancel = await Request("/passiapi/api/Auth/Cancel?sessionId=" + id);
        Assert.That(cancel.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var canceled = await Request("/passiapi/api/Auth/check?sessionId=" + id);
        Assert.That(canceled.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await canceled.Content.ReadAsStringAsync(), Is.EqualTo("User canceled"));
        using var db = Database();
        Assert.That(db.Sessions.Single(s => s.Guid == id).Status, Is.EqualTo(SessionStatus.Canceled));
        Assert.That(redis.Get<SessionTempRecord>(id.ToString()).Status, Is.EqualTo(SessionStatus.Canceled));
    }
}

