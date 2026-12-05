using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OidcLogoutHttpContractTests
{
    private RSA? logoutSigningKey;
    private string logoutIssuer = null!, logoutKeyId = null!;

    private void SetupLogoutAuthentication()
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG")!));
        logoutIssuer = config.RootElement.GetProperty("issuer").GetString()!;
        var authority = new Uri(logoutIssuer);
        Assert.That(authority.Scheme, Is.EqualTo("http")); Assert.That(authority.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(authority.Port, Is.GreaterThan(1024));
        Assert.That(Environment.GetEnvironmentVariable("PASSI_OIDC_ISSUER"), Is.EqualTo(logoutIssuer));
        logoutKeyId = config.RootElement.GetProperty("keyId").GetString()!;
        logoutSigningKey = RSA.Create(); logoutSigningKey.ImportFromPem(config.RootElement.GetProperty("privateKeyPem").GetString());
        using var jwks = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_OIDC_JWKS_PATH")!));
        Assert.That(jwks.RootElement.GetProperty("keys")[0].GetProperty("n").GetString(), Is.EqualTo(Base64UrlEncoder.Encode(logoutSigningKey.ExportParameters(false).Modulus)));
    }

    private void ConfigureLogoutBearer(JwtBearerOptions options)
    {
        options.Authority = logoutIssuer;
        options.RequireHttpsMetadata = false;
        options.TokenValidationParameters = new TokenValidationParameters { ValidateAudience = false, ValidateIssuer = true, ValidIssuer = logoutIssuer, IssuerSigningKey = new RsaSecurityKey(logoutSigningKey!) { KeyId = logoutKeyId }, ValidateIssuerSigningKey = true };
    }

    private string? LogoutBearer(string variant, string? selectedClaims = null, long? issuedAt = null)
    {
        if (variant == "anonymous") return null;
        if (variant == "malformed") return "not-a-jwt";
        var now = issuedAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Dictionary insertion order preserves the selected JWT claim wire order.
        var claims = new Dictionary<string, object> { ["iss"] = variant == "wrong-issuer" ? "https://invalid.example" : logoutIssuer, ["exp"] = now + (variant == "expired" ? -3600 : 3600), ["nbf"] = now - 7200 };
        if (selectedClaims == null)
        {
            claims["sub"] = variant == "other-subject" ? "second-subject" : "logout-subject";
            claims["unique_name"] = variant == "other-name" ? "other-name" : "logout-name";
        }
        else
        {
            using var selected = JsonDocument.Parse(selectedClaims);
            foreach (var claim in selected.RootElement.EnumerateObject()) claims.Add(claim.Name, claim.Value.Clone());
        }
        var payload = JsonSerializer.Serialize(claims);
        var header = JsonSerializer.Serialize(new { alg = "RS256", typ = "JWT", kid = logoutKeyId });
        var input = Base64UrlEncoder.Encode(header) + "." + Base64UrlEncoder.Encode(payload);
        using var wrong = variant == "wrong-key" ? RSA.Create(2048) : null;
        return input + "." + Base64UrlEncoder.Encode((wrong ?? logoutSigningKey!).SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private void SetLogoutBearer(HttpClient browser, string variant)
    {
        var bearer = LogoutBearer(variant);
        browser.DefaultRequestHeaders.Authorization = bearer == null ? null : new AuthenticationHeaderValue("Bearer", bearer);
    }

    [TestCase("valid", "valid", true)]
    [TestCase("valid", "other-subject", false)]
    [TestCase("valid", "other-name", true)]
    [TestCase("valid", "anonymous", false)]
    [TestCase("anonymous", "valid", false)]
    [TestCase("valid", "expired", false)]
    [TestCase("expired", "anonymous", true)]
    [TestCase("anonymous", "expired", true)]
    [TestCase("expired", "expired", true)]
    [TestCase("malformed", "malformed", true)]
    [TestCase("wrong-key", "wrong-key", true)]
    [TestCase("wrong-issuer", "wrong-issuer", true)]
    [TestCase("malformed", "valid", false)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task LogoutAntiforgeryBindsAuthenticatedSubject(string getIdentity, string postIdentity, bool accepted)
    {
        using var browser = Browser(); SetLogoutBearer(browser, getIdentity);
        var form = await Form(browser, "?post_logout_redirect_uri=%2Fafter-logout");
        SetLogoutBearer(browser, postIdentity);
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(accepted ? HttpStatusCode.Found : HttpStatusCode.BadRequest));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(accepted ? "/after-logout" : null));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
    }

    [TestCase(false)] [TestCase(true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task AuthenticatedLogoutStillRequiresAntiforgery(bool tampered)
    {
        using var browser = Browser(); SetLogoutBearer(browser, "valid");
        var form = await Form(browser);
        form.Fields.RemoveAll(x => x.Key == "__RequestVerificationToken");
        if (tampered) form.Fields.Add(new("__RequestVerificationToken", "invalid"));
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest)); Assert.That(response.Headers.Location, Is.Null);
    }

    [Test]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task AuthenticatedLogoutPreservesRepeatedFormIdentity()
    {
        using var browser = Browser(); SetLogoutBearer(browser, "valid");
        var form = await Form(browser, "?client_id=" + logoutClients["app"] + "&post_logout_redirect_uri=" + Uri.EscapeDataString("https://client.example/callback"));
        for (var index = 0; index < 3; index++)
        {
            using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Found)); Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("https://client.example/callback"));
        }
        // A subsequent page under the same bearer identity still accepts the original form.
        await Form(browser);
        using var final = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(final.StatusCode, Is.EqualTo(HttpStatusCode.Found));
    }
    // Without a preferred claim, antiforgery binds every claim, ordered by mapped claim type.
    [TestCase("{\"custom\":null}", "{\"custom\":\"\"}", true)]
    [TestCase("{\"custom\":null}", "{}", false)]
    [TestCase("{\"custom\":[]}", "{}", true)]
    [TestCase("{\"custom\":[]}", "{\"custom\":null}", false)]
    [TestCase("{\"custom\":true}", "{\"custom\":\"true\"}", true)]
    [TestCase("{\"custom\":true}", "{\"custom\":false}", false)]
    [TestCase("{\"custom\":1.5}", "{\"custom\":\"1.5\"}", true)]
    [TestCase("{\"custom\":-0}", "{\"custom\":\"0\"}", true)]
    [TestCase("{\"custom\":{\"a\":1}}", "{\"custom\":\"{\\\"a\\\":1}\"}", true)]
    [TestCase("{\"custom\":{\"a\":1}}", "{\"custom\":{\"a\":2}}", false)]
    [TestCase("{\"custom\":{\"a\":1,\"b\":2}}", "{\"custom\":{\"b\":2,\"a\":1}}", false)]
    [TestCase("{\"custom\":[[1,2]]}", "{\"custom\":\"[1,2]\"}", true)]
    [TestCase("{\"custom\":[null,\"x\"]}", "{\"custom\":[\"\",\"x\"]}", true)]
    [TestCase("{\"custom\":[true,1.5,{\"a\":1},null]}", "{\"custom\":[\"true\",\"1.5\",\"{\\\"a\\\":1}\",\"\"]}", true)]
    [TestCase("{\"custom\":\"identity\"}", "{\"custom\":\"identity\"}", true)]
    [TestCase("{\"custom\":\"identity\"}", "{\"custom\":\"changed\"}", false)]
    [TestCase("{\"name\":\"identity\"}", "{\"name\":\"identity\"}", true)]
    [TestCase("{\"name\":\"identity\"}", "{\"name\":\"changed\"}", false)]
    [TestCase("{\"custom\":\"identity\",\"tenant\":\"tenant\"}", "{\"tenant\":\"tenant\",\"custom\":\"identity\"}", true)]
    [TestCase("{\"unique_name\":\"identity\"}", "{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name\":\"identity\"}", true)]
    [TestCase("{\"role\":[\"reader\",\"writer\"]}", "{\"role\":[\"reader\",\"writer\"]}", true)]
    [TestCase("{\"role\":[\"reader\",\"writer\"]}", "{\"role\":[\"reader\",\"admin\"]}", false)]
    [TestCase("{\"role\":[\"reader\",\"writer\"]}", "{\"role\":[\"writer\",\"reader\"]}", false)]
    [TestCase("{\"sub\":\"identity\"}", "{\"custom\":\"identity\"}", false)]
    [TestCase("{\"custom\":\"identity\"}", "{\"sub\":\"identity\"}", false)]
    [TestCase("{\"nameid\":[\"identity\",\"other\"]}", "{\"sub\":\"identity\"}", true)]
    [TestCase("{\"nameid\":[\"identity\",\"other\"]}", "{\"nameid\":[\"other\",\"identity\"]}", false)]
    [TestCase("{\"nameid\":[\"identity\",\"other\"]}", "{\"nameid\":[\"identity\",\"changed\"]}", true)]
    [TestCase("{\"nameid\":[],\"upn\":\"identity\"}", "{\"upn\":\"identity\"}", true)]
    [TestCase("{\"nameid\":[\"\",\"ignored\"],\"upn\":\"identity\"}", "{\"upn\":\"identity\"}", true)]
    [TestCase("{\"upn\":[\"identity\",\"other\"]}", "{\"upn\":\"identity\"}", true)]
    [TestCase("{\"upn\":[\"identity\",\"other\"]}", "{\"upn\":[\"other\",\"identity\"]}", false)]
    [TestCase("{\"nameid\":[42,43]}", "{\"sub\":\"42\"}", true)]
    [TestCase("{\"sub\":\"\",\"nameid\":\"ignored\",\"upn\":\"preferred\"}", "{\"upn\":\"preferred\"}", true)]
    [TestCase("{\"sub\":\"\",\"nameid\":\"ignored\",\"upn\":\"preferred\"}", "{\"sub\":\"ignored\"}", false)]
    [TestCase("{\"sub\":\"\",\"upn\":\"preferred\"}", "{\"upn\":\"changed\"}", false)]
    [TestCase("{\"nameid\":\"identity\"}", "{\"nameid\":\"identity\"}", true)]
    [TestCase("{\"nameid\":\"identity\"}", "{\"nameid\":\"changed\"}", false)]
    [TestCase("{\"sub\":\"identity\"}", "{\"nameid\":\"identity\"}", true)]
    [TestCase("{\"nameid\":\"identity\"}", "{\"sub\":\"identity\"}", true)]
    [TestCase("{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier\":\"identity\"}", "{\"sub\":\"identity\"}", true)]
    [TestCase("{\"sub\":\"identity\"}", "{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier\":\"identity\"}", true)]
    [TestCase("{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier\":\"identity\"}", "{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier\":\"changed\"}", false)]
    [TestCase("{\"sub\":42}", "{\"sub\":42}", true)]
    [TestCase("{\"sub\":42}", "{\"sub\":\"42\"}", true)]
    [TestCase("{\"sub\":42}", "{\"sub\":43}", false)]
    [TestCase("{\"upn\":\"identity\"}", "{\"upn\":\"identity\"}", true)]
    [TestCase("{\"upn\":\"identity\"}", "{\"upn\":\"changed\"}", false)]
    [TestCase("{\"upn\":\"identity\"}", "{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn\":\"identity\"}", true)]
    [TestCase("{\"upn\":\"identity\"}", "{\"sub\":\"identity\"}", false)]
    [TestCase("{\"upn\":\"first\",\"sub\":\"identity\"}", "{\"sub\":\"identity\",\"upn\":\"changed\"}", true)]
    [TestCase("{\"sub\":\"identity\",\"nameid\":\"other\"}", "{\"sub\":\"identity\"}", true)]
    [TestCase("{\"nameid\":\"identity\",\"sub\":\"other\"}", "{\"sub\":\"identity\"}", true)]
    [TestCase("{\"sub\":\"identity\",\"nameid\":\"other\"}", "{\"nameid\":\"other\",\"sub\":\"identity\"}", false)]
    [TestCase("{\"sub\":\"identity\",\"nameid\":\"other\"}", "{\"sub\":\"identity\",\"nameid\":\"changed\"}", true)]
    [TestCase("{\"upn\":\"identity\",\"unique_name\":\"first\"}", "{\"upn\":\"identity\",\"unique_name\":\"changed\"}", true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task LogoutPreferredIdentityClaims(string getClaims, string postClaims, bool accepted)
    {
        using var browser = Browser();
        // Fallback includes exp/nbf, so both tokens must use the same timestamps.
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LogoutBearer("valid", getClaims, issuedAt));
        var form = await Form(browser, "?post_logout_redirect_uri=%2Fpreferred-identity");
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LogoutBearer("valid", postClaims, issuedAt));
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(accepted ? HttpStatusCode.Found : HttpStatusCode.BadRequest));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(accepted ? "/preferred-identity" : null));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
    }

    [Test]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task LogoutFallbackIdentityIncludesTokenTimestamps()
    {
        using var browser = Browser();
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        const string claims = "{\"custom\":\"identity\"}";
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LogoutBearer("valid", claims, issuedAt));
        var form = await Form(browser, "?post_logout_redirect_uri=%2Ffallback-timestamps");
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LogoutBearer("valid", claims, issuedAt + 1));
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
    }
}


