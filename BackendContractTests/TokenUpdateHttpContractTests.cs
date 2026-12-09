using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private async Task<HttpResponseMessage> TokenUpdateRequest(string json, string media = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Token/update");
        request.Content = new StringContent(json, Encoding.UTF8);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "token-update-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "token-update-contract");
        return response;
    }

    private static string TokenUpdateBody(string id, string token, string platform) => JsonSerializer.Serialize(new { deviceId = id, token, platform });
    private static async Task AssertTokenUpdated(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    private DeviceDb SeedTokenDevice(string? platform = "existing")
    {
        using var db = Database();
        var unique = Guid.NewGuid().ToString("N");
        var device = new DeviceDb { DeviceId = run + ":token-device:" + unique, NotificationToken = "token-" + unique, Platform = platform! };
        db.Devices.Add(device);
        db.SaveChanges();
        return device;
    }

    private string TokenDevicesSnapshot(params long[] ids)
    {
        using var db = Database();
        return JsonSerializer.Serialize(db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).OrderBy(d => d.Id).Select(d => new
            { d.Id, d.DeviceId, d.NotificationToken, d.Platform, d.CreationTime, d.ModifiedTime, d.ModifiedById }).ToArray());
    }

    [TestCase("ordinary")]
    [TestCase("preserve-whitespace")]
    [TestCase("unicode")]
    public async Task TokenUpdateInsertsExactValues(string variant)
    {
        var unique = Guid.NewGuid().ToString("N");
        var id = run + ":insert:" + unique;
        var token = "token-" + unique;
        var platform = "ios";
        if (variant == "preserve-whitespace") { id = " " + id + " "; token = " " + token + " "; platform = " ios "; }
        if (variant == "unicode") { id += "é😀"; token += "é😀"; platform = "平台😀"; }
        using var response = await TokenUpdateRequest(TokenUpdateBody(id, token, platform));
        await AssertTokenUpdated(response);
        using var db = Database();
        var device = db.Devices.AsNoTracking().Single(d => d.DeviceId == id);
        Assert.That(device.NotificationToken, Is.EqualTo(token));
        Assert.That(device.Platform, Is.EqualTo(platform));
        Assert.That(device.CreationTime.ToDateTimeUtc(), Is.InRange(DateTime.UtcNow.AddSeconds(-20), DateTime.UtcNow.AddSeconds(1)));
        Assert.That(device.ModifiedTime, Is.Not.Null);
        Assert.That(device.ModifiedById, Is.Null);
        Assert.That(db.UserDevices.Any(l => l.DeviceId == device.Id), Is.False);
        Assert.That(db.Users.Any(u => u.DeviceId == device.Id), Is.False);
    }

    [TestCase("existing")]
    [TestCase(null)]
    [TestCase("")]
    public async Task TokenUpdateDeviceMatchPreservesPlatformAndReplayAudit(string? platform)
    {
        var original = SeedTokenDevice(platform);
        var token = "replacement-" + Guid.NewGuid().ToString("N");
        using var response = await TokenUpdateRequest(TokenUpdateBody(original.DeviceId, token, "replacement-platform"));
        await AssertTokenUpdated(response);
        using (var db = Database())
        {
            var actual = db.Devices.AsNoTracking().Single(d => d.Id == original.Id);
            Assert.That(actual.DeviceId, Is.EqualTo(original.DeviceId));
            Assert.That(actual.NotificationToken, Is.EqualTo(token));
            Assert.That(actual.Platform, Is.EqualTo(platform));
            Assert.That(actual.CreationTime.ToDateTimeUtc().Ticks, Is.EqualTo(original.CreationTime.ToDateTimeUtc().Ticks / 10 * 10));
            Assert.That(actual.ModifiedTime, Is.Not.Null);
            Assert.That(actual.ModifiedById, Is.Null);
        }
        var snapshot = TokenDevicesSnapshot(original.Id);
        using var replay = await TokenUpdateRequest(TokenUpdateBody(original.DeviceId, token, "another-ignored-platform"));
        await AssertTokenUpdated(replay);
        Assert.That(TokenDevicesSnapshot(original.Id), Is.EqualTo(snapshot));
    }

    [Test]
    public async Task TokenUpdateTokenMatchRenamesLinkedDeviceWithoutRelinking()
    {
        var original = SeedTokenDevice();
        long userId, linkId;
        using (var db = Database())
        {
            var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + ":token-owner:" + Guid.NewGuid(), DeviceId = original.Id };
            var link = new UserDeviceDb { User = user, DeviceId = original.Id };
            db.UserDevices.Add(link);
            db.SaveChanges();
            userId = user.Id;
            linkId = link.Id;
        }
        var newId = run + ":renamed:" + Guid.NewGuid();
        using var response = await TokenUpdateRequest(TokenUpdateBody(newId, original.NotificationToken, "ignored"));
        await AssertTokenUpdated(response);
        using var verify = Database();
        var actual = verify.Devices.AsNoTracking().Single(d => d.NotificationToken == original.NotificationToken);
        Assert.That(actual.Id, Is.EqualTo(original.Id));
        Assert.That(actual.DeviceId, Is.EqualTo(newId));
        Assert.That(actual.Platform, Is.EqualTo(original.Platform));
        Assert.That(verify.Users.Single(u => u.Id == userId).DeviceId, Is.EqualTo(original.Id));
        Assert.That(verify.UserDevices.Single(l => l.Id == linkId).DeviceId, Is.EqualTo(original.Id));
    }

    [Test]
    public async Task TokenUpdateConflictingMatchesRollBack()
    {
        var first = SeedTokenDevice();
        var second = SeedTokenDevice();
        var before = TokenDevicesSnapshot(first.Id, second.Id);
        using var response = await TokenUpdateRequest(TokenUpdateBody(first.DeviceId, second.NotificationToken, "ignored"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
        Assert.That(TokenDevicesSnapshot(first.Id, second.Id), Is.EqualTo(before));
    }

    [Test]
    public async Task TokenUpdateConcurrentIdenticalInsertConverges()
    {
        var unique = Guid.NewGuid().ToString("N");
        var id = run + ":concurrent-token:" + unique;
        var token = "concurrent-token-" + unique;
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => TokenUpdateRequest(TokenUpdateBody(id, token, "ios"))));
        foreach (var response in responses) using (response) await AssertTokenUpdated(response);
        using var db = Database();
        Assert.That(db.Devices.Count(d => d.DeviceId == id || d.NotificationToken == token), Is.EqualTo(1));
    }

    [TestCase("missing")]
    [TestCase("null")]
    [TestCase("empty")]
    [TestCase("space")]
    public async Task TokenUpdateRequiredFields(string variant)
    {
        var fields = new[] { "Token", "DeviceId", "Platform" };
        var json = variant == "missing" ? "{}" : JsonSerializer.Serialize(fields.ToDictionary(f => f, _ => variant == "null" ? null : variant == "empty" ? "" : " \t"));
        using var response = await TokenUpdateRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
        Assert.That(root.GetProperty("title").GetString(), Is.EqualTo("One or more validation errors occurred."));
        Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(400));
        Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        Assert.That(root.GetProperty("errors").EnumerateObject().Select(p => p.Name), Is.EquivalentTo(fields));
        foreach (var field in fields) Assert.That(root.GetProperty("errors").GetProperty(field).EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "The " + field + " field is required." }));
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("{\"deviceId\":123}", "$.deviceId")]
    [TestCase("{\"token\":[]}", "$.token")]
    [TestCase("{\"platform\":false}", "$.platform")]
    [TestCase("{\"token\":123,\"Token\":\"valid\"}", "$.token")]
    public async Task TokenUpdateInvalidBinding(string json, string key)
    {
        using var response = await TokenUpdateRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, key);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    [TestCase("OPTIONS")]
    public async Task TokenUpdateOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Token/update", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    public async Task TokenUpdateUnsupportedMedia(string media)
    {
        using var response = await TokenUpdateRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("application/json")]
    [TestCase("text/plain")]
    [TestCase("application/xml")]
    public async Task TokenUpdateEmptySuccessIgnoresAccept(string accept)
    {
        var device = SeedTokenDevice();
        using var response = await TokenUpdateRequest(TokenUpdateBody(device.DeviceId, device.NotificationToken, "ignored"), accept: accept);
        await AssertTokenUpdated(response);
    }

    [Test]
    public async Task TokenUpdateCaseInsensitiveDuplicateLastBinding()
    {
        var device = SeedTokenDevice();
        var json = "{\"DEVICEID\":" + JsonSerializer.Serialize(device.DeviceId) + ",\"token\":\"wrong\",\"Token\":" + JsonSerializer.Serialize(device.NotificationToken) + ",\"PLATFORM\":\"ignored\",\"unknown\":42}";
        var before = TokenDevicesSnapshot(device.Id);
        using var response = await TokenUpdateRequest(json, "application/vendor+json");
        await AssertTokenUpdated(response);
        Assert.That(TokenDevicesSnapshot(device.Id), Is.EqualTo(before));
    }

    [TestCase("device", false)]
    [TestCase("token", false)]
    [TestCase("platform", false)]
    [TestCase("token", true)]
    public async Task TokenUpdateDatabaseLengthFailureRollsBack(string field, bool existing)
    {
        var original = existing ? SeedTokenDevice() : null;
        var id = original?.DeviceId ?? run + ":length:" + Guid.NewGuid();
        var token = "length-token-" + Guid.NewGuid();
        var platform = "ios";
        if (field == "device") id += new string('d', 257);
        if (field == "token") token += new string('t', 1025);
        if (field == "platform") platform = new string('p', 257);
        var before = original == null ? null : TokenDevicesSnapshot(original.Id);
        using var response = await TokenUpdateRequest(TokenUpdateBody(id, token, platform));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
        if (original != null) Assert.That(TokenDevicesSnapshot(original.Id), Is.EqualTo(before));
        else
        {
            using var db = Database();
            Assert.That(db.Devices.Any(d => d.DeviceId == id || d.NotificationToken == token), Is.False);
        }
    }

    [Test]
    public async Task TokenUpdateExistingPlatformIgnoresOversizeReplacement()
    {
        var original = SeedTokenDevice();
        var before = TokenDevicesSnapshot(original.Id);
        using var response = await TokenUpdateRequest(TokenUpdateBody(original.DeviceId, original.NotificationToken, new string('p', 257)));
        await AssertTokenUpdated(response);
        Assert.That(TokenDevicesSnapshot(original.Id), Is.EqualTo(before));
    }

    [Test]
    public async Task TokenUpdateMatchesCaseSensitively()
    {
        var original = SeedTokenDevice();
        var before = TokenDevicesSnapshot(original.Id);
        var id = original.DeviceId.ToUpperInvariant();
        var token = original.NotificationToken.ToUpperInvariant();
        using var response = await TokenUpdateRequest(TokenUpdateBody(id, token, "ios"));
        await AssertTokenUpdated(response);
        Assert.That(TokenDevicesSnapshot(original.Id), Is.EqualTo(before));
        using var db = Database();
        Assert.That(db.Devices.Single(d => d.DeviceId == id).Id, Is.Not.EqualTo(original.Id));
    }

    [TestCase(31, 200)]
    [TestCase(32, 400)]
    public async Task TokenUpdateUnknownDepthBoundary(int depth, int status)
    {
        var original = SeedTokenDevice();
        var before = TokenDevicesSnapshot(original.Id);
        var json = TokenUpdateBody(original.DeviceId, original.NotificationToken, "ignored")[..^1] + ",\"unknown\":" + new string('[', depth) + "0" + new string(']', depth) + "}";
        using var response = await TokenUpdateRequest(json);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        if (status == 200) await AssertTokenUpdated(response);
        else AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, "$.unknown");
        Assert.That(TokenDevicesSnapshot(original.Id), Is.EqualTo(before));
    }

    [Test]
    public async Task TokenUpdateAcceptsUtf16Body()
    {
        var original = SeedTokenDevice();
        var before = TokenDevicesSnapshot(original.Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Token/update")
        { Content = new ByteArrayContent(Encoding.Unicode.GetBytes(TokenUpdateBody(original.DeviceId, original.NotificationToken, "ignored"))) };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json; charset=utf-16");
        using var response = await client.SendAsync(request);
        await AssertTokenUpdated(response);
        Assert.That(TokenDevicesSnapshot(original.Id), Is.EqualTo(before));
    }
}
