using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OidcCheckHttpContractTests
{
    private void AppendResponseProperty(string path, string property, object? value)
    {
        var current = routeResponses[path];
        routeResponses[path] = (current.Status,
            current.Body[..^1] + "," + JsonSerializer.Serialize(property) + ":" + JsonSerializer.Serialize(value) + "}");
    }

    private void PrependResponseProperty(string path, string property, object? value)
    {
        var current = routeResponses[path];
        routeResponses[path] = (current.Status,
            "{" + JsonSerializer.Serialize(property) + ":" + JsonSerializer.Serialize(value) + "," + current.Body[1..]);
    }

    [Test]
    public async Task LastCaseInsensitiveNullThumbprintSuppressesCertificateLookup()
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa);
        AppendResponseProperty("/controlled-check", "PUBLICCERTTHUMBPRINT", null);
        var expected = routeResponses["/controlled-check"].Body;
        using var response = await Request(extra: ProofQuery());
        await AssertReply(response, expected); AssertProofCalls(stages: 1);
    }

    [TestCase("check-numeric-user")][TestCase("check-uppercase")]
    [TestCase("certificate-last-alias")][TestCase("certificate-typed-coercion")]
    [TestCase("session-last-alias")][TestCase("session-numeric-random")]
    [TestCase("session-null-first-signature")][TestCase("session-unused-valid")]
    public async Task BackendDtoConversionsAndLastAliasesPreserveProof(string variant)
    {
        using var rsa = RSA.Create(2048);
        ConfigureProof(rsa, random: variant == "session-numeric-random" ? "42" : ServerRandom);
        var owner = ProofOwner;
        switch (variant)
        {
            case "check-numeric-user":
                AppendResponseProperty("/controlled-check", "username", 42); owner = "42"; break;
            case "check-uppercase":
                routeResponses["/controlled-check"] = (200, JsonSerializer.Serialize(new { USERNAME = ProofOwner, PUBLICCERTTHUMBPRINT = ProofThumbprint })); break;
            case "certificate-last-alias":
                using (var body = JsonDocument.Parse(routeResponses["/api/Certificate/Public"].Body))
                {
                    var valid = body.RootElement.GetProperty("publicCert").GetString();
                    routeResponses["/api/Certificate/Public"] = (200, "{\"publicCert\":\"invalid-base64\"}");
                    AppendResponseProperty("/api/Certificate/Public", "PUBLICCERT", valid);
                }
                break;
            case "certificate-typed-coercion":
                AppendResponseProperty("/api/Certificate/Public", "UserId", "42");
                AppendResponseProperty("/api/Certificate/Public", "CreationTime", "2000-01-02T03:04:05.1234567Z"); break;
            case "session-last-alias":
                using (var body = JsonDocument.Parse(routeResponses["/api/Auth/session"].Body))
                {
                    var valid = body.RootElement.GetProperty("signedHash").GetString();
                    AppendResponseProperty("/api/Auth/session", "signedHash", Convert.ToBase64String(new byte[256]));
                    AppendResponseProperty("/api/Auth/session", "SIGNEDHASH", valid);
                }
                break;
            case "session-numeric-random": AppendResponseProperty("/api/Auth/session", "randomString", 42); break;
            case "session-null-first-signature": PrependResponseProperty("/api/Auth/session", "signedHash", null); break;
            case "session-unused-valid":
                AppendResponseProperty("/api/Auth/session", "ExpirationTime", "2000-01-02T03:04:05+03:00");
                AppendResponseProperty("/api/Auth/session", "PublicCert", null); break;
        }
        var before = DateTime.UtcNow; using var response = await Request(extra: ProofQuery()); var after = DateTime.UtcNow;
        await AssertIssued(response, before, after, owner: owner); AssertProofCalls(owner: owner);
    }

    [TestCase("check-thumbprint")][TestCase("check-username")]
    [TestCase("certificate-public")][TestCase("certificate-userid-string")][TestCase("certificate-userid-null")]
    [TestCase("certificate-created-invalid")][TestCase("certificate-created-null")]
    [TestCase("session-signature")][TestCase("session-expiry-invalid")][TestCase("session-expiry-null")][TestCase("session-unused-public")]
    public async Task BackendDtoEagerlyValidatesEveryRecognizedField(string variant)
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa);
        var path = variant.StartsWith("check-") ? "/controlled-check" : variant.StartsWith("certificate-") ? "/api/Certificate/Public" : "/api/Auth/session";
        switch (variant)
        {
            case "check-thumbprint": PrependResponseProperty(path, "publicCertThumbprint", new { invalid = true }); break;
            case "check-username": PrependResponseProperty(path, "username", new { invalid = true }); break;
            case "certificate-public": PrependResponseProperty(path, "publicCert", new { invalid = true }); break;
            case "certificate-userid-string": AppendResponseProperty(path, "UserId", "not-an-integer"); break;
            case "certificate-userid-null": AppendResponseProperty(path, "UserId", null); break;
            case "certificate-created-invalid": AppendResponseProperty(path, "CreationTime", "not-a-date"); break;
            case "certificate-created-null": AppendResponseProperty(path, "CreationTime", null); break;
            case "session-signature": PrependResponseProperty(path, "signedHash", new { invalid = true }); break;
            case "session-expiry-invalid": AppendResponseProperty(path, "ExpirationTime", "not-a-date"); break;
            case "session-expiry-null": AppendResponseProperty(path, "ExpirationTime", null); break;
            case "session-unused-public": AppendResponseProperty(path, "PublicCert", new { invalid = true }); break;
        }
        using var response = await Request(extra: ProofQuery(), failed: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
        AssertProofCalls(stages: variant.StartsWith("check-") ? 1 : variant.StartsWith("certificate-") ? 2 : 3);
    }
}
