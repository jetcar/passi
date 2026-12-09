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
    private sealed record AuthorizeFixture(SessionTempRecord Session, X509Certificate2 Certificate, string Thumb) : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
        public string Sign(string? challenge = null, bool utf8 = false, bool pss = false, bool sha256 = false)
        {
            using var rsa = Certificate.GetRSAPrivateKey()!;
            return Convert.ToBase64String(rsa.SignData((utf8 ? Encoding.UTF8 : Encoding.ASCII).GetBytes(challenge ?? Session.RandomString),
                sha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA512, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1));
        }
    }

    private AuthorizeFixture SeedAuthorize(SessionStatus? status = null, bool expired = false, string challenge = "synthetic-authorize-challenge", string representation = "der")
    {
        var session = Seed(status, expired);
        session.RandomString = challenge;
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=synthetic-contract", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(representation == "expired" ? -1 : 1));
        byte[] bytes = representation switch
        {
            "pem" => Encoding.ASCII.GetBytes(cert.ExportCertificatePem()),
            "pem-wrapped" => Encoding.ASCII.GetBytes("garbage\n" + cert.ExportCertificatePem() + "\ngarbage"),
            "der-trailing" => cert.RawData.Concat(new byte[] { 1, 2, 3 }).ToArray(),
            _ => cert.RawData
        };
        using var db = Database();
        var thumb = run + ":authorize:" + Guid.NewGuid().ToString("N");
        db.Certificates.Add(new CertificateDb { Thumbprint = thumb, UserId = session.UserId, PublicCert = Convert.ToBase64String(bytes) });
        db.SaveChanges();
        return new(session, cert, thumb);
    }

    private async Task<HttpResponseMessage> AuthorizeRequest(string body, string contentType = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/Auth/Authorize");
        request.Headers.Add("X-Correlation-Id", "auth-session-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "auth-session-contract");
        return response;
    }

    private Task<HttpResponseMessage> AuthorizeRequest(AuthorizeFixture f, string? signature, string? thumb = null) =>
        AuthorizeRequest(JsonSerializer.Serialize(new { sessionId = f.Session.Guid, signedHash = signature, publicCertThumbprint = thumb ?? f.Thumb }));

    private static async Task AssertAuthorizeSuccess(HttpResponseMessage response, Guid id)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"sessionId\":\"" + id + "\",\"registeredDevices\":[]}"));
    }

    [TestCase(null, false)]
    [TestCase(SessionStatus.Error, false)]
    [TestCase(SessionStatus.Confirmed, false)]
    [TestCase(null, true)]
    [TestCase(SessionStatus.Canceled, false)]
    [TestCase(SessionStatus.Canceled, true)]
    public async Task AuthorizeValidProofHonorsExistingState(SessionStatus? status, bool expired)
    {
        using var f = SeedAuthorize(status, expired);
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + f.Session.Guid;
        var before = PersistentSessionSnapshot(f.Session.Guid);
        using var beforeDb = Database();
        var beforeRow = beforeDb.Sessions.AsNoTracking().Single(s => s.Guid == f.Session.Guid);
        var original = raw.GetValue(key);
        raw.Custom("PEXPIRE", key, 30000);
        var expiryBefore = long.Parse(raw.Custom("PEXPIRETIME", key).Text);
        var signed = f.Sign();
        using var response = await AuthorizeRequest(f, signed);
        await AssertAuthorizeSuccess(response, f.Session.Guid);
        if (status == SessionStatus.Canceled)
        {
            Assert.That(PersistentSessionSnapshot(f.Session.Guid), Is.EqualTo(before));
            Assert.That(raw.GetValue(key), Is.EqualTo(original));
            Assert.That(long.Parse(raw.Custom("PEXPIRETIME", key).Text), Is.EqualTo(expiryBefore), "Canceled authorization must not renew cache expiry.");
        }
        else
        {
            using var db = Database();
            var sql = db.Sessions.AsNoTracking().Single(s => s.Guid == f.Session.Guid);
            Assert.That(sql.Status, Is.EqualTo(SessionStatus.Confirmed));
            Assert.That(sql.SignedHashNew, Is.EqualTo(signed));
            Assert.That(sql.UserId, Is.EqualTo(f.Session.UserId));
            Assert.That(sql.ModifiedById, Is.Null);
            Assert.That(sql.CreationTime, Is.EqualTo(beforeRow.CreationTime));
            Assert.That(sql.ExpirationTime, Is.EqualTo(beforeRow.ExpirationTime));
            Assert.That(sql.ModifiedTime, Is.GreaterThanOrEqualTo(beforeRow.ModifiedTime));
            f.Session.Status = SessionStatus.Confirmed;
            f.Session.PublicCertThumbprint = f.Thumb;
            Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(redis.Get<SessionTempRecord>(f.Session.Guid.ToString())),
                Is.EqualTo(Newtonsoft.Json.JsonConvert.SerializeObject(f.Session)));
            Assert.That(long.Parse(raw.Custom("PTTL", key).Text), Is.InRange(110000L, 120000L));
            var confirmed = PersistentSessionSnapshot(f.Session.Guid);
            using var replay = await AuthorizeRequest(f, signed);
            await AssertAuthorizeSuccess(replay, f.Session.Guid);
            Assert.That(PersistentSessionSnapshot(f.Session.Guid), Is.EqualTo(confirmed), "Identical proof replay must not update SQL audit.");
        }
    }

    [TestCase("der", "ASCII")]
    [TestCase("der", "é😀")]
    [TestCase("der", "")]
    [TestCase("pem", "ASCII")]
    [TestCase("pem-wrapped", "ASCII")]
    [TestCase("der-trailing", "ASCII")]
    [TestCase("expired", "ASCII")]
    public async Task AuthorizeCertificateAndChallengeRepresentations(string representation, string challenge)
    {
        using var f = SeedAuthorize(challenge: challenge, representation: representation);
        using var response = await AuthorizeRequest(f, f.Sign());
        await AssertAuthorizeSuccess(response, f.Session.Guid);
    }

    [TestCase("wrong-challenge")]
    [TestCase("wrong-key")]
    [TestCase("pss")]
    [TestCase("sha256")]
    [TestCase("utf8")]
    [TestCase("bad-base64")]
    [TestCase("empty")]
    [TestCase("null")]
    [TestCase("unknown-thumb")]
    [TestCase("wrong-owner")]
    public async Task AuthorizeRejectsInvalidProofWithoutMutation(string variant)
    {
        using var f = SeedAuthorize(challenge: "é😀");
        string? signed = variant switch { "wrong-challenge" => f.Sign("other"), "pss" => f.Sign(pss: true), "sha256" => f.Sign(sha256: true),
            "utf8" => f.Sign(utf8: true), "bad-base64" => "!", "empty" => "", "null" => null, _ => f.Sign() };
        var thumb = f.Thumb;
        if (variant is "wrong-key" or "wrong-owner")
        {
            using var other = SeedAuthorize();
            if (variant == "wrong-key") signed = other.Sign(f.Session.RandomString);
            else thumb = other.Thumb;
        }
        if (variant == "unknown-thumb") thumb = "missing";
        var before = PersistentSessionSnapshot(f.Session.Guid);
        var cacheBefore = Newtonsoft.Json.JsonConvert.SerializeObject(redis.Get<SessionTempRecord>(f.Session.Guid.ToString()));
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + f.Session.Guid;
        raw.Custom("PEXPIRE", key, 30000);
        var expiryBefore = long.Parse(raw.Custom("PEXPIRETIME", key).Text);
        using var response = await AuthorizeRequest(f, signed, thumb);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain; charset=utf-8"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Invalid signature"));
        Assert.That(PersistentSessionSnapshot(f.Session.Guid), Is.EqualTo(before));
        Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(redis.Get<SessionTempRecord>(f.Session.Guid.ToString())), Is.EqualTo(cacheBefore));
        Assert.That(long.Parse(raw.Custom("PEXPIRETIME", key).Text), Is.EqualTo(expiryBefore), "Rejected proof must not renew cache expiry.");
    }

    [TestCase("ec", 400)]
    [TestCase("invalid-der", 400)]
    [TestCase("invalid-base64", 400)]
    [TestCase("null-cert", 500)]
    [TestCase("null-challenge", 500)]
    public async Task AuthorizeMalformedCryptographicInputs(string variant, int status)
    {
        using var f = SeedAuthorize();
        var signed = f.Sign();
        using (var db = Database())
        {
            var cert = db.Certificates.Single(c => c.Thumbprint == f.Thumb);
            if (variant == "ec")
            {
                using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                using var ecCert = new CertificateRequest("CN=synthetic-ec", ec, HashAlgorithmName.SHA256)
                    .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                cert.PublicCert = Convert.ToBase64String(ecCert.RawData);
            }
            if (variant == "invalid-der") cert.PublicCert = Convert.ToBase64String([1, 2, 3]);
            if (variant == "invalid-base64") cert.PublicCert = "!";
            if (variant == "null-cert") cert.PublicCert = null!;
            db.SaveChanges();
        }
        if (variant == "null-challenge")
        {
            f.Session.RandomString = null!;
            redis.Add(f.Session.Guid.ToString(), f.Session, TimeSpan.FromMinutes(2));
        }
        var before = PersistentSessionSnapshot(f.Session.Guid);
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + f.Session.Guid;
        var original = raw.GetValue(key);
        using var response = await AuthorizeRequest(f, signed);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        var text = await response.Content.ReadAsStringAsync();
        if (status == 400)
        {
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain; charset=utf-8"));
            Assert.That(text, Is.EqualTo("Invalid signature"));
        }
        else
        {
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
            using var body = JsonDocument.Parse(text);
            Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
            Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
            Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
        }
        Assert.That(raw.GetValue(key), Is.EqualTo(original));
        Assert.That(PersistentSessionSnapshot(f.Session.Guid), Is.EqualTo(before));
    }

    [TestCase("whitespace", 200)]
    [TestCase("padding-bits", 200)]
    [TestCase("vertical-tab", 400)]
    [TestCase("nbsp", 400)]
    public async Task AuthorizeSignatureBase64Rules(string variant, int status)
    {
        using var f = SeedAuthorize();
        var signature = f.Sign();
        if (variant == "padding-bits")
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            // RSA2048 signature is256 bytes: final quartet has two padding chars.
            var index = alphabet.IndexOf(signature[^3]);
            signature = signature[..^3] + alphabet[index | 1] + "==";
        }
        else signature = signature[..16] + (variant == "whitespace" ? " \t\r\n" : variant == "nbsp" ? "\u00a0" : "\v") + signature[16..];
        using var response = await AuthorizeRequest(f, signature);
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        if (status == 200)
        {
            await AssertAuthorizeSuccess(response, f.Session.Guid);
            using var db = Database();
            Assert.That(db.Sessions.Single(s => s.Guid == f.Session.Guid).SignedHashNew, Is.EqualTo(signature), "Preserve original signature representation.");
        }
        else Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Invalid signature"));
    }

    [TestCase("{}")]
    [TestCase("{\"signedHash\":\"\",\"publicCertThumbprint\":\"\"}")]
    public async Task AuthorizeMissingCachePrecedesSignatureValidation(string json)
    {
        using var response = await AuthorizeRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Session not found"));
    }

    [TestCase("null")]
    [TestCase("\"\"")]
    public async Task AuthorizeEmptyThumbprint(string thumbJson)
    {
        using var f = SeedAuthorize();
        var before = PersistentSessionSnapshot(f.Session.Guid);
        using var response = await AuthorizeRequest("{\"sessionId\":\"" + f.Session.Guid + "\",\"signedHash\":" + JsonSerializer.Serialize(f.Sign()) + ",\"publicCertThumbprint\":" + thumbJson + "}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Invalid signature"));
        Assert.That(PersistentSessionSnapshot(f.Session.Guid), Is.EqualTo(before));
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("{\"sessionId\":null}", "$.sessionId")]
    [TestCase("{\"sessionId\":123}", "$.sessionId")]
    [TestCase("{\"sessionId\":\"bad\"}", "$.sessionId")]
    [TestCase("{\"sessionId\":\"00000000000000000000000000000000\"}", "$.sessionId")]
    [TestCase("{\"sessionId\":\"{00000000-0000-0000-0000-000000000000}\"}", "$.sessionId")]
    [TestCase("{\"signedHash\":123}", "$.signedHash")]
    [TestCase("{\"publicCertThumbprint\":false}", "$.publicCertThumbprint")]
    public async Task AuthorizeInvalidBodyBinding(string json, string errorKey)
    {
        using var response = await AuthorizeRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, errorKey);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    public async Task AuthorizeOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/Auth/Authorize", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [Test]
    public async Task AuthorizeConcurrentIdenticalProofsConverge()
    {
        using var f = SeedAuthorize();
        var signed = f.Sign();
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => AuthorizeRequest(f, signed)));
        foreach (var response in responses)
        {
            using (response) await AssertAuthorizeSuccess(response, f.Session.Guid);
        }
        using var db = Database();
        var sql = db.Sessions.AsNoTracking().Single(s => s.Guid == f.Session.Guid);
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Confirmed));
        Assert.That(sql.SignedHashNew, Is.EqualTo(signed));
        var cached = redis.Get<SessionTempRecord>(f.Session.Guid.ToString());
        Assert.That(cached.Status, Is.EqualTo(SessionStatus.Confirmed));
        Assert.That(cached.PublicCertThumbprint, Is.EqualTo(f.Thumb));
    }

    [Test]
    public async Task AuthorizeCacheOnlySessionSucceedsWithoutSqlInsert()
    {
        using var f = SeedAuthorize();
        // A new key and Guid create a cache-only session without removing any SQL data.
        f.Session.Guid = Guid.NewGuid();
        redis.Add(f.Session.Guid.ToString(), f.Session, TimeSpan.FromMinutes(2));
        using var response = await AuthorizeRequest(f, f.Sign());
        await AssertAuthorizeSuccess(response, f.Session.Guid);
        using var db = Database();
        Assert.That(db.Sessions.Any(s => s.Guid == f.Session.Guid), Is.False);
        Assert.That(redis.Get<SessionTempRecord>(f.Session.Guid.ToString()).Status, Is.EqualTo(SessionStatus.Confirmed));
    }

    [TestCase("application/json", "application/json; charset=utf-8")]
    [TestCase("text/json", "text/json; charset=utf-8")]
    [TestCase("application/vendor+json", "application/json; charset=utf-8")]
    [TestCase("text/plain", "application/json; charset=utf-8")]
    public async Task AuthorizeResponseNegotiation(string accept, string expectedType)
    {
        using var f = SeedAuthorize();
        using var response = await AuthorizeRequest(JsonSerializer.Serialize(new { sessionId = f.Session.Guid, signedHash = f.Sign(), publicCertThumbprint = f.Thumb }), accept: accept);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(expectedType));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"sessionId\":\"" + f.Session.Guid + "\",\"registeredDevices\":[]}"));
    }

    [Test]
    public async Task AuthorizeJsonErrorNegotiation()
    {
        using var response = await AuthorizeRequest("{}", accept: "application/json");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("\"Session not found\""));
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    public async Task AuthorizeUnsupportedMedia(string contentType)
    {
        using var response = await AuthorizeRequest("{}", contentType);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [Test]
    public async Task AuthorizePropertyCasingAndDuplicateOrder()
    {
        using var f = SeedAuthorize();
        var json = "{\"SESSIONID\":\"" + f.Session.Guid.ToString().ToUpperInvariant() + "\",\"signedHash\":\"invalid\",\"SignedHash\":"
            + JsonSerializer.Serialize(f.Sign()) + ",\"PUBLICCERTTHUMBPRINT\":" + JsonSerializer.Serialize(f.Thumb) + ",\"unknown\":42}";
        using var response = await AuthorizeRequest(json, "application/vendor+json");
        await AssertAuthorizeSuccess(response, f.Session.Guid);
    }

    [Test]
    public async Task AuthorizeNullEmailMatchesNullEmailCertificateOwner()
    {
        using var f = SeedAuthorize();
        using (var db = Database())
        {
            db.Users.Single(u => u.Id == f.Session.UserId).EmailHash = null!;
            db.SaveChanges();
        }
        f.Session.Email = null!;
        redis.Add(f.Session.Guid.ToString(), f.Session, TimeSpan.FromMinutes(2));
        using var response = await AuthorizeRequest(f, f.Sign());
        await AssertAuthorizeSuccess(response, f.Session.Guid);
    }

    // Deliberately excludes cached Guid differing from request/key: Rust's known
    // mutation guard is an intentional compatibility difference tracked by the parent.
}
