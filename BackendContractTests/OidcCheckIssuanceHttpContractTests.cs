using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OidcCheckHttpContractTests
{
    private const string ProofOwner = "synthetic-proof-owner";
    private const string ProofThumbprint = "synthetic-proof-thumbprint";
    private const string ServerRandom = "server-owned-proof-É😀";
    private const string BrowserNonce = "different-browser-nonce";
    private const string ReturnedState = "state &+?😀";
    private string checkProofBody = "";

    private void ConfigureProof(RSA rsa, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null,
        string? random = ServerRandom, string? signature = "<valid>")
    {
        var request = new CertificateRequest("CN=synthetic-proof", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(notBefore ?? DateTimeOffset.UtcNow.AddDays(-2), notAfter ?? DateTimeOffset.UtcNow.AddDays(2));
        checkProofBody = JsonSerializer.Serialize(new { username = ProofOwner, publicCertThumbprint = ProofThumbprint });
        routeResponses["/controlled-check"] = (200, checkProofBody);
        routeResponses["/api/Certificate/Public"] = (200, JsonSerializer.Serialize(new { publicCert = Convert.ToBase64String(cert.Export(X509ContentType.Cert)) }));
        var signed = signature == "<valid>" ? Convert.ToBase64String(rsa.SignData(Encoding.ASCII.GetBytes(random ?? ""), HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1)) : signature;
        routeResponses["/api/Auth/session"] = (200, JsonSerializer.Serialize(new
        {
            randomString = random, signedHash = signed,
            // Check currently delegates expiry policy to the session endpoint;
            // the returned timestamp is not inspected by this controller.
            expirationTime = DateTime.UtcNow.AddDays(-1), publicCert = "unused-session-certificate"
        }));
    }

    private void AssertProofCalls(int requests = 1, int stages = 3, string owner = ProofOwner)
    {
        var calls = captured.ToArray(); Assert.That(calls.Length, Is.EqualTo(requests * stages));
        var expected = new[] { "/controlled-check?sessionId=session-proof",
            "/api/Certificate/Public?thumbprint=" + ProofThumbprint + "&username=" + owner,
            "/api/Auth/session?sessionId=session-proof&thumbprint=" + ProofThumbprint + "&username=" + owner };
        if (requests == 1) Assert.That(calls.Select(c => c.Path), Is.EqualTo(expected.Take(stages)));
        else foreach (var path in expected.Take(stages)) Assert.That(calls.Count(c => c.Path == path), Is.EqualTo(requests));
        foreach (var call in calls)
        {
            Assert.That(call.Method, Is.EqualTo("GET")); Assert.That(call.ContentType, Is.Null);
            Assert.That(call.Body, Is.Empty); Assert.That(call.Trace, Is.Not.Empty);
        }
    }

    private static string ProofQuery(string? scopes = null, string? method = null, string? challenge = null) =>
        "nonce=" + Uri.EscapeDataString(BrowserNonce) + "&state=" + Uri.EscapeDataString(ReturnedState)
        + (scopes == null ? "" : "&scope=" + Uri.EscapeDataString(scopes))
        + (method == null ? "" : "&code_challenge_method=" + Uri.EscapeDataString(method))
        + (challenge == null ? "" : "&code_challenge=" + Uri.EscapeDataString(challenge));

    private async Task<string> AssertIssued(HttpResponseMessage response, DateTime before, DateTime after,
        string[]? scopes = null, string? method = "S256", string? challenge = null, string redirect = "https://client.example/callback", string owner = ProofOwner)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var result = JsonDocument.Parse(body);
        Assert.That(result.RootElement.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "redirect_url" }));
        var location = result.RootElement.GetProperty("redirect_url").GetString()!;
        var code = QueryHelpers.ParseQuery(new Uri(location).Query)["code"].ToString();
        Assert.That(code, Does.Match("^[a-f0-9]{32}$"));
        Assert.That(location, Is.EqualTo(redirect + (redirect.Contains('?') ? "&" : "?") + "code=" + code + "&state=" + Uri.EscapeDataString(ReturnedState)));
        var key = "OpenIDC.Models.AuthorizationCode.oidc:authcode:" + code;
        Assert.That(redisBefore.ContainsKey(key), Is.False);
        var raw = rawRedis.GetValue(key); Assert.That(raw, Is.Not.Null);
        using var outer = JsonDocument.Parse(raw); Assert.That(outer.RootElement.ValueKind, Is.EqualTo(JsonValueKind.String));
        using var stored = JsonDocument.Parse(outer.RootElement.GetString()!); var dto = stored.RootElement;
        Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[]
        { "Code", "ClientId", "Subject", "RedirectUri", "Scopes", "ExpiresAt", "CodeChallenge", "CodeChallengeMethod", "Nonce", "Claims" }));
        Assert.That(dto.GetProperty("Code").GetString(), Is.EqualTo(code));
        Assert.That(dto.GetProperty("ClientId").GetString(), Is.EqualTo(clientId));
        Assert.That(dto.GetProperty("Subject").GetString(), Is.EqualTo(owner));
        Assert.That(dto.GetProperty("RedirectUri").GetString(), Is.EqualTo(redirect));
        Assert.That(dto.GetProperty("Scopes").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(scopes ?? ["openid", "profile", "email"]));
        Assert.That(dto.GetProperty("CodeChallenge").GetString(), Is.EqualTo(challenge));
        Assert.That(dto.GetProperty("CodeChallengeMethod").GetString(), Is.EqualTo(method));
        Assert.That(dto.GetProperty("Nonce").GetString(), Is.EqualTo(BrowserNonce));
        Assert.That(dto.GetProperty("ExpiresAt").GetDateTime(), Is.InRange(before.AddMinutes(5), after.AddMinutes(5)));
        Assert.That(dto.GetProperty("Claims").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()), Is.EqualTo(new Dictionary<string, string?>
        { ["email"] = owner, ["name"] = owner, ["preferred_username"] = owner, ["Thumbprint"] = ProofThumbprint, ["sessionId"] = "session-proof" }));
        // Redis TTL is a whole-second observation; expiry is separately bounded
        // exactly against the application clock above. Never consume/delete codes.
        var ttl = rawRedis.GetTimeToLive(key); Assert.That(ttl, Is.Not.Null);
        Assert.That(ttl!.Value.TotalSeconds, Is.InRange(240, 301));
        allowedNewCodeKeys.Add(key);
        return code;
    }

    [TestCase("GET")][TestCase("POST")]
    public async Task ValidServerProofIssuesExactlyOneStoredCode(string method)
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa);
        var before = DateTime.UtcNow; using var response = await Request(method, extra: ProofQuery()); var after = DateTime.UtcNow;
        await AssertIssued(response, before, after); AssertProofCalls();
    }

    [TestCase("openid  email ", "arbitrary", "not-validated")]
    [TestCase("custom", "plain", "")]
    [TestCase("", " ", "proof")]
    public async Task ScopeAndPkceAreStoredWithoutPolicyEnforcement(string scopes, string method, string challenge)
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa);
        var before = DateTime.UtcNow; using var response = await Request(extra: ProofQuery(scopes, method, challenge)); var after = DateTime.UtcNow;
        await AssertIssued(response, before, after, string.IsNullOrWhiteSpace(scopes) ? null : scopes.Split(' '),
            string.IsNullOrWhiteSpace(method) ? "S256" : method, string.IsNullOrWhiteSpace(challenge) ? null : challenge);
        AssertProofCalls();
    }

    [Test]
    public async Task ExistingRedirectQueryAndStateArePreserved()
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa);
        const string redirect = "https://client.example/callback?existing=one";
        var before = DateTime.UtcNow; using var response = await Request(redirect: redirect, extra: ProofQuery()); var after = DateTime.UtcNow;
        await AssertIssued(response, before, after, redirect: redirect); AssertProofCalls();
    }

    [TestCase(false)][TestCase(true)]
    public async Task RepeatedProofIssuesDistinctCodesWithoutConsumingSession(bool parallel)
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa); var before = DateTime.UtcNow;
        HttpResponseMessage[] responses;
        if (parallel) responses = await Task.WhenAll(Request(extra: ProofQuery()), Request(extra: ProofQuery()));
        else responses = [await Request(extra: ProofQuery()), await Request(extra: ProofQuery())];
        var after = DateTime.UtcNow;
        try
        {
            var first = await AssertIssued(responses[0], before, after); var second = await AssertIssued(responses[1], before, after);
            Assert.That(first, Is.Not.EqualTo(second)); AssertProofCalls(requests: 2);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestCase("expired")][TestCase("future")]
    public async Task CertificateDatesRejectBeforeSessionLookup(string variant)
    {
        using var rsa = RSA.Create(2048);
        ConfigureProof(rsa, DateTimeOffset.UtcNow.AddDays(variant == "future" ? 1 : -3), DateTimeOffset.UtcNow.AddDays(variant == "future" ? 3 : -1));
        using var response = await Request(extra: ProofQuery()); await AssertReply(response, "Invalid Certificate"); AssertProofCalls(stages: 2);
    }

    [TestCase("wrong-signature")][TestCase("browser-only-signature")][TestCase("empty-random")][TestCase("null-random")]
    [TestCase("empty-signature")][TestCase("null-signature")]
    public async Task InvalidOrMissingServerProofCreatesNoCode(string variant)
    {
        using var rsa = RSA.Create(2048);
        ConfigureProof(rsa, random: variant == "empty-random" ? "" : variant == "null-random" ? null : ServerRandom,
            signature: variant switch { "empty-signature" => "", "null-signature" => null,
                "wrong-signature" => Convert.ToBase64String(new byte[256]),
                "browser-only-signature" => Convert.ToBase64String(rsa.SignData(Encoding.ASCII.GetBytes(BrowserNonce), HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1)), _ => "<valid>" });
        using var response = await Request(extra: ProofQuery()); await AssertReply(response, "Invalid Signature"); AssertProofCalls();
    }

    [TestCase("certificate")][TestCase("session")]
    public async Task DependencyFailureUsesLegacyStageSpecificError(string stage)
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa);
        routeResponses[stage == "certificate" ? "/api/Certificate/Public" : "/api/Auth/session"] = (400, "dependency denied");
        using var response = await Request(extra: ProofQuery());
        await AssertReply(response, stage == "certificate" ? "dependency denied " : checkProofBody);
        AssertProofCalls(stages: stage == "certificate" ? 2 : 3);
    }

    [TestCase("certificate-json")][TestCase("certificate-null")][TestCase("certificate-base64")]
    [TestCase("session-json")][TestCase("session-null")][TestCase("signature-base64")][TestCase("ec-certificate")]
    public async Task MalformedCertificateOrSessionProofIsUnhandled(string variant)
    {
        using var rsa = RSA.Create(2048); ConfigureProof(rsa, signature: variant == "signature-base64" ? "not-base64" : "<valid>");
        if (variant.StartsWith("certificate-")) routeResponses["/api/Certificate/Public"] = (200, variant switch
        { "certificate-json" => "{", "certificate-null" => "null", _ => "{\"publicCert\":\"invalid-base64\"}" });
        if (variant.StartsWith("session-")) routeResponses["/api/Auth/session"] = (200, variant == "session-json" ? "{" : "null");
        if (variant == "ec-certificate")
        {
            using var ec = ECDsa.Create(); var request = new CertificateRequest("CN=synthetic-ec", ec, HashAlgorithmName.SHA256);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(2));
            routeResponses["/api/Certificate/Public"] = (200, JsonSerializer.Serialize(new { publicCert = Convert.ToBase64String(cert.Export(X509ContentType.Cert)) }));
        }
        using var response = await Request(extra: ProofQuery(), failed: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
        AssertProofCalls(stages: variant.StartsWith("certificate-") ? 2 : 3);
    }
}
