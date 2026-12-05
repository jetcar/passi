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
    private sealed record UpdateCertificateFixture(UserDb User, CertificateDb Parent, X509Certificate2 ParentKey, X509Certificate2 Child, string Public, string Device) : IDisposable
    {
        public string Sign(string? data = null)
        {
            using var rsa = ParentKey.GetRSAPrivateKey()!;
            return Convert.ToBase64String(rsa.SignData(Encoding.ASCII.GetBytes(data ?? Public), HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1));
        }
        public void Dispose() { ParentKey.Dispose(); Child.Dispose(); }
    }

    private UpdateCertificateFixture SeedCertificateUpdate(string variant = "normal", double? startsMinutes = null, double? endsMinutes = null, string? parentDn = null, string? childDn = null)
    {
        var unique = Guid.NewGuid().ToString("N");
        var name = "contract-" + unique + (variant is "at-strip" or "at-retained" ? "@local" : "");
        using var parentRsa = RSA.Create(2048);
        var parent = new CertificateRequest(parentDn ?? "CN=" + name, parentRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(variant == "expired-parent" ? -1 : 2));
        var childName = variant == "name-mismatch" ? "other" : variant == "at-strip" ? name.Replace("@", "") : name;
        var from = startsMinutes.HasValue ? DateTimeOffset.UtcNow.AddMinutes(startsMinutes.Value) : DateTimeOffset.UtcNow.AddDays(variant == "future" ? 1 : -2);
        var until = endsMinutes.HasValue ? DateTimeOffset.UtcNow.AddMinutes(endsMinutes.Value) : DateTimeOffset.UtcNow.AddDays(variant == "expired" ? -1 : 2);
        X509Certificate2 child;
        if (variant == "ec")
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            child = new CertificateRequest("CN=" + childName, ec, HashAlgorithmName.SHA256).CreateSelfSigned(from, until);
        }
        else
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(childDn ?? "CN=" + (variant == "different-subject" ? "different-subject" : childName), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            child = variant == "different-subject"
                ? request.Create(new X500DistinguishedName("CN=" + name), X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1), from, until, RandomNumberGenerator.GetBytes(16))
                : request.CreateSelfSigned(from, until);
        }
        var publicCert = Convert.ToBase64String(child.RawData);
        if (variant == "base64-whitespace") publicCert = publicCert[..20] + " \r\n\t" + publicCert[20..];
        using var db = Database();
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + ":cert-update:" + unique };
        var stored = new CertificateDb { User = user, Thumbprint = parent.Thumbprint, PublicCert = Convert.ToBase64String(parent.RawData), PrivateCert = "synthetic-private" };
        db.Certificates.Add(stored);
        db.SaveChanges();
        return new(user, stored, parent, child, publicCert, run + ":cert-device:" + unique);
    }

    private static string CertificateUpdateBody(UpdateCertificateFixture f, string? proof = null, string? thumb = null, string? device = null) => JsonSerializer.Serialize(new
        { publicCert = f.Public, parentCertThumbprint = thumb ?? f.Parent.Thumbprint, parentCertHashSignature = proof ?? f.Sign(), deviceId = device ?? f.Device });

    private async Task<HttpResponseMessage> CertificateUpdateRequest(string json, string media = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Certificate/UpdatePublicCert");
        request.Content = new StringContent(json, Encoding.UTF8);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "certificate-update-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "certificate-update-contract");
        return response;
    }

    private static async Task AssertCertificateUpdated(HttpResponseMessage response, string cert, string contentType = "application/json; charset=utf-8")
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(contentType));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "publicCert", "parentCertThumbprint", "parentCertHashSignature", "deviceId" }));
        Assert.That(body.RootElement.GetProperty("publicCert").GetString(), Is.EqualTo(cert));
        foreach (var name in new[] { "parentCertThumbprint", "parentCertHashSignature", "deviceId" }) Assert.That(body.RootElement.GetProperty(name).ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    private string CertificateUpdateSnapshot(UpdateCertificateFixture f)
    {
        using var db = Database();
        return JsonSerializer.Serialize(new
        {
            User = db.Users.AsNoTracking().Where(u => u.Id == f.User.Id).Select(u => new { u.Id, u.Guid, u.DeviceId, u.EmailHash, u.CreationTime, u.ModifiedTime, u.ModifiedById }).Single(),
            Certs = db.Certificates.AsNoTracking().Where(c => c.UserId == f.User.Id).OrderBy(c => c.Thumbprint).Select(c => new
                { c.Thumbprint, c.UserId, c.PublicCert, c.PrivateCert, c.ParentCertId, c.ParentCertSignature, c.CreationTime, c.ModifiedTime, c.ModifiedById }).ToArray(),
            Devices = db.Devices.AsNoTracking().Where(d => d.DeviceId == f.Device).Select(d => new { d.Id, d.DeviceId, d.Platform, d.NotificationToken, d.CreationTime, d.ModifiedTime }).ToArray(),
            Links = db.UserDevices.AsNoTracking().Where(l => l.UserId == f.User.Id).Select(l => new { l.Id, l.DeviceId }).ToArray()
        });
    }

    private static async Task AssertCertificateUpdateError(HttpResponseMessage response, int status, string? message)
    {
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        var error = body.RootElement.GetProperty("errors").GetString();
        if (message == null) Assert.That(error, Is.Not.Null.And.Not.Empty);
        else Assert.That(error, Is.EqualTo(message));
    }

    [TestCase("normal")]
    [TestCase("ec")]
    [TestCase("expired-parent")]
    [TestCase("base64-whitespace")]
    [TestCase("existing-device")]
    [TestCase("different-subject")]
    [TestCase("at-strip")]
    public async Task CertificateUpdateSuccessPersistsOwnershipAndPrimaryOnly(string variant)
    {
        using var f = SeedCertificateUpdate(variant);
        long? existingId = null;
        string? existingSnapshot = null;
        if (variant == "existing-device")
        {
            using var seed = Database();
            var device = new DeviceDb { DeviceId = f.Device, Platform = "existing-platform", NotificationToken = "existing-token-" + Guid.NewGuid() };
            seed.Devices.Add(device);
            seed.SaveChanges();
            existingId = device.Id;
            existingSnapshot = TokenDevicesSnapshot(device.Id);
        }
        using var response = await CertificateUpdateRequest(CertificateUpdateBody(f));
        await AssertCertificateUpdated(response, f.Public);
        using var db = Database();
        var child = db.Certificates.AsNoTracking().Single(c => c.Thumbprint == f.Child.Thumbprint);
        Assert.That(child.UserId, Is.EqualTo(f.User.Id));
        Assert.That(child.ParentCertId, Is.EqualTo(f.Parent.Thumbprint));
        Assert.That(child.PublicCert, Is.EqualTo(f.Public));
        Assert.That(child.ParentCertSignature, Is.Null);
        Assert.That(child.PrivateCert, Is.Null);
        Assert.That(child.ModifiedById, Is.Null);
        var deviceRow = db.Devices.AsNoTracking().Single(d => d.DeviceId == f.Device);
        Assert.That(db.Users.Single(u => u.Id == f.User.Id).DeviceId, Is.EqualTo(deviceRow.Id));
        Assert.That(db.UserDevices.Any(l => l.UserId == f.User.Id), Is.False);
        Assert.That(db.Certificates.Single(c => c.Thumbprint == f.Parent.Thumbprint).PublicCert, Is.EqualTo(f.Parent.PublicCert));
        if (existingId != null)
        {
            Assert.That(deviceRow.Id, Is.EqualTo(existingId));
            Assert.That(TokenDevicesSnapshot(existingId.Value), Is.EqualTo(existingSnapshot));
        }
        else { Assert.That(deviceRow.Platform, Is.Null); Assert.That(deviceRow.NotificationToken, Is.Null); }
    }

    [TestCase("expired", 400, "Certificate is expired")]
    [TestCase("future", 400, "Certificate is not started")]
    [TestCase("name-mismatch", 400, "Certificate Email do not match")]
    [TestCase("at-retained", 400, "Certificate Email do not match")]
    [TestCase("wrong-proof", 400, "invalid signature or parentCertificate")]
    [TestCase("canonicalized-proof", 400, "invalid signature or parentCertificate")]
    [TestCase("missing-parent", 500, null)]
    [TestCase("malformed-proof", 500, null)]
    [TestCase("null-parent-public", 500, null)]
    [TestCase("malformed-parent-public", 500, null)]
    public async Task CertificateUpdateFailureDoesNotMutate(string variant, int status, string? message)
    {
        using var f = SeedCertificateUpdate(variant == "canonicalized-proof" ? "base64-whitespace" : variant);
        if (variant is "null-parent-public" or "malformed-parent-public")
        {
            using var db = Database();
            db.Certificates.Single(c => c.Thumbprint == f.Parent.Thumbprint).PublicCert = variant == "null-parent-public" ? null! : "!";
            db.SaveChanges();
        }
        var proof = variant switch { "wrong-proof" => f.Sign("other"), "canonicalized-proof" => f.Sign(Convert.ToBase64String(f.Child.RawData)), "malformed-proof" => "!", _ => f.Sign() };
        var before = CertificateUpdateSnapshot(f);
        using var response = await CertificateUpdateRequest(CertificateUpdateBody(f, proof, variant == "missing-parent" ? "missing" : null));
        await AssertCertificateUpdateError(response, status, message);
        Assert.That(CertificateUpdateSnapshot(f), Is.EqualTo(before));
    }

    [Test]
    public async Task CertificateUpdateReplayRollsBackNewDevice()
    {
        using var f = SeedCertificateUpdate();
        using var first = await CertificateUpdateRequest(CertificateUpdateBody(f));
        await AssertCertificateUpdated(first, f.Public);
        var before = CertificateUpdateSnapshot(f);
        var newDevice = f.Device + ":replay";
        using var replay = await CertificateUpdateRequest(CertificateUpdateBody(f, device: newDevice));
        await AssertCertificateUpdateError(replay, 500, null);
        Assert.That(CertificateUpdateSnapshot(f), Is.EqualTo(before));
        using var db = Database();
        Assert.That(db.Devices.Any(d => d.DeviceId == newDevice), Is.False);
    }

    [Test]
    public async Task CertificateUpdateConcurrentParentsReuseOneDevice()
    {
        var fixtures = Enumerable.Range(0, 3).Select(_ => SeedCertificateUpdate()).ToArray();
        try
        {
            var device = run + ":shared-cert-device:" + Guid.NewGuid();
            var responses = await Task.WhenAll(fixtures.Select(f => CertificateUpdateRequest(CertificateUpdateBody(f, device: device))));
            for (var i = 0; i < responses.Length; i++) using (responses[i]) await AssertCertificateUpdated(responses[i], fixtures[i].Public);
            using var db = Database();
            var row = db.Devices.Single(d => d.DeviceId == device);
            foreach (var f in fixtures) Assert.That(db.Users.Single(u => u.Id == f.User.Id).DeviceId, Is.EqualTo(row.Id));
        }
        finally { foreach (var f in fixtures) f.Dispose(); }
    }

    [TestCase(-30, 1440)]
    [TestCase(30, 1440)]
    [TestCase(-180, 1440)]
    [TestCase(180, 1440)]
    [TestCase(-1440, -30)]
    [TestCase(-1440, 30)]
    [TestCase(-1440, -180)]
    [TestCase(-1440, 180)]
    public async Task CertificateUpdateLocalDateBoundary(double startMinutes, double endMinutes)
    {
        using var f = SeedCertificateUpdate(startsMinutes: startMinutes, endsMinutes: endMinutes);
        var now = DateTime.UtcNow;
        var error = f.Child.NotAfter < now ? "Certificate is expired" : f.Child.NotBefore > now ? "Certificate is not started" : null;
        TestContext.Progress.WriteLine($"Certificate local date contract: zone={TimeZoneInfo.Local.Id}, offset={TimeZoneInfo.Local.GetUtcOffset(now)}, starts={startMinutes}, ends={endMinutes}, expected={error ?? "success"}");
        using var response = await CertificateUpdateRequest(CertificateUpdateBody(f));
        if (error == null) await AssertCertificateUpdated(response, f.Public);
        else await AssertCertificateUpdateError(response, 400, error);
    }

    [TestCase("missing")]
    [TestCase("null")]
    [TestCase("empty")]
    [TestCase("whitespace")]
    public async Task CertificateUpdateRequiredFields(string variant)
    {
        var fields = new[] { "PublicCert", "ParentCertThumbprint", "ParentCertHashSignature", "DeviceId" };
        var json = variant == "missing" ? "{}" : JsonSerializer.Serialize(fields.ToDictionary(f => f, _ => variant == "null" ? null : variant == "empty" ? "" : " \t"));
        using var response = await CertificateUpdateRequest(json);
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
    [TestCase("{\"publicCert\":123}", "$.publicCert")]
    [TestCase("{\"parentCertThumbprint\":[]}", "$.parentCertThumbprint")]
    [TestCase("{\"parentCertHashSignature\":false}", "$.parentCertHashSignature")]
    [TestCase("{\"deviceId\":123,\"DeviceId\":\"valid\"}", "$.deviceId")]
    public async Task CertificateUpdateInvalidBinding(string json, string key)
    {
        using var response = await CertificateUpdateRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, key);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    public async Task CertificateUpdateOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Certificate/UpdatePublicCert", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    public async Task CertificateUpdateUnsupportedMedia(string media)
    {
        using var response = await CertificateUpdateRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("text/json", "text/json; charset=utf-8")]
    [TestCase("application/vendor+json", "application/json; charset=utf-8")]
    public async Task CertificateUpdateNegotiation(string accept, string contentType)
    {
        using var f = SeedCertificateUpdate();
        using var response = await CertificateUpdateRequest(CertificateUpdateBody(f), "application/vendor+json", accept);
        await AssertCertificateUpdated(response, f.Public, contentType);
    }

    [TestCase("CN=chosen,OU=ignored,O=org", "CN=chosen")]
    [TestCase("OU=unit,O=org", "CN=unit")]
    [TestCase("O=organization", "CN=organization")]
    [TestCase("CN=first,CN=second", "CN=first")]
    [TestCase("CN=É😀", "CN=É😀")]
    [TestCase("L=city,C=US", "CN=city")]
    public async Task CertificateUpdateIssuerSimpleNameSelection(string parentDn, string childDn)
    {
        using var f = SeedCertificateUpdate(parentDn: parentDn, childDn: childDn);
        using var response = await CertificateUpdateRequest(CertificateUpdateBody(f));
        await AssertCertificateUpdated(response, f.Public);
    }

    [TestCase("!")]
    [TestCase("AQID")]
    public async Task CertificateUpdateValidProofForMalformedChildReturnsServerError(string child)
    {
        using var f = SeedCertificateUpdate();
        var before = CertificateUpdateSnapshot(f);
        using var response = await CertificateUpdateRequest(JsonSerializer.Serialize(new
            { publicCert = child, parentCertThumbprint = f.Parent.Thumbprint, parentCertHashSignature = f.Sign(child), deviceId = f.Device }));
        await AssertCertificateUpdateError(response, 500, null);
        Assert.That(CertificateUpdateSnapshot(f), Is.EqualTo(before));
    }

    [Test]
    public async Task CertificateUpdateSecondChildSameParentRollsBack()
    {
        using var f = SeedCertificateUpdate();
        using var first = await CertificateUpdateRequest(CertificateUpdateBody(f));
        await AssertCertificateUpdated(first, f.Public);
        using var rsa = RSA.Create(2048);
        using var second = new CertificateRequest(f.ParentKey.SubjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(2));
        var publicCert = Convert.ToBase64String(second.RawData);
        var before = CertificateUpdateSnapshot(f);
        var device = f.Device + ":second";
        using var response = await CertificateUpdateRequest(JsonSerializer.Serialize(new
            { publicCert, parentCertThumbprint = f.Parent.Thumbprint, parentCertHashSignature = f.Sign(publicCert), deviceId = device }));
        await AssertCertificateUpdateError(response, 500, null);
        Assert.That(CertificateUpdateSnapshot(f), Is.EqualTo(before));
        using var db = Database();
        Assert.That(db.Certificates.Any(c => c.Thumbprint == second.Thumbprint), Is.False);
        Assert.That(db.Devices.Any(d => d.DeviceId == device), Is.False);
    }
}
