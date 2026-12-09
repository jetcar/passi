using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NodaTime;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private sealed record DevicesFixture(StartFixture Account, string Thumb, DeviceDb[] Linked);
    private DevicesFixture SeedDevices(string variant = "normal")
    {
        using var db = Database();
        var prefix = Guid.NewGuid().ToString("N");
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + ":devices:" + prefix };
        var primary = new DeviceDb { DeviceId = prefix + ":primary", Platform = "primary" };
        user.Device = primary;
        var first = new DeviceDb { DeviceId = "case-a-" + prefix, Platform = null! };
        var second = new DeviceDb { DeviceId = prefix + ":second", Platform = "  " };
        if (variant == "duplicates") second.DeviceId = first.DeviceId;
        if (variant == "blank") { first.DeviceId = ""; second.DeviceId = " \t"; second.Platform = prefix; }
        var linked = variant == "primary-only" ? Array.Empty<DeviceDb>() : new[] { first, second };
        db.Users.Add(user);
        foreach (var device in linked) db.UserDevices.Add(new UserDeviceDb { User = user, Device = device });
        var thumb = prefix + ":thumb";
        db.Certificates.Add(new CertificateDb { User = user, Thumbprint = thumb, PublicCert = "invalid-but-not-parsed", PrivateCert = "synthetic-private-not-returned" });
        var other = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + ":devices-other:" + prefix };
        db.UserDevices.Add(new UserDeviceDb { User = other, Device = new DeviceDb { DeviceId = prefix + ":other" } });
        db.SaveChanges();
        // Set real device timestamps after insertion (SaveChanges populates Added timestamps).
        for (var i = 0; i < linked.Length; i++)
        {
            linked[i].CreationTime = Instant.FromUtc(2025, 1, 1, 0, 0) + Duration.FromSeconds(i) + Duration.FromTicks(i == 0 ? 1200000 : 1234560);
            db.UserDevices.Single(l => l.UserId == user.Id && l.DeviceId == linked[i].Id).CreationTime = Instant.FromUtc(2025, 2, 1, 0, 0) - Duration.FromSeconds(i);
        }
        db.SaveChanges();
        return new(new(user, new[] { primary }.Concat(linked).ToArray()), thumb, linked);
    }

    private static string DevicesBody(DevicesFixture f, string? current = null) => JsonSerializer.Serialize(new
        { accountGuid = f.Account.User.Guid, thumbprint = f.Thumb, currentDeviceId = current });

    private async Task<HttpResponseMessage> DevicesRequest(string? json, string? media = "application/json", string? accept = null, string? charset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/Devices");
        if (json != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8);
            request.Content.Headers.ContentType = media == null ? null : System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        }
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        request.Headers.Add("X-Correlation-Id", "devices-contract");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "devices-contract");
        return response;
    }

    private static void AssertDevices(string text, IEnumerable<DeviceDb> expected, string? current)
    {
        using var body = JsonDocument.Parse(text);
        Assert.That(body.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
        var rows = body.RootElement.EnumerateArray().ToArray();
        var devices = expected.OrderByDescending(d => d.CreationTime).ToArray();
        Assert.That(rows.Length, Is.EqualTo(devices.Length));
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var device = devices[i];
            Assert.That(row.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "deviceId", "platform", "creationTime", "isCurrent" }));
            Assert.That(row.GetProperty("deviceId").GetString(), Is.EqualTo(device.DeviceId));
            Assert.That(row.GetProperty("platform").GetString(), Is.EqualTo(device.Platform));
            Assert.That(row.GetProperty("creationTime").GetRawText(), Is.EqualTo(JsonSerializer.Serialize(device.CreationTime.ToDateTimeUtc())));
            Assert.That(row.GetProperty("isCurrent").GetBoolean(), Is.EqualTo(device.DeviceId == current));
        }
    }

    [TestCase("normal", "first")]
    [TestCase("normal", "second")]
    [TestCase("normal", "upper")]
    [TestCase("normal", "padded")]
    [TestCase("normal", "null")]
    [TestCase("normal", "unknown")]
    [TestCase("primary-only", "null")]
    [TestCase("duplicates", "first")]
    [TestCase("blank", "empty")]
    [TestCase("blank", "space")]
    public async Task DevicesLinkedMembershipOrderAndCurrent(string variant, string currentKind)
    {
        var f = SeedDevices(variant);
        var current = currentKind switch { "first" => f.Linked[0].DeviceId, "second" => f.Linked[1].DeviceId,
            "upper" => f.Linked[0].DeviceId.ToUpperInvariant(), "padded" => " " + f.Linked[0].DeviceId + " ", "unknown" => "unknown", "empty" => "", "space" => " \t", _ => null };
        var before = StartAccountSnapshot(f.Account);
        using var response = await DevicesRequest(DevicesBody(f, current));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        AssertDevices(await response.Content.ReadAsStringAsync(), f.Linked, current);
        Assert.That(StartAccountSnapshot(f.Account), Is.EqualTo(before));
    }

    private static async Task AssertDevicesNotFound(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.EqualTo("Account not found"));
    }

    [TestCase("unknown-account")]
    [TestCase("foreign-thumb")]
    [TestCase("unknown-thumb")]
    [TestCase("null-thumb")]
    [TestCase("empty-thumb")]
    [TestCase("padded-thumb")]
    public async Task DevicesRequireOwnedCertificate(string variant)
    {
        var f = SeedDevices();
        var id = variant == "unknown-account" ? Guid.NewGuid() : f.Account.User.Guid;
        string? thumb = variant switch { "foreign-thumb" => SeedDevices().Thumb, "unknown-thumb" => "missing", "null-thumb" => null, "empty-thumb" => "", "padded-thumb" => " " + f.Thumb, _ => f.Thumb };
        var before = StartAccountSnapshot(f.Account);
        using var response = await DevicesRequest(JsonSerializer.Serialize(new { accountGuid = id, thumbprint = thumb }), accept: "text/plain");
        await AssertDevicesNotFound(response);
        Assert.That(StartAccountSnapshot(f.Account), Is.EqualTo(before));
    }

    [TestCase("{}")]
    [TestCase("{\"accountGuid\":\"00000000-0000-0000-0000-000000000000\"}")]
    public async Task DevicesMissingFieldsReachOwnershipCheck(string json)
    {
        using var response = await DevicesRequest(json);
        await AssertDevicesNotFound(response);
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("[]", "$")]
    [TestCase("{\"accountGuid\":null}", "$.accountGuid")]
    [TestCase("{\"accountGuid\":42}", "$.accountGuid")]
    [TestCase("{\"accountGuid\":\"bad\"}", "$.accountGuid")]
    [TestCase("{\"accountGuid\":\"00000000000000000000000000000000\"}", "$.accountGuid")]
    [TestCase("{\"thumbprint\":false}", "$.thumbprint")]
    [TestCase("{\"currentDeviceId\":[]}", "$.currentDeviceId")]
    [TestCase("{\"thumbprint\":123,\"Thumbprint\":\"valid\"}", "$.thumbprint")]
    public async Task DevicesInvalidBodyBinding(string json, string key)
    {
        using var response = await DevicesRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, key);
    }

    [Test]
    public async Task DevicesPropertyCasingDuplicateOrderAndUnknownField()
    {
        var f = SeedDevices();
        var json = "{\"ACCOUNTGUID\":\"" + f.Account.User.Guid.ToString().ToUpperInvariant() + "\",\"thumbprint\":\"wrong\",\"Thumbprint\":"
            + JsonSerializer.Serialize(f.Thumb) + ",\"currentDeviceId\":\"wrong\",\"CURRENTDEVICEID\":" + JsonSerializer.Serialize(f.Linked[0].DeviceId) + ",\"guids\":123}";
        using var response = await DevicesRequest(json, "application/vendor+json");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertDevices(await response.Content.ReadAsStringAsync(), f.Linked, f.Linked[0].DeviceId);
    }

    [TestCase(31, 200)]
    [TestCase(32, 400)]
    public async Task DevicesUnknownDepthBoundary(int depth, int status)
    {
        var f = SeedDevices();
        var json = DevicesBody(f)[..^1] + ",\"unknown\":" + new string('[', depth) + "0" + new string(']', depth) + "}";
        using var response = await DevicesRequest(json);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        var text = await response.Content.ReadAsStringAsync();
        if (status == 200) AssertDevices(text, f.Linked, null);
        else AssertSyncProblem(text, 400, "$.unknown");
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    [TestCase("OPTIONS")]
    public async Task DevicesOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Auth/Devices", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    [TestCase(null)]
    public async Task DevicesUnsupportedMedia(string? media)
    {
        using var response = await DevicesRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("application/json", null, "application/json; charset=utf-8")]
    [TestCase("text/json", null, "text/json; charset=utf-8")]
    [TestCase("application/vendor+json", null, "application/json; charset=utf-8")]
    [TestCase("application/xml", null, "application/json; charset=utf-8")]
    [TestCase("application/json", "utf-16", "application/json; charset=utf-16")]
    public async Task DevicesResponseNegotiation(string accept, string? charset, string expected)
    {
        var f = SeedDevices();
        using var response = await DevicesRequest(DevicesBody(f), accept: accept, charset: charset);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(expected));
        var text = await response.Content.ReadAsStringAsync();
        AssertDevices(text, f.Linked, null);
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset ?? "utf-8");
    }

    [TestCase("utf-16")]
    [TestCase("unicode")]
    public async Task DevicesUtf16Input(string charset)
    {
        var f = SeedDevices();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/Devices")
        { Content = new ByteArrayContent(Encoding.Unicode.GetBytes(DevicesBody(f))) };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json; charset=" + charset);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertDevices(await response.Content.ReadAsStringAsync(), f.Linked, null);
    }
    // DeviceId cannot be NULL in the migrated PostgreSQL schema; nullable-current
    // comparisons are exercised against actual persisted nonnull identifiers above.
}
