using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private sealed record PublicCertificateFixture(UserDb User, CertificateDb Certificate);
    private PublicCertificateFixture SeedPublicCertificate(string? publicCert = "synthetic public é😀\ncertificate", bool nullEmail = false, bool special = false)
    {
        using var db = Database();
        var id = Guid.NewGuid().ToString("N");
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = nullEmail ? null! : run + ":public-owner:" + id + (special ? "+é &/?=" : "") };
        var parent = new CertificateDb { User = user, Thumbprint = "parent-" + id, PublicCert = "parent-public-not-returned" };
        var certificate = new CertificateDb { User = user, Thumbprint = "thumb-a-" + id + (special ? "+é &/?=" : ""), PublicCert = publicCert!, PrivateCert = "private-never-returned-" + id, ParentCert = parent, ParentCertSignature = "parent-signature-not-returned" };
        db.Certificates.Add(certificate);
        db.SaveChanges();
        return new(user, certificate);
    }

    private static string PublicCertificateQuery(string? thumb, string? username) => "?thumbprint=" + Uri.EscapeDataString(thumb ?? "") + "&username=" + Uri.EscapeDataString(username ?? "");
    private string PublicCertificateSnapshot(PublicCertificateFixture f)
    {
        using var db = Database();
        return JsonSerializer.Serialize(new
        {
            User = db.Users.AsNoTracking().Where(u => u.Id == f.User.Id).Select(u => new { u.Id, u.Guid, u.EmailHash, u.DeviceId, u.CreationTime, u.ModifiedTime, u.ModifiedById }).Single(),
            Certificate = db.Certificates.AsNoTracking().Where(c => c.Thumbprint == f.Certificate.Thumbprint).Select(c => new
                { c.Thumbprint, c.UserId, c.PublicCert, c.PrivateCert, c.ParentCertId, c.ParentCertSignature, c.CreationTime, c.ModifiedTime, c.ModifiedById }).Single()
        });
    }

    private async Task<HttpResponseMessage> PublicCertificateRequest(string query, string? accept = null, string? charset = null, string path = "/passiapi/api/Certificate/Public", HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path + query);
        request.Headers.Add("X-Correlation-Id", "public-certificate-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "public-certificate-contract");
        return response;
    }

    private static async Task AssertPublicCertificate(HttpResponseMessage response, string? expected, string contentType = "application/json; charset=utf-8")
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(contentType));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "thumbprint", "userId", "publicCert", "parentCertSignature", "parentCertId", "creationTime" }));
        Assert.That(body.RootElement.GetProperty("publicCert").GetString(), Is.EqualTo(expected));
        Assert.That(body.RootElement.GetProperty("thumbprint").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("userId").GetInt64(), Is.EqualTo(0));
        Assert.That(body.RootElement.GetProperty("parentCertSignature").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("parentCertId").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.RootElement.GetProperty("creationTime").GetString(), Is.EqualTo("0001-01-01T00:00:00"));
    }

    [TestCase("exact")]
    [TestCase("unknown-thumb")]
    [TestCase("wrong-owner")]
    [TestCase("thumb-case")]
    [TestCase("username-case")]
    [TestCase("thumb-padding")]
    [TestCase("username-padding")]
    [TestCase("special")]
    [TestCase("null-public")]
    [TestCase("empty-public")]
    public async Task CertificatePublicLookupAndNonmutation(string variant)
    {
        var f = SeedPublicCertificate(variant == "null-public" ? null : variant == "empty-public" ? "" : "synthetic public é😀\ncertificate", special: variant == "special");
        var thumb = f.Certificate.Thumbprint;
        var username = f.User.EmailHash;
        if (variant == "unknown-thumb") thumb = "missing";
        if (variant == "wrong-owner") username = SeedPublicCertificate().User.EmailHash;
        if (variant == "thumb-case") thumb = thumb.ToUpperInvariant();
        if (variant == "username-case") username = username.ToUpperInvariant();
        if (variant == "thumb-padding") thumb = " " + thumb;
        if (variant == "username-padding") username += " ";
        var before = PublicCertificateSnapshot(f);
        using var response = await PublicCertificateRequest(PublicCertificateQuery(thumb, username));
        await AssertPublicCertificate(response, variant is "exact" or "special" or "null-public" or "empty-public" ? f.Certificate.PublicCert : null);
        Assert.That(PublicCertificateSnapshot(f), Is.EqualTo(before));
    }

    [TestCase("missing")]
    [TestCase("empty")]
    [TestCase("whitespace")]
    public async Task CertificatePublicNullOwnerMatchesMissingEmptyWhitespaceUsername(string variant)
    {
        var f = SeedPublicCertificate(nullEmail: true);
        var query = "?thumbprint=" + Uri.EscapeDataString(f.Certificate.Thumbprint) + (variant == "missing" ? "" : "&username=" + (variant == "empty" ? "" : "%20%09"));
        using var response = await PublicCertificateRequest(query);
        await AssertPublicCertificate(response, f.Certificate.PublicCert);
    }

    [TestCase("")]
    [TestCase("?thumbprint=&username=")]
    [TestCase("?thumbprint=%20%09&username=%20")]
    public async Task CertificatePublicMissingLookupReturnsNullDto(string query)
    {
        using var response = await PublicCertificateRequest(query);
        await AssertPublicCertificate(response, null);
    }

    [TestCase("thumb-first-valid", true)]
    [TestCase("thumb-first-invalid", false)]
    [TestCase("username-first-valid", true)]
    [TestCase("username-first-invalid", false)]
    [TestCase("username-first-empty-nullowner", true)]
    [TestCase("case-key", true)]
    public async Task CertificatePublicQueryBinding(string variant, bool matches)
    {
        var f = SeedPublicCertificate(nullEmail: variant == "username-first-empty-nullowner");
        var thumb = Uri.EscapeDataString(f.Certificate.Thumbprint);
        var username = Uri.EscapeDataString(f.User.EmailHash ?? "");
        var query = variant switch
        {
            "thumb-first-valid" => "?thumbprint=" + thumb + "&Thumbprint=wrong&username=" + username,
            "thumb-first-invalid" => "?thumbprint=wrong&Thumbprint=" + thumb + "&username=" + username,
            "username-first-valid" => "?thumbprint=" + thumb + "&username=" + username + "&USERNAME=wrong",
            "username-first-invalid" => "?thumbprint=" + thumb + "&username=wrong&USERNAME=" + username,
            "username-first-empty-nullowner" => "?thumbprint=" + thumb + "&username=&USERNAME=wrong",
            _ => "?THUMBPRINT=" + thumb + "&USERNAME=" + username + "&ignored=true"
        };
        using var response = await PublicCertificateRequest(query);
        await AssertPublicCertificate(response, matches ? f.Certificate.PublicCert : null);
    }

    [TestCase("application/json", null, "application/json; charset=utf-8")]
    [TestCase("text/json", null, "text/json; charset=utf-8")]
    [TestCase("application/vendor+json", null, "application/json; charset=utf-8")]
    [TestCase("application/xml", null, "application/json; charset=utf-8")]
    [TestCase("application/json", "utf-16", "application/json; charset=utf-16")]
    public async Task CertificatePublicNegotiation(string accept, string? charset, string contentType)
    {
        var f = SeedPublicCertificate();
        using var response = await PublicCertificateRequest(PublicCertificateQuery(f.Certificate.Thumbprint, f.User.EmailHash), accept, charset);
        await AssertPublicCertificate(response, f.Certificate.PublicCert, contentType);
        await PublicHttpContractTests.AssertBodyEncoding(response, await response.Content.ReadAsStringAsync(), charset ?? "utf-8");
    }

    [TestCase("POST")]
    [TestCase("PUT")]
    [TestCase("DELETE")]
    [TestCase("OPTIONS")]
    public async Task CertificatePublicOnlyAllowsGet(string method)
    {
        using var response = await PublicCertificateRequest("", method: new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "GET" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [Test]
    public async Task CertificatePublicHeadReturnsNoBody()
    {
        var f = SeedPublicCertificate();
        using var response = await PublicCertificateRequest(PublicCertificateQuery(f.Certificate.Thumbprint, f.User.EmailHash), method: HttpMethod.Head);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "GET" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("/passiapi/api/certificate/public")]
    [TestCase("/passiapi/API/CERTIFICATE/PUBLIC/")]
    [TestCase("/passiapi/api/%43ertificate/%50ublic")]
    public async Task CertificatePublicRouteNormalization(string path)
    {
        var f = SeedPublicCertificate();
        using var response = await PublicCertificateRequest(PublicCertificateQuery(f.Certificate.Thumbprint, f.User.EmailHash), path: path);
        await AssertPublicCertificate(response, f.Certificate.PublicCert);
    }

    [Test]
    public async Task CertificatePublicPlusDecodingRequiresEscapingLiteralPlus()
    {
        var f = SeedPublicCertificate(special: true);
        var query = PublicCertificateQuery(f.Certificate.Thumbprint, f.User.EmailHash).Replace("%2B", "+");
        using var response = await PublicCertificateRequest(query);
        await AssertPublicCertificate(response, null);
    }
}
