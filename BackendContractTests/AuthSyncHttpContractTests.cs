using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private sealed record SyncFixture(string Device, UserDb Linked, UserDb OtherLinked, UserDb PrimaryOnly, long DeviceRow);

    private SyncFixture SeedSync()
    {
        using var db = Database();
        var prefix = run + ":http-sync:" + Guid.NewGuid().ToString("N");
        var device = new DeviceDb { DeviceId = prefix + ":device", Platform = "contract" };
        var linked = new UserDb { Guid = Guid.NewGuid(), EmailHash = prefix + ":linked" };
        var other = new UserDb { Guid = Guid.NewGuid(), EmailHash = prefix + ":other" };
        var primary = new UserDb { Guid = Guid.NewGuid(), EmailHash = prefix + ":primary", Device = device };
        db.Users.AddRange(linked, other, primary);
        db.UserDevices.AddRange(new UserDeviceDb { User = linked, Device = device }, new UserDeviceDb { User = other, Device = device });
        db.SaveChanges();
        return new SyncFixture(device.DeviceId, linked, other, primary, device.Id);
    }

    private string SyncSnapshot(SyncFixture f)
    {
        using var db = Database();
        var ids = new[] { f.Linked.Id, f.OtherLinked.Id, f.PrimaryOnly.Id };
        return JsonSerializer.Serialize(new
        {
            Users = db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).OrderBy(u => u.Id).Select(u => new
                { u.Id, u.Guid, u.EmailHash, u.DeviceId, u.CreationTime, u.ModifiedTime, u.ModifiedById }).ToArray(),
            Links = db.UserDevices.AsNoTracking().Where(l => ids.Contains(l.UserId)).OrderBy(l => l.Id).Select(l => new
                { l.Id, l.DeviceId, l.UserId, l.CreationTime, l.ModifiedTime, l.ModifiedById }).ToArray(),
            Device = db.Devices.AsNoTracking().Where(d => d.Id == f.DeviceRow).Select(d => new
                { d.Id, d.DeviceId, d.Platform, d.NotificationToken, d.CreationTime, d.ModifiedTime, d.ModifiedById }).Single()
        });
    }

    private async Task<HttpResponseMessage> SyncRequest(string? body, string media = "application/json", string? accept = null, string? charset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/SyncAccounts");
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, media);
        if (accept != null) request.Headers.Add("Accept", accept);
        if (charset != null) request.Headers.Add("Accept-Charset", charset);
        request.Headers.Add("X-Correlation-Id", "sync-contract");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "sync-contract");
        return response;
    }

    private static void AssertAccounts(string text, IEnumerable<UserDb> expected)
    {
        using var body = JsonDocument.Parse(text);
        Assert.That(body.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
        var values = body.RootElement.EnumerateArray().Select(item =>
        {
            Assert.That(item.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "username", "userGuid" }));
            return (item.GetProperty("username").GetString(), item.GetProperty("userGuid").GetString());
        }).ToArray();
        // EF does not ORDER BY here: membership is contractual; incidental SQL order is not.
        Assert.That(values, Is.EquivalentTo(expected.Select(u => ((string?)u.EmailHash, u.Guid.ToString()))));
    }

    [TestCase("empty")]
    [TestCase("both-linked")]
    [TestCase("mixed")]
    [TestCase("duplicates")]
    [TestCase("uppercase")]
    [TestCase("unknown")]
    [TestCase("primary-only")]
    [TestCase("null-element")]
    public async Task SyncAccountsMembership(string kind)
    {
        var f = SeedSync();
        var before = SyncSnapshot(f);
        string?[] guids = kind switch
        {
            "empty" => [], "both-linked" => [f.OtherLinked.Guid.ToString(), f.Linked.Guid.ToString()],
            "mixed" => [f.Linked.Guid.ToString(), f.PrimaryOnly.Guid.ToString(), Guid.NewGuid().ToString()],
            "duplicates" => [f.Linked.Guid.ToString(), f.Linked.Guid.ToString()],
            "uppercase" => [f.Linked.Guid.ToString().ToUpperInvariant()], "unknown" => [Guid.NewGuid().ToString(), "not-a-guid"],
            "primary-only" => [f.PrimaryOnly.Guid.ToString()], _ => [null, f.Linked.Guid.ToString()]
        };
        using var response = await SyncRequest(JsonSerializer.Serialize(new { deviceId = f.Device, guids }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        var expected = kind == "both-linked" ? new[] { f.Linked, f.OtherLinked }
            : kind is "mixed" or "duplicates" or "null-element" ? new[] { f.Linked } : [];
        AssertAccounts(text, expected);
        Assert.That(SyncSnapshot(f), Is.EqualTo(before));
    }

    [TestCase("missing-device")]
    [TestCase("null-device")]
    [TestCase("empty-device")]
    [TestCase("unknown-device")]
    public async Task SyncAccountsAbsentDeviceReturnsEmpty(string kind)
    {
        var f = SeedSync();
        var before = SyncSnapshot(f);
        var body = new Dictionary<string, object?> { ["guids"] = new[] { f.Linked.Guid.ToString() } };
        if (kind != "missing-device") body["deviceId"] = kind == "null-device" ? null : kind == "empty-device" ? "" : "unknown-device";
        using var response = await SyncRequest(JsonSerializer.Serialize(body));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertAccounts(await response.Content.ReadAsStringAsync(), []);
        Assert.That(SyncSnapshot(f), Is.EqualTo(before));
    }

    [TestCase("{}")]
    [TestCase("{\"deviceId\":\"unknown\"}")]
    [TestCase("{\"deviceId\":\"unknown\",\"guids\":null}")]
    public async Task SyncAccountsNullGuidsReturnEmpty(string input)
    {
        var fixture = SeedSync();
        var before = SyncSnapshot(fixture);
        input = input.Replace("unknown", fixture.Device);
        using var response = await SyncRequest(input);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        AssertAccounts(text, []);
        Assert.That(SyncSnapshot(fixture), Is.EqualTo(before));
    }

    [TestCase("no-body", null, "application/json", 415)]
    [TestCase("empty-json", "", "application/json", 400)]
    [TestCase("null-json", "null", "application/json", 400)]
    [TestCase("malformed", "{", "application/json", 400)]
    [TestCase("string-guids", "{\"guids\":\"not-array\"}", "application/json", 400)]
    [TestCase("number-guid", "{\"guids\":[42]}", "application/json", 400)]
    [TestCase("number-device", "{\"guids\":[],\"deviceId\":42}", "application/json", 400)]
    [TestCase("array-root", "[]", "application/json", 400)]
    [TestCase("plain", "{}", "text/plain", 415)]
    [TestCase("xml", "<sync/>", "application/xml", 415)]
    public async Task SyncAccountsBodyValidation(string name, string? input, string media, int status)
    {
        using var response = await SyncRequest(input, media);
        var text = await response.Content.ReadAsStringAsync();
        TestContext.Out.WriteLine("OBS " + name + " " + (int)response.StatusCode + " " + response.Content.Headers.ContentType + " " + text);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var errorKey = name switch
        {
            "empty-json" or "null-json" => "", "string-guids" => "$.guids", "number-guid" => "$.guids[0]",
            "number-device" => "$.deviceId", _ => "$"
        };
        AssertSyncProblem(text, status, errorKey);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    [TestCase("OPTIONS")]
    public async Task SyncAccountsOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Auth/SyncAccounts", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("DeviceId", "Guids")]
    [TestCase("DEVICEID", "GUIDS")]
    public async Task SyncAccountsJsonPropertyNamesAreCaseInsensitive(string deviceKey, string guidsKey)
    {
        var f = SeedSync();
        using var response = await SyncRequest(JsonSerializer.Serialize(new Dictionary<string, object>
            { [deviceKey] = f.Device, [guidsKey] = new[] { f.Linked.Guid.ToString() } }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertAccounts(await response.Content.ReadAsStringAsync(), [f.Linked]);
    }

    [TestCase("text/json", null, "text/json")]
    [TestCase("application/xml", null, "application/json")]
    [TestCase("application/json;q=0", null, "application/json")]
    [TestCase("application/json", "utf-16", "application/json")]
    public async Task SyncAccountsResponseNegotiation(string accept, string? charset, string contentType)
    {
        var f = SeedSync();
        using var response = await SyncRequest(JsonSerializer.Serialize(new { deviceId = f.Device, guids = new[] { f.Linked.Guid.ToString() } }), accept: accept, charset: charset);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(contentType + "; charset=" + (charset ?? "utf-8")));
        AssertAccounts(text, [f.Linked]);
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset ?? "utf-8");
    }

    [TestCase("text/json", "utf-8", 200)]
    [TestCase("application/vendor+json", "utf-8", 200)]
    [TestCase("application/json", "utf-16", 200)]
    [TestCase("application/json", "unicode", 200)]
    [TestCase("application/json", "utf-16le", 200)]
    [TestCase("application/json", "unsupported", 415)]
    public async Task SyncAccountsInputMediaAndEncoding(string media, string charset, int status)
    {
        var f = SeedSync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/SyncAccounts");
        var json = JsonSerializer.Serialize(new { deviceId = f.Device, guids = new[] { f.Linked.Guid.ToString() } });
        request.Content = new StringContent(json, charset is "utf-16" or "unicode" or "utf-16le" ? Encoding.Unicode : Encoding.UTF8, media);
        request.Content.Headers.ContentType!.CharSet = charset;
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        TestContext.Out.WriteLine("OBS input-" + media + "-" + charset + " " + (int)response.StatusCode + " " + response.Content.Headers.ContentType + " " + text);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        if (status == 200) AssertAccounts(text, [f.Linked]);
        else
        {
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            AssertSyncProblem(text, 415);
        }
    }

    [Test]
    public async Task SyncAccountsDuplicateCasePropertiesUseLastOccurrence()
    {
        var f = SeedSync();
        var json = "{\"deviceId\":" + JsonSerializer.Serialize(f.Device) + ",\"guids\":[\"" + f.Linked.Guid
            + "\"],\"Guids\":[\"" + f.OtherLinked.Guid + "\"],\"guids\":[\"" + f.PrimaryOnly.Guid + "\"]}";
        using var response = await SyncRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertAccounts(await response.Content.ReadAsStringAsync(), []);
    }

    [TestCase(31, 200)]
    [TestCase(32, 400)]
    public async Task SyncAccountsUnknownPropertyHonorsJsonDepthLimit(int arrayDepth, int status)
    {
        var nested = new string('[', arrayDepth) + "0" + new string(']', arrayDepth);
        using var response = await SyncRequest("{\"guids\":[],\"unknown\":" + nested + "}");
        var text = await response.Content.ReadAsStringAsync();
        TestContext.Out.WriteLine("OBS depth" + arrayDepth + " " + text);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        if (status == 200) AssertAccounts(text, []);
        else AssertSyncProblem(text, 400, "$.unknown");
    }

    [Test]
    public async Task SyncAccountsIgnoredBracketStringDoesNotCountAsJsonDepth()
    {
        // Brackets, escaped quotes and backslashes belong to one ignored string token.
        var literal = new string('[', 80) + "\"\\" + new string(']', 80);
        using var response = await SyncRequest("{\"guids\":[],\"unknown\":" + JsonSerializer.Serialize(literal) + "}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertAccounts(await response.Content.ReadAsStringAsync(), []);
    }

    [Test]
    public async Task SyncAccountsInvalidEarlierDuplicateStillFailsBinding()
    {
        using var response = await SyncRequest("{\"guids\":42,\"Guids\":[]}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(text, 400, "$.guids");
    }

    [Test]
    public async Task SyncAccountsJsonDeviceWhitespaceIsPreserved()
    {
        var f = SeedSync();
        var before = SyncSnapshot(f);
        using var response = await SyncRequest(JsonSerializer.Serialize(new
            { deviceId = " " + f.Device + " ", guids = new[] { f.Linked.Guid.ToString() } }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertAccounts(await response.Content.ReadAsStringAsync(), []);
        Assert.That(SyncSnapshot(f), Is.EqualTo(before));
    }

    private static void AssertSyncProblem(string text, int status, string? errorKey = null)
    {
        using var body = JsonDocument.Parse(text);
        var root = body.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(status == 400
            ? new[] { "type", "title", "status", "errors", "traceId" } : new[] { "type", "title", "status", "traceId" }));
        Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(status));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5." + (status == 400 ? "1" : "16")));
        Assert.That(root.GetProperty("title").GetString(), Is.EqualTo(status == 400 ? "One or more validation errors occurred." : "Unsupported Media Type"));
        Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        if (status != 400) return;
        var errors = root.GetProperty("errors");
        Assert.That(errors.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { errorKey }));
        var messages = errors.GetProperty(errorKey!);
        Assert.That(messages.GetArrayLength(), Is.EqualTo(1));
        if (errorKey == "") Assert.That(messages[0].GetString(), Is.EqualTo("A non-empty request body is required."));
        // Parser diagnostic prose identifies implementation CLR types/positions. Its
        // nonempty message is normalized; status, error path, count and envelope are exact.
        else Assert.That(messages[0].GetString(), Is.Not.Null.And.Not.Empty);
    }
}
