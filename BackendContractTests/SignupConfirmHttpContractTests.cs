using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private sealed record ConfirmFixture(UserInvitationDb Invitation, string Public, string Thumbprint, string Device);

    private ConfirmFixture SeedConfirm(string variant = "normal")
    {
        using var db = Database();
        var unique = Guid.NewGuid().ToString("N");
        var email = run + ":confirm:" + unique + (variant == "non-email" ? "" : "@contract.example");
        var user = new UserDb { Guid = variant.StartsWith("empty-guid") ? Guid.Empty : Guid.NewGuid(), EmailHash = email };
        var invitation = new UserInvitationDb { User = user, Code = "Code-a42", TryCount = variant == "exhausted" ? 10 : variant == "null-tries" ? null : variant == "negative" ? -1 : variant == "minimum" ? int.MinValue : variant == "maximum" ? int.MaxValue : 0, IsConfirmed = variant == "confirmed", Delete = variant == "deletion" };
        db.Invitations.Add(invitation);
        db.SaveChanges();
        db.Entry(user).Reload();
        db.Entry(invitation).Reload();
        var name = variant == "wrong-name" ? "unrelated" : email.Replace("@", "");
        using var rsa = RSA.Create(2048);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = variant == "ec" ? new CertificateRequest("CN=" + name, ec, HashAlgorithmName.SHA256) : new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(variant == "future" ? 2 : -2), DateTimeOffset.UtcNow.AddDays(variant == "expired" ? -1 : 2));
        return new(invitation, Convert.ToBase64String(certificate.RawData), certificate.Thumbprint, run + ":confirm-device:" + unique);
    }

    private static string ConfirmBody(ConfirmFixture f, string? guid = null, string? email = null, string? code = null, string? publicCert = null, string? device = null) => JsonSerializer.Serialize(new
    {
        email = email ?? f.Invitation.User.EmailHash, code = code ?? f.Invitation.Code,
        publicCert = publicCert ?? f.Public, guid = guid ?? Guid.NewGuid().ToString(), deviceId = device ?? f.Device
    });

    private async Task<HttpResponseMessage> ConfirmRequest(string body, string media = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/SignUp/confirm");
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "signup-confirm-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "signup-confirm-contract");
        return response;
    }

    private string ConfirmSnapshot(ConfirmFixture f)
    {
        using var db = Database();
        return JsonSerializer.Serialize(new {
            Account = SignupCheckSnapshot(f.Invitation.UserId),
            Certificates = db.Certificates.AsNoTracking().Where(c => c.UserId == f.Invitation.UserId || c.Thumbprint == f.Thumbprint).OrderBy(c => c.Thumbprint).Select(c => new { c.Thumbprint, c.UserId, c.PublicCert, c.PrivateCert, c.ParentCertId, c.ParentCertSignature, c.CreationTime, c.ModifiedTime, c.ModifiedById }).ToArray(),
            Devices = db.Devices.AsNoTracking().Where(d => d.DeviceId == f.Device).OrderBy(d => d.Id).Select(d => new { d.Id, d.DeviceId, d.Platform, d.NotificationToken, d.CreationTime, d.ModifiedTime, d.ModifiedById }).ToArray(),
            Links = db.UserDevices.AsNoTracking().Where(l => l.UserId == f.Invitation.UserId).OrderBy(l => l.Id).Select(l => new { l.Id, l.DeviceId, l.UserId, l.CreationTime, l.ModifiedTime, l.ModifiedById }).ToArray()
        });
    }

    private static async Task AssertConfirmError(HttpResponseMessage response, int status, string? error)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That((int)response.StatusCode, Is.EqualTo(status), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(root.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(root.GetProperty("Succeeded").GetBoolean(), Is.False);
        if (error == null) Assert.That(root.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
        else Assert.That(root.GetProperty("errors").GetString(), Is.EqualTo(error));
    }

    private async Task AssertConfirmed(HttpResponseMessage response, ConfirmFixture f, Guid expectedGuid, string contentType = "application/json; charset=utf-8")
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(contentType));
        using var json = JsonDocument.Parse(text);
        Assert.That(json.RootElement.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "accountGuid" }));
        Assert.That(json.RootElement.GetProperty("accountGuid").GetString(), Is.EqualTo(expectedGuid.ToString()));
        using var db = Database();
        var user = db.Users.AsNoTracking().Single(u => u.Id == f.Invitation.UserId);
        var device = db.Devices.AsNoTracking().Single(d => d.DeviceId == f.Device);
        var cert = db.Certificates.AsNoTracking().Single(c => c.Thumbprint == f.Thumbprint);
        var link = db.UserDevices.AsNoTracking().Single(l => l.UserId == user.Id && l.DeviceId == device.Id);
        Assert.That(user.Guid, Is.EqualTo(expectedGuid));
        Assert.That(user.DeviceId, Is.EqualTo(device.Id));
        Assert.That(user.EmailHash, Is.EqualTo(f.Invitation.User.EmailHash));
        Assert.That(cert.UserId, Is.EqualTo(user.Id));
        Assert.That(cert.PublicCert, Is.EqualTo(f.Public));
        Assert.That(cert.PrivateCert, Is.Null);
        Assert.That(cert.ParentCertId, Is.Null);
        Assert.That(cert.ParentCertSignature, Is.Null);
        Assert.That(cert.ModifiedById, Is.Null);
        Assert.That(link.ModifiedById, Is.Null);
        Assert.That(user.CreationTime, Is.EqualTo(f.Invitation.User.CreationTime));
        Assert.That(user.ModifiedTime, Is.GreaterThanOrEqualTo(user.CreationTime));
        Assert.That(user.ModifiedById, Is.Null);
        Assert.That(cert.ModifiedTime, Is.Not.Null);
        Assert.That(link.ModifiedTime, Is.Not.Null);
        var invitation = db.Invitations.AsNoTracking().Single(i => i.Id == f.Invitation.Id);
        Assert.That(invitation.IsConfirmed, Is.True);
        Assert.That(invitation.TryCount, Is.EqualTo(f.Invitation.TryCount));
        Assert.That(invitation.Code, Is.EqualTo(f.Invitation.Code));
        Assert.That(invitation.CreationTime, Is.EqualTo(f.Invitation.CreationTime));
    }

    [TestCase("normal")]
    [TestCase("ec")]
    [TestCase("negative")]
    [TestCase("deletion")]
    [TestCase("malformed-client-guid")]
    [TestCase("trim-email")]
    [TestCase("minimum")]
    [TestCase("non-email")]
    [TestCase("base64-whitespace")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmCreatesCertificateDeviceAndLink(string variant)
    {
        var f = SeedConfirm(variant);
        if (variant == "base64-whitespace") f = f with { Public = " \t" + f.Public[..20] + "\r\n" + f.Public[20..] + " " };
        using var response = await ConfirmRequest(ConfirmBody(f, guid: variant == "malformed-client-guid" ? "not-a-guid" : null, email: variant == "trim-email" ? " \t" + f.Invitation.User.EmailHash + "\r\n" : null));
        await AssertConfirmed(response, f, f.Invitation.User.Guid);
        using var db = Database();
        var device = db.Devices.Single(d => d.DeviceId == f.Device);
        Assert.That(device.Platform, Is.Null);
        Assert.That(device.NotificationToken, Is.Null);
    }

    [TestCase("D")]
    [TestCase("N")]
    [TestCase("B")]
    [TestCase("P")]
    [TestCase("X")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmEmptyCanonicalGuidAcceptsGuidParseFormats(string format)
    {
        var f = SeedConfirm("empty-guid");
        var chosen = Guid.NewGuid();
        using var response = await ConfirmRequest(ConfirmBody(f, guid: " " + chosen.ToString(format).ToUpperInvariant() + " "));
        await AssertConfirmed(response, f, chosen);
    }

    [TestCase("wrong-code", 400, "Code not found")]
    [TestCase("confirmed", 400, "Code not found")]
    [TestCase("exhausted", 400, "Code not found")]
    [TestCase("null-tries", 400, "Code not found")]
    [TestCase("wrong-name", 400, "Certificate Email do not match")]
    [TestCase("expired", 400, "Certificate is expired")]
    [TestCase("future", 400, "Certificate is expired")]
    [TestCase("malformed-cert", 500, null)]
    [TestCase("empty-guid-invalid", 500, null)]
    [TestCase("maximum", 400, "Code not found")]
    [TestCase("unknown-email", 400, "Code not found")]
    [TestCase("case-email", 400, "Code not found")]
    [TestCase("invalid-der", 500, null)]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmFailuresRollBackAllChanges(string variant, int status, string? message)
    {
        var f = SeedConfirm(variant);
        var before = ConfirmSnapshot(f);
        try
        {
            using var response = await ConfirmRequest(ConfirmBody(f, guid: variant == "empty-guid-invalid" ? "bad-guid" : null, code: variant == "wrong-code" ? "wrong" : null, publicCert: variant == "malformed-cert" ? "!" : variant == "invalid-der" ? "AQID" : null, email: variant == "unknown-email" ? "unknown@contract.example" : variant == "case-email" ? f.Invitation.User.EmailHash.ToUpperInvariant() : null));
            await AssertConfirmError(response, status, message);
            Assert.That(ConfirmSnapshot(f), Is.EqualTo(before));
        }
        finally
        {
            if (variant == "empty-guid-invalid")
            {
                // Both targets reuse the preserved database. Release the unique empty-GUID
                // fixture value only after rollback assertions; retain this user's entire row.
                using var db = Database();
                var user = db.Users.Single(u => u.Id == f.Invitation.UserId);
                if (user.Guid == Guid.Empty)
                {
                    user.Guid = Guid.NewGuid();
                    db.SaveChanges();
                }
            }
        }
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmReusesDeviceWithoutChangingItsAuditOrToken()
    {
        var f = SeedConfirm();
        string before;
        using (var db = Database())
        {
            db.Devices.Add(new DeviceDb { DeviceId = f.Device, Platform = "contract", NotificationToken = "synthetic-token-" + Guid.NewGuid().ToString("N") });
            db.SaveChanges();
            before = JsonSerializer.Serialize(db.Devices.AsNoTracking().Single(d => d.DeviceId == f.Device));
        }
        using var response = await ConfirmRequest(ConfirmBody(f));
        await AssertConfirmed(response, f, f.Invitation.User.Guid);
        using var after = Database();
        Assert.That(JsonSerializer.Serialize(after.Devices.AsNoTracking().Single(d => d.DeviceId == f.Device)), Is.EqualTo(before));
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmReplayFailsWithoutChangingConfirmedState()
    {
        var f = SeedConfirm();
        var body = ConfirmBody(f);
        using (var first = await ConfirmRequest(body)) await AssertConfirmed(first, f, f.Invitation.User.Guid);
        var before = ConfirmSnapshot(f);
        using var response = await ConfirmRequest(body);
        await AssertConfirmError(response, 400, "Code not found");
        Assert.That(ConfirmSnapshot(f), Is.EqualTo(before));
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmDuplicateCertificateRollsBackNewDeviceAndInvitation()
    {
        var f = SeedConfirm();
        using (var db = Database())
        {
            db.Certificates.Add(new CertificateDb { UserId = f.Invitation.UserId, Thumbprint = f.Thumbprint, PublicCert = f.Public });
            db.SaveChanges();
        }
        var before = ConfirmSnapshot(f);
        using var response = await ConfirmRequest(ConfirmBody(f));
        await AssertConfirmError(response, 500, null);
        Assert.That(ConfirmSnapshot(f), Is.EqualTo(before));
    }

    [TestCase("missing")]
    [TestCase("null")]
    [TestCase("empty")]
    [TestCase("space")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmRequiredFields(string variant)
    {
        var fields = new[] { "Email", "Code", "PublicCert", "Guid", "DeviceId" };
        var body = variant == "missing" ? "{}" : JsonSerializer.Serialize(fields.ToDictionary(f => f, _ => variant == "null" ? null : variant == "empty" ? "" : " \t"));
        using var response = await ConfirmRequest(body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(json.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name), Is.EquivalentTo(fields));
        foreach (var name in fields) Assert.That(json.RootElement.GetProperty("errors").GetProperty(name)[0].GetString(), Is.EqualTo($"The {name} field is required."));
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("[]", "$")]
    [TestCase("{\"email\":123}", "$.email")]
    [TestCase("{\"code\":[]}", "$.code")]
    [TestCase("{\"publicCert\":false}", "$.publicCert")]
    [TestCase("{\"guid\":42}", "$.guid")]
    [TestCase("{\"deviceId\":false,\"DeviceId\":\"valid\"}", "$.deviceId")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmBindingErrors(string body, string path)
    {
        using var response = await ConfirmRequest(body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, path);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmOnlyPost(string method)
    {
        using var response = await Request("/passiapi/api/SignUp/confirm", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmUnsupportedMedia(string media)
    {
        using var response = await ConfirmRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("text/json", "text/json; charset=utf-8")]
    [TestCase("application/xml", "application/json; charset=utf-8")]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmNegotiation(string accept, string expected)
    {
        var f = SeedConfirm();
        using var response = await ConfirmRequest(ConfirmBody(f), "application/vendor+json", accept);
        await AssertConfirmed(response, f, f.Invitation.User.Guid, expected);
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmConcurrentOwnersShareOneDevice()
    {
        var fixtures = Enumerable.Range(0, 3).Select(_ => SeedConfirm()).ToArray();
        var shared = fixtures[0].Device;
        fixtures = fixtures.Select(f => f with { Device = shared }).ToArray();
        var responses = await Task.WhenAll(fixtures.Select(f => ConfirmRequest(ConfirmBody(f))));
        for (var i = 0; i < fixtures.Length; i++)
            using (responses[i]) await AssertConfirmed(responses[i], fixtures[i], fixtures[i].Invitation.User.Guid);
        using var db = Database();
        var id = db.Devices.Single(d => d.DeviceId == shared).Id;
        var owners = fixtures.Select(f => f.Invitation.UserId).ToArray();
        Assert.That(db.UserDevices.Count(l => l.DeviceId == id && owners.Contains(l.UserId)), Is.EqualTo(3));
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmInvalidCodeRollsBackAllInvitationAttempts()
    {
        var f = SeedConfirm();
        using (var db = Database())
        {
            db.Invitations.Add(new UserInvitationDb { UserId = f.Invitation.UserId, Code = "different", TryCount = null, IsConfirmed = true });
            db.Invitations.Add(new UserInvitationDb { UserId = f.Invitation.UserId, Code = "other", TryCount = 8 });
            db.SaveChanges();
        }
        var before = ConfirmSnapshot(f);
        using var response = await ConfirmRequest(ConfirmBody(f, code: "unknown"));
        await AssertConfirmError(response, 400, "Code not found");
        Assert.That(ConfirmSnapshot(f), Is.EqualTo(before));
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmConfirmedDuplicateIsSelectedAfterUnconfirmedEligibility()
    {
        var f = SeedConfirm("confirmed");
        long laterId;
        using (var db = Database())
        {
            var later = new UserInvitationDb { UserId = f.Invitation.UserId, Code = f.Invitation.Code, TryCount = 0 };
            db.Invitations.Add(later);
            db.SaveChanges();
            laterId = later.Id;
        }
        using var response = await ConfirmRequest(ConfirmBody(f));
        await AssertConfirmed(response, f, f.Invitation.User.Guid);
        using var after = Database();
        Assert.That(after.Invitations.Single(i => i.Id == laterId).IsConfirmed, Is.False);
    }

    [Test, Category("SignupConfirmHttp")]
    public async Task SignupConfirmExistingPrimaryAndLinkPreserveAudit()
    {
        var f = SeedConfirm();
        string beforeUser, beforeLink, beforeDevice;
        using (var db = Database())
        {
            var user = db.Users.Single(u => u.Id == f.Invitation.UserId);
            var device = new DeviceDb { DeviceId = f.Device, Platform = "contract", NotificationToken = "synthetic-existing-" + Guid.NewGuid().ToString("N") };
            user.Device = device;
            db.UserDevices.Add(new UserDeviceDb { User = user, Device = device });
            db.SaveChanges();
            beforeUser = JsonSerializer.Serialize(db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => new { u.Id, u.Guid, u.DeviceId, u.CreationTime, u.ModifiedTime, u.ModifiedById }).Single());
            beforeLink = JsonSerializer.Serialize(db.UserDevices.AsNoTracking().Where(l => l.UserId == user.Id).Select(l => new { l.Id, l.DeviceId, l.CreationTime, l.ModifiedTime, l.ModifiedById }).Single());
            beforeDevice = JsonSerializer.Serialize(db.Devices.AsNoTracking().Single(d => d.Id == device.Id));
        }
        using var response = await ConfirmRequest(ConfirmBody(f));
        await AssertConfirmed(response, f, f.Invitation.User.Guid);
        using var after = Database();
        Assert.That(JsonSerializer.Serialize(after.Users.AsNoTracking().Where(u => u.Id == f.Invitation.UserId).Select(u => new { u.Id, u.Guid, u.DeviceId, u.CreationTime, u.ModifiedTime, u.ModifiedById }).Single()), Is.EqualTo(beforeUser));
        Assert.That(JsonSerializer.Serialize(after.UserDevices.AsNoTracking().Where(l => l.UserId == f.Invitation.UserId).Select(l => new { l.Id, l.DeviceId, l.CreationTime, l.ModifiedTime, l.ModifiedById }).Single()), Is.EqualTo(beforeLink));
        Assert.That(JsonSerializer.Serialize(after.Devices.AsNoTracking().Single(d => d.DeviceId == f.Device)), Is.EqualTo(beforeDevice));
    }

    [TestCase(-30, 1440)]
    [TestCase(30, 1440)]
    [TestCase(-180, 1440)]
    [TestCase(-1440, -30)]
    [TestCase(-1440, -180)]
    [Category("SignupConfirmHttp")]
    public async Task SignupConfirmLocalDateBoundaries(double starts, double ends)
    {
        var f = SeedConfirm();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + f.Invitation.User.EmailHash.Replace("@", ""), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(starts), DateTimeOffset.UtcNow.AddMinutes(ends));
        f = f with { Public = Convert.ToBase64String(cert.RawData), Thumbprint = cert.Thumbprint };
        var before = ConfirmSnapshot(f);
        var now = DateTime.UtcNow;
        var expired = cert.NotAfter < now || cert.NotBefore >= now;
        using var response = await ConfirmRequest(ConfirmBody(f));
        if (expired)
        {
            await AssertConfirmError(response, 400, "Certificate is expired");
            Assert.That(ConfirmSnapshot(f), Is.EqualTo(before));
        }
        else await AssertConfirmed(response, f, f.Invitation.User.Guid);
    }
}
