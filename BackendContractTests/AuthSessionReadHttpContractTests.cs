using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NodaTime;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private sealed record ReadFixture(Guid Id, string? Username, string Thumbprint, string? Signature,
        string? PublicCertificate, string? Challenge, DateTime Expiration);

    private ReadFixture SeedRead(bool sqlOnly = false, SessionStatus? status = SessionStatus.Confirmed,
        bool expired = false, bool nullFields = false, bool nullUsername = false)
    {
        using var db = Database();
        SessionTempRecord? cached = null;
        SimpleSessionDb sql;
        string? email;
        long userId;
        if (sqlOnly)
        {
            email = nullUsername ? null : run + ":http-read:" + Guid.NewGuid().ToString("N");
            var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = email };
            db.Users.Add(user);
            sql = new SimpleSessionDb
            {
                Guid = Guid.NewGuid(), User = user, Status = status,
                SignedHashNew = nullFields ? null : "synthetic-read-signature",
                ExpirationTime = Instant.FromDateTimeUtc(DateTime.UtcNow.AddMinutes(expired ? -5 : 5))
            };
            db.Sessions.Add(sql);
            db.SaveChanges();
            userId = user.Id;
        }
        else
        {
            cached = Seed(status, expired);
            email = cached.Email;
            userId = cached.UserId;
            sql = db.Sessions.Single(row => row.Guid == cached.Guid);
            sql.SignedHashNew = nullFields ? null : "synthetic-read-signature";
        }
        var thumb = (email ?? run + ":null-email:" + Guid.NewGuid().ToString("N")) + ":read-cert";
        db.Certificates.Add(new CertificateDb
        {
            Thumbprint = thumb, UserId = userId,
            PublicCert = nullFields ? null : "synthetic-public-certificate-Õun"
        });
        db.SaveChanges();
        db.Entry(sql).Reload(); // Response timestamp is SQL microseconds, not tracked .NET ticks.
        return new ReadFixture(sql.Guid, email, thumb, sql.SignedHashNew,
            nullFields ? null : "synthetic-public-certificate-Õun", cached?.RandomString,
            sql.ExpirationTime.ToDateTimeUtc());
    }

    private static string ReadPath(ReadFixture f) => "/passiapi/api/Auth/session?sessionId=" + f.Id
        + "&thumbprint=" + Uri.EscapeDataString(f.Thumbprint) + "&username=" + Uri.EscapeDataString(f.Username ?? "");

    private async Task AssertReadSuccess(ReadFixture f, string? accept = null, string? charset = null,
        string expectedType = "application/json", string? customPath = null)
    {
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + f.Id;
        var cacheBefore = raw.GetValue(key);
        var ttlBefore = long.Parse(raw.Custom("PTTL", key).Text);
        var sqlBefore = PersistentSessionSnapshot(f.Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, customPath ?? ReadPath(f));
        if (accept != null) request.Headers.Add("Accept", accept);
        if (charset != null) request.Headers.Add("Accept-Charset", charset);
        request.Headers.Add("X-Correlation-Id", "read-session-contract");
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(expectedType + "; charset=" + (charset ?? "utf-8")));
        using var body = JsonDocument.Parse(text);
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name),
            Is.EquivalentTo(new[] { "signedHash", "publicCert", "expirationTime", "randomString" }));
        Assert.That(body.RootElement.GetProperty("signedHash").GetString(), Is.EqualTo(f.Signature));
        Assert.That(body.RootElement.GetProperty("publicCert").GetString(), Is.EqualTo(f.PublicCertificate));
        Assert.That(body.RootElement.GetProperty("randomString").GetString(), Is.EqualTo(f.Challenge));
        Assert.That(body.RootElement.GetProperty("expirationTime").GetDateTime(), Is.EqualTo(f.Expiration));
        Assert.That(body.RootElement.GetProperty("expirationTime").GetString(), Does.EndWith("Z"));
        var expectedTimestamp = f.Expiration.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.') + "Z";
        Assert.That(body.RootElement.GetProperty("expirationTime").GetString(), Is.EqualTo(expectedTimestamp));
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset ?? "utf-8");
        PublicHttpContractTests.AssertCorrelation(response, "echo", "read-session-contract");
        Assert.That(PersistentSessionSnapshot(f.Id), Is.EqualTo(sqlBefore));
        Assert.That(raw.GetValue(key), Is.EqualTo(cacheBefore));
        var ttlAfter = long.Parse(raw.Custom("PTTL", key).Text);
        if (cacheBefore == null) Assert.That(ttlAfter, Is.EqualTo(-2));
        else Assert.That(ttlAfter, Is.InRange(1L, ttlBefore), "Read must not refresh cache TTL.");
    }

    [TestCase(false, SessionStatus.Confirmed, false, false)]
    [TestCase(false, null, false, false)]
    [TestCase(false, SessionStatus.Canceled, true, false)]
    [TestCase(false, SessionStatus.Error, true, false)]
    [TestCase(true, SessionStatus.Confirmed, false, false)]
    [TestCase(true, SessionStatus.Canceled, true, true)]
    [TestCase(false, SessionStatus.Confirmed, false, true)]
    public async Task ReadSessionReturnsOwnedSqlAndOptionalCachedChallenge(bool sqlOnly, SessionStatus? status, bool expired, bool nullFields)
        => await AssertReadSuccess(SeedRead(sqlOnly, status, expired, nullFields));

    [TestCase("application/json", null, "application/json")]
    [TestCase("text/json", null, "text/json")]
    [TestCase("application/vendor+json", null, "application/json")]
    [TestCase("application/json;q=0", null, "application/json")]
    [TestCase("text/plain", null, "application/json")]
    [TestCase("application/json", "utf-16", "application/json")]
    public async Task ReadSessionNegotiatesDto(string accept, string? charset, string contentType)
        => await AssertReadSuccess(SeedRead(), accept, charset, contentType);

    [TestCase("wrong-thumb")]
    [TestCase("wrong-user")]
    [TestCase("other-owner")]
    [TestCase("missing-session")]
    [TestCase("missing-thumb")]
    [TestCase("missing-user")]
    [TestCase("missing-id")]
    public async Task ReadSessionRejectsMismatchedOrMissingOwnership(string variant)
    {
        var f = SeedRead();
        var before = PersistentSessionSnapshot(f.Id);
        var path = ReadPath(f);
        if (variant == "wrong-thumb") path = ReadPath(f with { Thumbprint = "missing-thumb" });
        if (variant == "wrong-user") path = ReadPath(f with { Username = "missing-user" });
        if (variant == "other-owner")
        {
            var other = SeedRead();
            path = ReadPath(f with { Thumbprint = other.Thumbprint, Username = other.Username });
        }
        if (variant == "missing-session") path = ReadPath(f with { Id = Guid.NewGuid() });
        if (variant == "missing-thumb") path = "/passiapi/api/Auth/session?sessionId=" + f.Id + "&username=" + Uri.EscapeDataString(f.Username);
        if (variant == "missing-user") path = "/passiapi/api/Auth/session?sessionId=" + f.Id + "&thumbprint=" + Uri.EscapeDataString(f.Thumbprint);
        if (variant == "missing-id") path = "/passiapi/api/Auth/session?thumbprint=" + Uri.EscapeDataString(f.Thumbprint) + "&username=" + Uri.EscapeDataString(f.Username);
        using var response = await Request(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain; charset=utf-8"), text);
        Assert.That(text, Is.EqualTo("Session not found"));
        Assert.That(PersistentSessionSnapshot(f.Id), Is.EqualTo(before));
    }

    [TestCase("bad", "The value 'bad' is not valid.")]
    [TestCase("", "The value '' is invalid.")]
    public async Task ReadSessionInvalidGuidIsModelBindingProblem(string value, string error)
    {
        using var response = await Request("/passiapi/api/Auth/session?sessionId=" + value + "&thumbprint=x&username=y");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("errors").GetProperty("sessionId")[0].GetString(), Is.EqualTo(error));
    }

    [TestCase("POST")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    public async Task ReadSessionOnlyAllowsGet(string method)
    {
        using var response = await Request("/passiapi/api/Auth/session", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "GET" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("missing")]
    [TestCase("empty")]
    [TestCase("whitespace")]
    public async Task ReadSessionNullEmailOwnerMatchesNullBoundUsername(string variant)
    {
        var f = SeedRead(sqlOnly: true, nullUsername: true);
        var path = "/passiapi/api/Auth/session?sessionId=" + f.Id + "&thumbprint=" + Uri.EscapeDataString(f.Thumbprint);
        if (variant != "missing") path += "&username=" + (variant == "empty" ? "" : "%20%20%20");
        await AssertReadSuccess(f, customPath: path);
    }

    [TestCase("username", true)]
    [TestCase("username", false)]
    [TestCase("thumbprint", true)]
    [TestCase("thumbprint", false)]
    public async Task ReadSessionDuplicateStringsUseFirstValue(string field, bool validFirst)
    {
        var f = SeedRead();
        var valid = Uri.EscapeDataString(field == "username" ? f.Username! : f.Thumbprint);
        var duplicate = field + "=" + (validFirst ? valid + "&" + field + "=wrong" : "wrong&" + field + "=" + valid);
        var other = field == "username" ? "thumbprint=" + Uri.EscapeDataString(f.Thumbprint) : "username=" + Uri.EscapeDataString(f.Username!);
        var path = "/passiapi/api/Auth/session?sessionId=" + f.Id + "&" + other + "&" + duplicate;
        if (validFirst) await AssertReadSuccess(f, customPath: path);
        else
        {
            using var response = await Request(path);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Session not found"));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReadSessionChecksOwnershipBeforeDecodingCache(bool matchingOwner)
    {
        var f = SeedRead();
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + f.Id;
        var original = raw.GetValue(key);
        var originalTtl = long.Parse(raw.Custom("PTTL", key).Text);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var before = PersistentSessionSnapshot(f.Id);
        var corrupt = Newtonsoft.Json.JsonConvert.SerializeObject("{");
        try
        {
            raw.Custom("SET", key, corrupt, "PX", 60000);
            using var response = await Request(ReadPath(matchingOwner ? f : f with { Username = "wrong-owner" }));
            var text = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(matchingOwner ? HttpStatusCode.InternalServerError : HttpStatusCode.BadRequest));
            if (matchingOwner)
            {
                Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
                using var body = JsonDocument.Parse(text);
                Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
                Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
                Assert.That(body.RootElement.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
            }
            else
            {
                Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain; charset=utf-8"));
                Assert.That(text, Is.EqualTo("Session not found"));
            }
            Assert.That(raw.GetValue(key), Is.EqualTo(corrupt));
            Assert.That(long.Parse(raw.Custom("PTTL", key).Text), Is.InRange(1L, 60000L));
            Assert.That(PersistentSessionSnapshot(f.Id), Is.EqualTo(before));
        }
        finally
        {
            raw.Custom("SET", key, original, "PX", Math.Max(1L, originalTtl - elapsed.ElapsedMilliseconds));
        }
    }
}
