using System.Net;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OidcUserLoggedInHttpContractTests
{
    private static string TokenUtcDate(string token, string claim)
    {
        using var payload = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[1]));
        return DateTimeOffset.FromUnixTimeSeconds(payload.RootElement.GetProperty(claim).GetInt64()).UtcDateTime.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<HttpResponseMessage> UserInfoRequest(string? token, string method = "GET", string? accept = null, string? charset = null, string? body = null, string? csrf = null, string? cookie = null, string path = "/openidc/connect/userinfo", string scheme = "Bearer", string? secondHeader = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", scheme + " " + token);
        if (secondHeader != null) request.Headers.TryAddWithoutValidation("Authorization", secondHeader);
        request.Headers.Add("X-Correlation-Id", "userinfo-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (csrf != null) request.Headers.TryAddWithoutValidation("RequestVerificationToken", csrf);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "userinfo-contract");
        return response;
    }

    private static async Task AssertUserInfoJson(HttpResponseMessage response, string expected, string media = "application/json", string charset = "utf-8")
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        using var actual = JsonDocument.Parse(text); using var wanted = JsonDocument.Parse(expected);
        Assert.That(actual.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(wanted.RootElement.EnumerateObject().Select(p => p.Name)));
        foreach (var property in wanted.RootElement.EnumerateObject()) Assert.That(JsonElement.DeepEquals(actual.RootElement.GetProperty(property.Name), property.Value), Is.True, property.Name + ": " + text);
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset);
    }

    [TestCase(",\"sub\":\"subject\"", "{\"sub\":\"subject\",\"email\":null,\"name\":null,\"preferred_username\":null}")]
    [TestCase(",\"sub\":42", "{\"sub\":\"42\",\"email\":null,\"name\":null,\"preferred_username\":null}")]
    [TestCase(",\"sub\":\"subject\",\"name\":\"display\",\"preferred_username\":\"preferred\"", "{\"sub\":\"subject\",\"email\":null,\"name\":null,\"preferred_username\":null}")]
    [TestCase(",\"sub\":\"subject\",\"unique_name\":\"É😀\"", "{\"sub\":\"subject\",\"email\":\"É😀\",\"name\":\"É😀\",\"preferred_username\":\"É😀\"}")]
    [TestCase(",\"sub\":\"subject\",\"unique_name\":\"login\",\"email\":\"a@b\"", "{\"sub\":\"subject\",\"email\":\"a@b\",\"name\":\"login\",\"preferred_username\":\"login\"}")]
    [TestCase(",\"sub\":\"subject\",\"unique_name\":\"login\",\"email\":null", "{\"sub\":\"subject\",\"email\":\"\",\"name\":\"login\",\"preferred_username\":\"login\"}")]
    [TestCase(",\"sub\":\"subject\",\"unique_name\":null", "{\"sub\":\"subject\",\"email\":\"\",\"name\":\"\",\"preferred_username\":\"\"}")]
    [TestCase(",\"sub\":\" \",\"EMAIL\":\"ignored\",\"UNIQUE_NAME\":\"ignored\"", "{\"sub\":\" \",\"email\":null,\"name\":null,\"preferred_username\":null}")]
    [TestCase(",\"sub\":\"subject\",\"email\":[\"first\",\"second\"],\"unique_name\":[\"name1\",\"name2\"]", "{\"sub\":\"subject\",\"email\":\"first\",\"name\":\"name1\",\"preferred_username\":\"name1\"}")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoCoreProjection(string claims, string expected)
    { using var response = await UserInfoRequest(Token(claims)); await AssertUserInfoJson(response, expected); }

    [TestCase("sub-first")][TestCase("uri-first")][TestCase("name-uri")][TestCase("email-uri")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoMappedClaimOrder(string variant)
    {
        const string prefix = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/";
        var claims = variant switch
        {
            "sub-first" => ",\"sub\":\"first\",\"" + prefix + "nameidentifier\":\"second\"",
            "uri-first" => ",\"" + prefix + "nameidentifier\":\"first\",\"sub\":\"second\"",
            "name-uri" => ",\"sub\":\"first\",\"" + prefix + "name\":\"login\",\"unique_name\":\"ignored\"",
            _ => ",\"sub\":\"first\",\"" + prefix + "emailaddress\":\"mail\",\"email\":\"ignored\""
        };
        using var response = await UserInfoRequest(Token(claims));
        await AssertUserInfoJson(response, JsonSerializer.Serialize(new { sub = "first", email = variant == "email-uri" ? "mail" : variant == "name-uri" ? "login" : null, name = variant == "name-uri" ? "login" : null, preferred_username = variant == "name-uri" ? "login" : null }));
    }

    [TestCase("", "{}")]
    [TestCase(",\"Thumbprint\":\"cert\",\"sessionId\":\"session\"", "{\"thumbprint\":\"cert\",\"sessionId\":\"session\"}")]
    [TestCase(",\"thumbprint\":\"ignored\",\"SessionId\":\"ignored\"", "{}")]
    [TestCase(",\"Thumbprint\":null,\"sessionId\":\"\"", "{}")]
    [TestCase(",\"Thumbprint\":\" \",\"sessionId\":42", "{\"thumbprint\":\" \",\"sessionId\":\"42\"}")]
    [TestCase(",\"role\":\"admin\"", "{\"roles\":[\"admin\"]}")]
    [TestCase(",\"roles\":[\"reader\",\"reader\",\"writer\"]", "{\"roles\":[\"reader\",\"reader\",\"writer\"]}")]
    [TestCase(",\"role\":\"first\",\"roles\":[\"second\",null]", "{\"roles\":[\"first\",\"second\",\"\"]}")]
    [TestCase(",\"role\":[],\"roles\":[]", "{}")]
    [TestCase(",\"ROLE\":\"ignored\",\"SESSIONID\":\"ignored\",\"ThumbPrint\":\"ignored\"", "{}")]
    [TestCase(",\"role\":[[\"nested\",\"array\"],true,42]", "{\"roles\":[\"[\\\"nested\\\",\\\"array\\\"]\",\"true\",\"42\"]}")]
    [TestCase(",\"http://schemas.microsoft.com/ws/2008/06/identity/claims/role\":\"uri\",\"roles\":[\"mapped\"]", "{\"roles\":[\"uri\",\"mapped\"]}")]
    [TestCase(",\"role\":\"old\",\"roles\":\"second\",\"role\":\"last\"", "{\"roles\":[\"last\",\"second\"]}")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoOptionalProjection(string claims, string extra)
    {
        using var expected = JsonDocument.Parse(extra);
        var properties = new Dictionary<string, object?> { ["sub"] = "subject", ["email"] = null, ["name"] = null, ["preferred_username"] = null };
        foreach (var property in expected.RootElement.EnumerateObject()) properties[property.Name] = property.Value.Clone();
        using var response = await UserInfoRequest(Token(",\"sub\":\"subject\"" + claims));
        await AssertUserInfoJson(response, JsonSerializer.Serialize(properties));
    }

    [TestCase("missing")][TestCase("empty")][TestCase("null")]
    [TestCase("uppercase")][TestCase("uppercase-uri")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoAuthenticatedWithoutSubject(string variant)
    {
        var claims = variant switch { "missing" => "", "empty" => ",\"sub\":\"\"", "uppercase" => ",\"SUB\":\"ignored\"", "uppercase-uri" => ",\"HTTP://SCHEMAS.XMLSOAP.ORG/WS/2005/05/IDENTITY/CLAIMS/NAMEIDENTIFIER\":\"ignored\"", _ => ",\"sub\":null" };
        using var response = await UserInfoRequest(Token(claims));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("missing", "GET")][TestCase("malformed", "GET")][TestCase("signature", "GET")][TestCase("issuer", "GET")][TestCase("expired", "GET")]
    [TestCase("missing", "POST")][TestCase("malformed", "POST")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoAuthenticationChallenge(string variant, string method)
    {
        var token = variant == "missing" ? null : variant == "malformed" ? "bad-token" : Token(",\"sub\":\"subject\"", tokenIssuer: variant == "issuer" ? issuer + "/wrong" : null, expires: variant == "expired" ? -600 : 3600, notBefore: -7200, wrongKey: variant == "signature");
        using var response = await UserInfoRequest(token, method);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        var challenge = response.Headers.WwwAuthenticate.Single();
        Assert.That(challenge.Scheme, Is.EqualTo("Bearer"));
        if (variant == "missing") Assert.That(challenge.Parameter, Is.Null.Or.Empty);
        else if (variant == "malformed") Assert.That(challenge.Parameter, Is.EqualTo("error=\"invalid_token\""));
        else if (variant == "signature") Assert.That(challenge.Parameter, Is.EqualTo("error=\"invalid_token\", error_description=\"The signature is invalid\""));
        else if (variant == "issuer") Assert.That(challenge.Parameter, Is.EqualTo("error=\"invalid_token\", error_description=\"The issuer '" + issuer + "/wrong' is invalid\""));
        else Assert.That(challenge.Parameter, Is.EqualTo("error=\"invalid_token\", error_description=\"The token expired at '" + TokenUtcDate(token!, "exp") + "'\""));
    }

    [TestCase("missing")][TestCase("bad-header")][TestCase("bad-cookie")][TestCase("bad-form")][TestCase("no-subject")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoPostRequiresRealAntiforgery(string variant)
    {
        using var response = await UserInfoRequest(Token(variant == "no-subject" ? "" : ",\"sub\":\"subject\""), "POST",
            body: variant == "bad-form" ? "__RequestVerificationToken=invalid" : null,
            csrf: variant == "bad-header" || variant == "bad-cookie" ? "invalid" : null,
            cookie: variant == "bad-cookie" ? ".AspNetCore.Antiforgery.invalid=invalid" : null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("application/json", "utf-8")][TestCase("text/json", "utf-8")][TestCase("text/plain", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoNegotiation(string accept, string charset)
    {
        using var response = await UserInfoRequest(Token(",\"sub\":\"subject\""), accept: accept, charset: charset);
        await AssertUserInfoJson(response, "{\"sub\":\"subject\",\"email\":null,\"name\":null,\"preferred_username\":null}", accept == "text/json" ? "text/json" : "application/json", charset);
    }

    [TestCase("HEAD")][TestCase("PUT")][TestCase("DELETE")][TestCase("OPTIONS")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoMethodBinding(string method)
    {
        using var response = await UserInfoRequest(null, method);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET", "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("/openidc/CONNECT/USERINFO/")]
    [TestCase("/openidc/connect/%75serinfo?ignored=value")]
    [Category("OidcUserInfoHttp")]
    public async Task UserInfoRouteVariants(string path)
    {
        using var response = await UserInfoRequest(Token(",\"sub\":\"subject\""), path: path);
        await AssertUserInfoJson(response, "{\"sub\":\"subject\",\"email\":null,\"name\":null,\"preferred_username\":null}");
    }

    [Test, Category("OidcUserInfoHttp")]
    public async Task UserInfoGetIgnoresCsrfAndRequestBody()
    {
        using var response = await UserInfoRequest(Token(",\"sub\":\"subject\""), body: "not-valid-form%", csrf: "invalid", cookie: ".AspNetCore.Antiforgery.invalid=invalid");
        await AssertUserInfoJson(response, "{\"sub\":\"subject\",\"email\":null,\"name\":null,\"preferred_username\":null}");
    }

    [TestCase("joined-empty", "error=\"invalid_token\"")]
    [TestCase("joined-valid", "error=\"invalid_token\"")]
    [TestCase("empty", null)]
    [TestCase("basic", null)]
    [TestCase("query", null)]
    [Category("OidcUserInfoHttp"), Category("OidcUserInfoBoundary")]
    public async Task UserInfoHeaderChallengeBoundary(string variant, string? expected)
    {
        var valid = Token(",\"sub\":\"subject\"");
        using var response = await UserInfoRequest(variant == "query" ? null : variant == "empty" || variant == "joined-empty" ? "" : valid,
            path: "/openidc/connect/userinfo" + (variant == "query" ? "?access_token=" + valid : ""),
            scheme: variant == "basic" ? "Basic" : "Bearer",
            secondHeader: variant.StartsWith("joined") ? "Bearer " + valid : null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        var challenge = response.Headers.WwwAuthenticate.Single();
        Assert.That(challenge.Scheme, Is.EqualTo("Bearer"));
        Assert.That(challenge.Parameter, Is.EqualTo(expected));
    }

    [TestCase(false)] [TestCase(true)]
    [Category("OidcUserInfoHttp"), Category("OidcUserInfoBoundary")]
    public async Task UserInfoNameIdAliasAndEmptyFirstSubject(bool emptyFirst)
    {
        var claims = ",\"nameid\":" + (emptyFirst ? "\"\"" : "\"alias\"") + ",\"sub\":\"later\"";
        using var response = await UserInfoRequest(Token(claims));
        if (!emptyFirst) await AssertUserInfoJson(response, "{\"sub\":\"alias\",\"email\":null,\"name\":null,\"preferred_username\":null}");
        else
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        }
    }

    [TestCase("future")]
    [TestCase("no-expiration")]
    [TestCase("invalid-lifetime")]
    [Category("OidcUserInfoHttp"), Category("OidcUserInfoBoundary")]
    public async Task UserInfoLifetimeChallengeDiagnostics(string variant)
    {
        var token = Token(",\"sub\":\"subject\"", expires: variant == "no-expiration" ? null : variant == "invalid-lifetime" ? 60 : 3600,
            notBefore: variant == "no-expiration" ? -60 : 600);
        using var response = await UserInfoRequest(token);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        var challenge = response.Headers.WwwAuthenticate.Single();
        Assert.That(challenge.Scheme, Is.EqualTo("Bearer"));
        TestContext.Progress.WriteLine("Lifetime challenge: " + challenge.Parameter);
        var description = variant switch
        {
            "no-expiration" => "The token has no expiration",
            "future" => "The token is not valid before '" + TokenUtcDate(token, "nbf") + "'",
            _ => "The token lifetime is invalid; NotBefore: '" + TokenUtcDate(token, "nbf") + "', Expires: '" + TokenUtcDate(token, "exp") + "'"
        };
        Assert.That(challenge.Parameter, Is.EqualTo("error=\"invalid_token\", error_description=\"" + description + "\""));
    }

    [TestCase("unsigned", "signature")]
    [TestCase("empty-signature", "signature")]
    [TestCase("unknown-key", "key")]
    [TestCase("unknown-expired", "expired")]
    [TestCase("unknown-issuer", "issuer")]
    [TestCase("missing-expired", "key")]
    [TestCase("known-expired", "signature")]
    [Category("OidcUserInfoHttp"), Category("OidcChallengeBoundary")]
    public async Task UserInfoSignatureFailureOrdering(string variant, string failure)
    {
        var token = Token(",\"sub\":\"subject\"", algorithm: variant == "unsigned" ? "none" : "RS256",
            keyId: variant == "missing-expired" ? null : variant.StartsWith("unknown") ? "unrecognized-key" : "default",
            expires: variant.EndsWith("expired") ? -600 : 3600, notBefore: -7200,
            tokenIssuer: variant == "unknown-issuer" ? issuer + "/wrong" : null,
            wrongKey: variant != "unsigned" && variant != "empty-signature");
        if (variant == "empty-signature") token = token[..(token.LastIndexOf('.') + 1)];
        using var response = await UserInfoRequest(token);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        var challenge = response.Headers.WwwAuthenticate.Single();
        Assert.That(challenge.Scheme, Is.EqualTo("Bearer"));
        TestContext.Progress.WriteLine(variant + " challenge: " + challenge.Parameter);
        var description = failure switch
        {
            "signature" => "The signature is invalid",
            "expired" => "The token expired at '" + TokenUtcDate(token, "exp") + "'",
            "issuer" => "The issuer '" + issuer + "/wrong' is invalid",
            _ => "The signature key was not found"
        };
        Assert.That(challenge.Parameter, Is.EqualTo("error=\"invalid_token\", error_description=\"" + description + "\""));
    }
}
