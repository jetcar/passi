using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NodaTime;
using NUnit.Framework;
using Services;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    // Transport only. Real signup code generation, transactions and repositories remain active.
    private sealed class ContractEmailRecorder : IEmailSender
    {
        public Task<string> SendInvitationEmailAsync(string email, string code)
        {
            if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE") != "AuthSessionHttp")
                throw new InvalidOperationException("Contract email recorder requires the isolated HTTP phase.");
            var directory = EmailDirectory();
            var failed = email.StartsWith("contract-fail-", StringComparison.Ordinal);
            var name = Path.Combine(directory, Guid.NewGuid().ToString("N"));
            File.WriteAllText(name + ".tmp", JsonSerializer.Serialize(new { method = "invitation", email, code, failed }));
            File.Move(name + ".tmp", name + ".json");
            if (failed) throw new InvalidOperationException("Synthetic email failure");
            return Task.FromResult("");
        }

        public Task<string> SendDeletingEmailAsync(string email, string code) => throw new InvalidOperationException("Deletion mail is outside this contract.");
    }

    private static string EmailDirectory()
    {
        var directory = Path.Combine(NotificationDirectory(), "emails");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private string FreshSignupEmail() => run + ".signup." + Guid.NewGuid().ToString("N") + "@contract.example";
    private static string SignupBody(string? email, string device, Guid guid) => JsonSerializer.Serialize(new { email, deviceId = device, userGuid = guid });
    private async Task<HttpResponseMessage> SignupRequest(string body, string? media = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/SignUp/signup");
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = media == null ? null : System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "signup-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "signup-contract");
        return response;
    }

    private static JsonElement[] EmailEvents(string email) => Directory.GetFiles(EmailDirectory(), "*.json")
        .Select(path => { using var doc = JsonDocument.Parse(File.ReadAllText(path)); return doc.RootElement.Clone(); })
        .Where(value => value.GetProperty("email").GetString() == email).ToArray();

    private async Task AssertSignupCommitted(HttpResponseMessage response, string email, Guid guid, string? device, Instant before, bool failed = false)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        using var db = Database();
        var user = db.Users.AsNoTracking().Single(u => u.EmailHash == email);
        Assert.That(user.Guid, Is.EqualTo(guid));
        var invitation = db.Invitations.AsNoTracking().Single(i => i.UserId == user.Id);
        Assert.That(invitation.Code, Does.Match("^[1-9][0-9]{5}$"));
        Assert.That(invitation.TryCount, Is.Zero);
        Assert.That(invitation.IsConfirmed, Is.False);
        Assert.That(invitation.Delete, Is.Null);
        Assert.That(invitation.CreationTime, Is.GreaterThanOrEqualTo(before));
        Assert.That(invitation.ModifiedTime, Is.Not.Null);
        Assert.That(invitation.ModifiedById, Is.Null);
        Assert.That(db.Certificates.Count(c => c.UserId == user.Id), Is.Zero);
        if (device != null)
        {
            var linked = db.UserDevices.AsNoTracking().Single(l => l.UserId == user.Id);
            Assert.That(linked.DeviceId, Is.EqualTo(user.DeviceId));
            Assert.That(db.Devices.Single(d => d.Id == linked.DeviceId).DeviceId, Is.EqualTo(device));
            Assert.That(linked.CreationTime, Is.GreaterThanOrEqualTo(before));
            Assert.That(linked.ModifiedById, Is.Null);
            Assert.That(linked.ModifiedTime, Is.GreaterThanOrEqualTo(before));
            Assert.That(user.CreationTime, Is.GreaterThanOrEqualTo(before));
            Assert.That(user.ModifiedTime, Is.GreaterThanOrEqualTo(before));
            Assert.That(user.ModifiedById, Is.Null);
        }
        // Delivery runs after commit on Task.Run; never assume it completed before the response.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (EmailEvents(email).Length == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        var events = EmailEvents(email);
        Assert.That(events, Has.Length.EqualTo(1));
        Assert.That(events[0].EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "method", "email", "code", "failed" }));
        Assert.That(events[0].GetProperty("method").GetString(), Is.EqualTo("invitation"));
        Assert.That(events[0].GetProperty("code").GetString(), Is.EqualTo(invitation.Code));
        Assert.That(events[0].GetProperty("failed").GetBoolean(), Is.EqualTo(failed));
    }

    [TestCase("normal")]
    [TestCase("trim")]
    [TestCase("unicode")]
    [TestCase("failure")]
    [TestCase("device-spaces")]
    [TestCase("reuse")]
    [Category("SignupHttp")]
    public async Task SignupFreshOwnerPersistsAndRecords(string variant)
    {
        var email = FreshSignupEmail();
        if (variant == "unicode") email = "É😀." + email;
        if (variant == "failure") email = "contract-fail-" + email;
        var guid = Guid.NewGuid();
        var device = run + ":signup-device:" + Guid.NewGuid().ToString("N");
        if (variant == "device-spaces") device = " " + device + " ";
        string? existing = null;
        if (variant == "reuse")
        {
            using var seed = Database();
            seed.Devices.Add(new DeviceDb { DeviceId = device, Platform = "contract", NotificationToken = device + ":token" });
            seed.SaveChanges();
            existing = JsonSerializer.Serialize(seed.Devices.AsNoTracking().Single(d => d.DeviceId == device));
        }
        var before = SystemClock.Instance.GetCurrentInstant();
        using var response = await SignupRequest(SignupBody(variant == "trim" ? " \t" + email + "\t " : email, device, guid));
        await AssertSignupCommitted(response, email, guid, device, before, variant == "failure");
        using var after = Database();
        var row = after.Devices.AsNoTracking().Single(d => d.DeviceId == device);
        if (existing != null) Assert.That(JsonSerializer.Serialize(row), Is.EqualTo(existing));
        else { Assert.That(row.Platform, Is.Null); Assert.That(row.NotificationToken, Is.Null); }
    }

    [TestCase(false)]
    [TestCase(true)]
    [TestCase(true, true)]
    [Category("SignupHttp")]
    public async Task SignupExistingOwnerWithZeroInvitationsPreservesOwner(bool linked, bool oversized = false)
    {
        var email = FreshSignupEmail();
        long id;
        using (var seed = Database())
        {
            var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = email };
            seed.Users.Add(user);
            if (linked)
            {
                user.Device = new DeviceDb { DeviceId = email + ":old-device", Platform = "contract", NotificationToken = email + ":token" };
                seed.UserDevices.Add(new UserDeviceDb { User = user, Device = user.Device });
            }
            seed.SaveChanges(); id = user.Id;
        }
        using var db = Database();
        Assert.That(db.Invitations.Any(i => i.UserId == id), Is.False, "Safety precondition: never execute invitation replacement/deletion.");
        var original = db.Users.AsNoTracking().Single(u => u.Id == id);
        var beforeUser = JsonSerializer.Serialize(original);
        var beforeLinks = JsonSerializer.Serialize(db.UserDevices.AsNoTracking().Where(l => l.UserId == id).ToArray());
        var beforeDevice = JsonSerializer.Serialize(db.Devices.AsNoTracking().Where(d => d.Id == original.DeviceId).ToArray());
        var before = SystemClock.Instance.GetCurrentInstant();
        var unusedDevice = oversized ? new string('d', 257) : email + ":ignored-device";
        using var response = await SignupRequest(SignupBody(email, unusedDevice, Guid.NewGuid()));
        await AssertSignupCommitted(response, email, original.Guid, null, before);
        using var after = Database();
        Assert.That(JsonSerializer.Serialize(after.Users.AsNoTracking().Single(u => u.Id == id)), Is.EqualTo(beforeUser));
        Assert.That(JsonSerializer.Serialize(after.UserDevices.AsNoTracking().Where(l => l.UserId == id).ToArray()), Is.EqualTo(beforeLinks));
        Assert.That(JsonSerializer.Serialize(after.Devices.AsNoTracking().Where(d => d.Id == original.DeviceId).ToArray()), Is.EqualTo(beforeDevice));
        Assert.That(after.Devices.Any(d => d.DeviceId == unusedDevice), Is.False);
    }

    [Test, Category("SignupHttp")]
    public async Task SignupDuplicateGuidRollsBackWithoutMail()
    {
        var email = FreshSignupEmail(); var guid = Guid.NewGuid(); var device = email + ":device";
        using (var seed = Database()) { seed.Users.Add(new UserDb { Guid = guid, EmailHash = FreshSignupEmail() }); seed.SaveChanges(); }
        using var baseline = Database();
        var owner = baseline.Users.Single(u => u.Guid == guid);
        var original = SignupCheckSnapshot(owner.Id);
        using var response = await SignupRequest(SignupBody(email, device, guid));
        await AssertConfirmError(response, 500, null);
        using var db = Database();
        Assert.That(db.Users.Any(u => u.EmailHash == email), Is.False);
        Assert.That(db.Devices.Any(d => d.DeviceId == device), Is.False);
        Assert.That(SignupCheckSnapshot(owner.Id), Is.EqualTo(original));
        await Task.Delay(100);
        Assert.That(EmailEvents(email), Is.Empty);
    }

    [Test, Category("SignupHttp")]
    public async Task SignupDistinctOwnersShareOneDeviceConcurrently()
    {
        var device = run + ":signup-shared:" + Guid.NewGuid().ToString("N");
        var owners = Enumerable.Range(0, 3).Select(_ => new { email = FreshSignupEmail(), guid = Guid.NewGuid() }).ToArray();
        var before = SystemClock.Instance.GetCurrentInstant();
        await Task.WhenAll(owners.Select(async owner => { using var response = await SignupRequest(SignupBody(owner.email, device, owner.guid)); await AssertSignupCommitted(response, owner.email, owner.guid, device, before); }));
        using var db = Database();
        var row = db.Devices.Single(d => d.DeviceId == device);
        Assert.That(db.UserDevices.Count(l => l.DeviceId == row.Id), Is.EqualTo(3));
    }

    [TestCase("{}", "DeviceId")]
    [TestCase("{\"deviceId\":\"x\"}", "UserGuid")]
    [TestCase("{\"deviceId\":null,\"userGuid\":null}", "DeviceId")]
    [TestCase("{\"deviceId\":\" \",\"userGuid\":\"00000000-0000-0000-0000-000000000000\"}", "DeviceId")]
    [TestCase("{\"email\":\"invalid\",\"deviceId\":\"x\",\"userGuid\":\"00000000-0000-0000-0000-000000000000\"}", "Email")]
    [TestCase("{\"email\":\"a@@b\",\"deviceId\":\"x\",\"userGuid\":\"00000000-0000-0000-0000-000000000000\"}", "Email")]
    [TestCase("{\"deviceId\":5}", "$.deviceId")]
    [TestCase("{\"userGuid\":\"invalid\"}", "$.userGuid")]
    [TestCase("{\"userGuid\":5}", "$.userGuid")]
    [TestCase("{\"email\":[]}", "$.email")]
    [TestCase("[]", "$")]
    [TestCase("null", "")]
    [TestCase("", "")]
    [Category("SignupHttp")]
    public async Task SignupValidation(string body, string key)
    {
        using var response = await SignupRequest(body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (key.StartsWith('$') || key == "") AssertSyncProblem(doc.RootElement.GetRawText(), 400, key);
        else
        {
            var root = doc.RootElement;
            Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
            Assert.That(root.GetProperty("title").GetString(), Is.EqualTo("One or more validation errors occurred."));
            Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(400));
            Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
            var keys = body == "{}" || body.Contains("\"deviceId\":null") ? new[] { "DeviceId", "UserGuid" } : new[] { key };
            var errors = root.GetProperty("errors");
            Assert.That(errors.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(keys));
            foreach (var name in keys) Assert.That(errors.GetProperty(name).EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { name == "Email" ? "The Email field is not a valid e-mail address." : $"The {name} field is required." }));
        }
    }

    [TestCase("null-email")]
    [TestCase("long-email")]
    [TestCase("long-device")]
    [Category("SignupHttp")]
    public async Task SignupRuntimeFailuresPreserveRows(string variant)
    {
        var email = FreshSignupEmail();
        if (variant == "long-email") email = new string('a', 257 - email.Length) + email;
        var device = run + ":runtime:" + Guid.NewGuid().ToString("N");
        if (variant == "long-device") device = new string('d', 257 - device.Length) + device;
        var guid = Guid.NewGuid();
        using var response = await SignupRequest(SignupBody(variant == "null-email" ? null : email, device, guid));
        await AssertConfirmError(response, 500, null);
        using var db = Database();
        Assert.That(db.Users.Any(u => u.Guid == guid || u.EmailHash == email), Is.False);
        Assert.That(db.Devices.Any(d => d.DeviceId == device), Is.False);
        await Task.Delay(100);
        Assert.That(EmailEvents(email), Is.Empty);
    }

    [TestCase("email256")]
    [TestCase("device256")]
    [TestCase("empty-guid")]
    [TestCase("json-accept")]
    [TestCase("unsupported-accept")]
    [TestCase("vendor-json")]
    [Category("SignupHttp")]
    public async Task SignupAcceptedBoundaries(string variant)
    {
        var email = FreshSignupEmail(); var device = email + ":device";
        if (variant == "email256") email = new string('e', 256 - email.Length) + email;
        if (variant == "device256") device = new string('d', 256 - device.Length) + device;
        var guid = variant == "empty-guid" ? Guid.Empty : Guid.NewGuid();
        var before = SystemClock.Instance.GetCurrentInstant();
        try
        {
            using var response = await SignupRequest(SignupBody(email, device, guid), variant == "vendor-json" ? "application/vnd.contract+json" : "application/json", variant == "json-accept" ? "application/json" : variant == "unsupported-accept" ? "application/xml" : null);
            await AssertSignupCommitted(response, email, guid, device, before);
        }
        finally
        {
            // Release only this fixture's globally unique empty GUID for the second runtime;
            // preserve every row and perform endpoint assertions before fixture retirement.
            if (variant == "empty-guid") { using var db = Database(); var user = db.Users.SingleOrDefault(u => u.EmailHash == email); if (user?.Guid == Guid.Empty) { user.Guid = Guid.NewGuid(); db.SaveChanges(); } }
        }
    }

    [TestCase("text/plain")]
    [TestCase("application/xml")]
    [TestCase("application/json; charset=invalid")]
    [TestCase(null)]
    [Category("SignupHttp")]
    public async Task SignupUnsupportedMedia(string? media)
    {
        using var response = await SignupRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("GET")]
    [TestCase("PUT")]
    [TestCase("DELETE")]
    [TestCase("HEAD")]
    [Category("SignupHttp")]
    public async Task SignupUnsupportedMethods(string method)
    {
        using var response = await Request("/passiapi/api/SignUp/signup", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("last-valid")]
    [TestCase("last-null")]
    [TestCase("invalid-first")]
    [Category("SignupHttp")]
    public async Task SignupDuplicatePropertiesKeepWireOrder(string variant)
    {
        var email = FreshSignupEmail(); var guid = Guid.NewGuid(); var device = email + ":device";
        var prefix = variant == "invalid-first" ? "\"email\":1," : "\"email\":\"invalid\",";
        var body = "{" + prefix + "\"EMAIL\":" + (variant == "last-null" ? "null" : JsonSerializer.Serialize(email)) + ",\"deviceId\":" + JsonSerializer.Serialize(device) + ",\"userGuid\":\"" + guid + "\",\"unknown\":{\"nested\":[1,null]}}";
        var before = SystemClock.Instance.GetCurrentInstant();
        using var response = await SignupRequest(body);
        if (variant == "last-valid") await AssertSignupCommitted(response, email, guid, device, before);
        else
        {
            if (variant == "last-null") await AssertConfirmError(response, 500, null);
            else { Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest)); AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, "$.email"); }
            using var db = Database(); Assert.That(db.Users.Any(u => u.Guid == guid), Is.False); Assert.That(db.Devices.Any(d => d.DeviceId == device), Is.False); Assert.That(EmailEvents(email), Is.Empty);
        }
    }

    [TestCase("short")]
    [TestCase("domain-empty-after-trim")]
    [TestCase("unicode")]
    [Category("SignupHttp")]
    public async Task SignupPermissiveEmailRules(string variant)
    {
        var unique = run + Guid.NewGuid().ToString("N");
        var submitted = variant == "short" ? unique + "@b" : variant == "unicode" ? "é" + unique + "@例子" : " " + unique + "@ ";
        var guid = Guid.NewGuid(); var device = unique + ":device"; var before = SystemClock.Instance.GetCurrentInstant();
        using var response = await SignupRequest(SignupBody(submitted, device, guid));
        await AssertSignupCommitted(response, submitted.Trim(), guid, device, before);
    }
}
