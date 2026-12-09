using System.Net;
using System.Text;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OidcTokenExchangeHttpContractTests
{
    [TestCase("GET")][TestCase("HEAD")][TestCase("PUT")][TestCase("OPTIONS")]
    public async Task TokenMethodsRejectBeforeStoreAccess(string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/openidc/connect/token");
        using var response = await http.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
    }

    [TestCase("application/json")][TestCase("text/plain")][TestCase("multipart/form-data; boundary=contract")]
    public async Task TokenContentTypesRejectBeforeStoreAccess(string contentType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openidc/connect/token") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("{}")) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        using var response = await http.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
    }

    [TestCase("")][TestCase("   ")][TestCase("AUTHORIZATION_CODE")][TestCase("Authorization_Code")]
    public async Task UnsupportedGrantNeverConsumesCode(string grant)
    {
        var code = await SeedCode(); var form = Form(code); form["grant_type"] = grant;
        using var response = await Exchange(form); await AssertError(response, HttpStatusCode.BadRequest, "unsupported_grant_type");
        Assert.That(redis.GetValue(CodeKey(code)), Is.EqualTo(ownedCodes[CodeKey(code)]));
    }

    [Test]
    public async Task GrantWhitespaceIsTrimmedBeforeDispatch()
    {
        var code = await SeedCode(); var form = Form(code); form["grant_type"] = " \tauthorization_code\r\n";
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form); var after = DateTimeOffset.UtcNow;
        await AssertSuccess(response, code, before, after);
    }

    [TestCase(true)][TestCase(false)]
    public async Task DuplicateFormValuesUseFirstValue(bool validFirst)
    {
        var code = await SeedCode(); var fields = Form(code).Where(p => p.Key != "client_id").ToList();
        fields.Add(new("CLIENT_ID", validFirst ? publicId : "unknown")); fields.Add(new("client_id", validFirst ? "unknown" : publicId));
        Assert.That(ownedCodes.ContainsKey(CodeKey(code)), Is.True);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openidc/connect/token") { Content = new FormUrlEncodedContent(fields) };
        var before = DateTimeOffset.UtcNow; using var response = await http.SendAsync(request); var after = DateTimeOffset.UtcNow;
        if (validFirst) await AssertSuccess(response, code, before, after);
        else { await AssertError(response, HttpStatusCode.Unauthorized, "invalid_client"); Assert.That(redis.GetValue(CodeKey(code)), Is.EqualTo(ownedCodes[CodeKey(code)])); }
    }

    [TestCase("Basic !invalid!")][TestCase("Basic bm8tY29sb24=")][TestCase("Bearer unrelated")]
    public async Task MalformedBasicDoesNotAuthenticateOrConsume(string header)
    {
        var code = await SeedCode(true); var form = Form(code, true); form.Remove("client_id");
        using var response = await Exchange(form, header); await AssertError(response, HttpStatusCode.Unauthorized, "invalid_client");
        Assert.That(redis.GetValue(CodeKey(code)), Is.EqualTo(ownedCodes[CodeKey(code)]));
    }

    [Test]
    public async Task BasicSchemeCaseAndBase64WhitespaceAreAccepted()
    {
        var code = await SeedCode(true); var form = Form(code, true); form.Remove("client_id");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(privateId + ":" + Secret));
        var auth = "bAsIc  " + encoded[..8] + " " + encoded[8..] + " ";
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form, auth); var after = DateTimeOffset.UtcNow;
        await AssertSuccess(response, code, before, after, true);
    }

    [TestCase("https://CLIENT.example/token-callback")][TestCase("https://client.example/token-callback/")]
    public async Task TokenRedirectComparisonIsExact(string redirect)
    {
        var code = await SeedCode(); var form = Form(code); form["redirect_uri"] = redirect;
        using var response = await Exchange(form); await AssertError(response, HttpStatusCode.BadRequest, "invalid_grant", "Redirect URI mismatch"); AssertConsumed(code);
    }

    [TestCase("plain", "x")][TestCase("S256", "x")][TestCase("plain", "é😀")][TestCase("S256", "é😀")]
    public async Task PkceUsesCurrentEncodingWithoutVerifierLengthValidation(string method, string verifier)
    {
        var code = await SeedCode(method: method, verifier: verifier); var form = Form(code); form["code_verifier"] = verifier;
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form); var after = DateTimeOffset.UtcNow;
        await AssertSuccess(response, code, before, after);
    }

    [TestCase("s256")][TestCase("PLAIN")]
    public async Task PkceMethodIsCaseSensitive(string method)
    {
        var code = await SeedCode(method: method); using var response = await Exchange(Form(code));
        await AssertError(response, HttpStatusCode.BadRequest, "invalid_grant", "Invalid code verifier"); AssertConsumed(code);
    }
}
