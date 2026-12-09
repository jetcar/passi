using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OidcLogoutHttpContractTests
{
    private const string UserInfoPostPath = "/openidc/connect/userinfo";
    private const string UserInfoPostClaims = "{\"sub\":\"post-subject\",\"unique_name\":\"Éva\",\"email\":\"eva@example.test\",\"roles\":[\"reader\",\"reader\",\"writer\"],\"Thumbprint\":\"post-cert\",\"sessionId\":\"post-session\"}";
    private const string UserInfoPostExpected = "{\"sub\":\"post-subject\",\"email\":\"eva@example.test\",\"name\":\"Éva\",\"preferred_username\":\"Éva\",\"roles\":[\"reader\",\"reader\",\"writer\"],\"thumbprint\":\"post-cert\",\"sessionId\":\"post-session\"}";

    private void SetUserInfoPostIdentity(HttpClient browser, string claims = UserInfoPostClaims) =>
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", LogoutBearer("valid", claims));

    private static string UserInfoPostCsrf(List<KeyValuePair<string, string>> fields) =>
        fields.Single(x => x.Key == "__RequestVerificationToken").Value;

    private static async Task AssertUserInfoPostSuccess(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var actual = JsonDocument.Parse(body);
        using var expected = JsonDocument.Parse(UserInfoPostExpected);
        Assert.That(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), Is.True, body);
    }

    private static async Task AssertUserInfoPostFailure(HttpResponseMessage response, HttpStatusCode status, string? challenge = null)
    {
        Assert.That(response.StatusCode, Is.EqualTo(status));
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        Assert.That(response.Headers.WwwAuthenticate.Select(x => x.ToString()),
            Is.EqualTo(challenge == null ? Array.Empty<string>() : new[] { challenge }));
    }

    [TestCase("form")][TestCase("header")][TestCase("json")][TestCase("no-body")][TestCase("malformed-multipart")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostAcceptsRealAntiforgeryAndProjectsAllClaims(string transport)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        using var request = new HttpRequestMessage(HttpMethod.Post, UserInfoPostPath);
        if (transport == "form") request.Content = new FormUrlEncodedContent(form.Fields);
        else
        {
            request.Headers.Add("RequestVerificationToken", UserInfoPostCsrf(form.Fields));
            if (transport == "header") request.Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>());
            if (transport == "json") request.Content = new StringContent("{\"ignored\":true}", Encoding.UTF8, "application/json");
            if (transport == "malformed-multipart") request.Content = new StringContent("not-a-multipart-body", Encoding.UTF8, "multipart/form-data");
        }
        using var response = await browser.SendAsync(request);
        await AssertUserInfoPostSuccess(response);
    }

    [Test]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostCanRepeatAndLeavesGetProjectionUnchanged()
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        using (var before = await browser.GetAsync(UserInfoPostPath)) await AssertUserInfoPostSuccess(before);
        var form = await Form(browser);
        for (var index = 0; index < 2; index++)
        {
            using var response = await browser.PostAsync(UserInfoPostPath, new FormUrlEncodedContent(form.Fields));
            await AssertUserInfoPostSuccess(response);
        }
        using var after = await browser.GetAsync(UserInfoPostPath);
        await AssertUserInfoPostSuccess(after);
    }

    [TestCase("valid", "other-subject")][TestCase("anonymous", "valid")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostRejectsChangedAntiforgeryIdentity(string before, string after)
    {
        using var browser = Browser(); SetLogoutBearer(browser, before);
        var form = await Form(browser);
        SetLogoutBearer(browser, after);
        using var response = await browser.PostAsync(UserInfoPostPath, new FormUrlEncodedContent(form.Fields));
        await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase("anonymous", "Bearer")]
    [TestCase("malformed", "Bearer error=\"invalid_token\"")]
    [TestCase("wrong-key", "Bearer error=\"invalid_token\", error_description=\"The signature is invalid\"")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostChallengesMissingOrInvalidBearerBeforeAntiforgery(string identity, string challenge)
    {
        using var browser = Browser(); SetLogoutBearer(browser, identity);
        using var response = await browser.PostAsync(UserInfoPostPath, null);
        await AssertUserInfoPostFailure(response, HttpStatusCode.Unauthorized, challenge);
    }

    [TestCase(false)][TestCase(true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostRejectsMissingOrTamperedAntiforgery(bool tampered)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        form.Fields.RemoveAll(x => x.Key == "__RequestVerificationToken");
        if (tampered) form.Fields.Add(new("__RequestVerificationToken", "invalid"));
        using var response = await browser.PostAsync(UserInfoPostPath, new FormUrlEncodedContent(form.Fields));
        await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase("valid")][TestCase("invalid")][TestCase("empty")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostAntiforgeryHeaderTakesPrecedenceOverForm(string header)
    {
        var validHeader = header == "valid";
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        form.Fields.RemoveAll(x => x.Key == "__RequestVerificationToken");
        form.Fields.Add(new("__RequestVerificationToken", validHeader ? "invalid" : token));
        using var request = new HttpRequestMessage(HttpMethod.Post, UserInfoPostPath) { Content = new FormUrlEncodedContent(form.Fields) };
        request.Headers.TryAddWithoutValidation("RequestVerificationToken", validHeader ? token : header == "empty" ? "" : "invalid");
        using var response = await browser.SendAsync(request);
        if (validHeader) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [Test]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostRejectsTokenFromDifferentCookieWithSameIdentity()
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        using var other = Browser(); SetUserInfoPostIdentity(other);
        var form = await Form(browser);
        await Form(other);
        using var response = await other.PostAsync(UserInfoPostPath, new FormUrlEncodedContent(form.Fields));
        await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [Test]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostAuthenticatedWithoutSubjectReturnsBareUnauthorizedAfterValidAntiforgery()
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser, "{\"unique_name\":\"without-subject\"}");
        var form = await Form(browser);
        using var response = await browser.PostAsync(UserInfoPostPath, new FormUrlEncodedContent(form.Fields));
        await AssertUserInfoPostFailure(response, HttpStatusCode.Unauthorized);
    }

    [TestCase("valid")][TestCase("missing")][TestCase("tampered")][TestCase("file-token")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostMultipartRequiresValidTokenField(string variant)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent("ignored"), "padding");
        if (variant == "file-token") body.Add(new StringContent(UserInfoPostCsrf(form.Fields)), "__RequestVerificationToken", "token.txt");
        else if (variant != "missing") body.Add(new StringContent(variant == "valid" ? UserInfoPostCsrf(form.Fields) : "invalid"), "__RequestVerificationToken");
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        if (variant == "valid") await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase("header", false)][TestCase("header", true)]
    [TestCase("form", false)][TestCase("form", true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostRejectsDuplicateAntiforgeryTokens(string transport, bool different)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        var second = different ? "invalid" : token;
        using var request = new HttpRequestMessage(HttpMethod.Post, UserInfoPostPath);
        if (transport == "header")
        {
            request.Headers.TryAddWithoutValidation("RequestVerificationToken", new[] { token, second });
            request.Content = new FormUrlEncodedContent(form.Fields);
        }
        else request.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("__RequestVerificationToken", second)
        });
        using var response = await browser.SendAsync(request);
        await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase("urlencoded", 1024, false)][TestCase("urlencoded", 1024, true)]
    [TestCase("urlencoded", 1025, false)][TestCase("urlencoded", 1025, true)]
    [TestCase("multipart", 1024, false)][TestCase("multipart", 1024, true)]
    [TestCase("multipart", 1025, false)][TestCase("multipart", 1025, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostFormValueLimitIsSkippedWhenHeaderTokenIsValid(string encoding, int count, bool headerToken)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        var fields = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token) };
        for (var index = 1; index < count; index++) fields.Add(new("padding", "x"));
        using HttpContent body = encoding == "urlencoded" ? new FormUrlEncodedContent(fields) : new MultipartFormDataContent();
        if (body is MultipartFormDataContent parts)
            foreach (var field in fields) parts.Add(new StringContent(field.Value), field.Key);
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        if (headerToken || count == 1024) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase(128, false)][TestCase(128, true)][TestCase(129, false)][TestCase(129, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostMultipartBoundaryLimitIsSkippedWhenHeaderTokenIsValid(int length, bool headerToken)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        var boundary = new string('b', length);
        var wire = "--" + boundary + "\r\nContent-Disposition: form-data; name=\"__RequestVerificationToken\"\r\n\r\n" + token + "\r\n--" + boundary + "--\r\n";
        using var body = new ByteArrayContent(Encoding.UTF8.GetBytes(wire));
        body.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=\"" + boundary + "\"");
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        if (headerToken || length == 128) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase("query")][TestCase("json")][TestCase("text")]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostDoesNotReadAntiforgeryTokenFromQueryOrNonFormBody(string transport)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        var path = UserInfoPostPath + (transport == "query" ? "?__RequestVerificationToken=" + Uri.EscapeDataString(token) : "");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (transport == "json") request.Content = new StringContent(JsonSerializer.Serialize(new { __RequestVerificationToken = token }), Encoding.UTF8, "application/json");
        if (transport == "text") request.Content = new StringContent("__RequestVerificationToken=" + token, Encoding.UTF8, "text/plain");
        using var response = await browser.SendAsync(request);
        await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase(2097151, false)][TestCase(2097151, true)]
    [TestCase(2097152, false)][TestCase(2097152, true)]
    [TestCase(2097153, false)][TestCase(2097153, true)]
    [TestCase(4194304, false)][TestCase(4194304, true)]
    [TestCase(4194305, false)][TestCase(4194305, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostUrlencodedPaddingValueSizeLimit(int size, bool headerToken)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        using var body = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("padding", new string('x', size))
        });
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        if (headerToken || size <= 4194304) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase(2097151, false)][TestCase(2097151, true)]
    [TestCase(2097153, false)][TestCase(2097153, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostMultipartPaddingCrossesTwoMiB(int size, bool headerToken)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent(token), "__RequestVerificationToken");
        body.Add(new StringContent(new string('x', size)), "padding");
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        await AssertUserInfoPostSuccess(response);
    }

    [Test]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostUrlencodedValueLimitIsPerFieldRatherThanTotalBody()
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var padding = new string('x', 3 * 1024 * 1024);
        using var body = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", UserInfoPostCsrf(form.Fields)),
            new KeyValuePair<string, string>("padding-one", padding),
            new KeyValuePair<string, string>("padding-two", padding)
        });
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        await AssertUserInfoPostSuccess(response);
    }

    [TestCase(2048, false)][TestCase(2048, true)][TestCase(2049, false)][TestCase(2049, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostUrlencodedKeyLengthLimit(int length, bool headerToken)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        using var body = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>(new string('k', length), "x")
        });
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        if (headerToken || length == 2048) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase(4194303)][TestCase(4194306)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostUrlencodedValueLimitCountsEncodedBytes(int wireBytes)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var wire = new StringBuilder(wireBytes + 512);
        wire.Append("__RequestVerificationToken=").Append(Uri.EscapeDataString(UserInfoPostCsrf(form.Fields))).Append("&padding=");
        for (var index = 0; index < wireBytes / 3; index++) wire.Append("%61");
        using var body = new StringContent(wire.ToString(), Encoding.UTF8, "application/x-www-form-urlencoded");
        using var response = await browser.PostAsync(UserInfoPostPath, body);
        if (wireBytes <= 4194304) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }

    [TestCase(2097153, false)][TestCase(2097153, true)]
    [TestCase(4194305, false)][TestCase(4194305, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task LogoutLargeFormStillParsesBodyAfterHeaderAntiforgery(int size, bool headerToken)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        using var body = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("padding", new string('x', size))
        });
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", token);
        using var response = await browser.PostAsync(form.Action, body);
        if (size > 4194304) await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
        else
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Found));
            Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("/"));
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        }
    }

    [TestCase(29999999, false, false)][TestCase(29999999, true, false)]
    [TestCase(30000000, false, false)][TestCase(30000000, true, false)]
    [TestCase(30000001, false, false)][TestCase(30000001, true, false)]
    [TestCase(29999999, false, true)][TestCase(29999999, true, true)]
    [TestCase(30000000, false, true)][TestCase(30000000, true, true)]
    [TestCase(30000001, false, true)][TestCase(30000001, true, true)]
    [Category("OidcLogoutRegisteredHttp")]
    public async Task UserInfoPostKnownContentLengthBoundary(int totalBytes, bool headerToken, bool closeConnection)
    {
        using var browser = Browser(); SetUserInfoPostIdentity(browser);
        var form = await Form(browser);
        var token = UserInfoPostCsrf(form.Fields);
        var wire = new byte[totalBytes];
        var offset = Encoding.ASCII.GetBytes("__RequestVerificationToken=" + Uri.EscapeDataString(token), wire);
        for (var index = 0; offset < wire.Length; index++)
        {
            var prefix = "&padding" + index + "=";
            offset += Encoding.ASCII.GetBytes(prefix, wire.AsSpan(offset));
            var valueLength = Math.Min(3 * 1024 * 1024, wire.Length - offset);
            wire.AsSpan(offset, valueLength).Fill((byte)'x');
            offset += valueLength;
        }
        Assert.That(offset, Is.EqualTo(totalBytes));
        using var body = new ByteArrayContent(wire);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        body.Headers.ContentLength = totalBytes;
        using var request = new HttpRequestMessage(HttpMethod.Post, UserInfoPostPath) { Content = body };
        request.Headers.ExpectContinue = true;
        request.Headers.ConnectionClose = closeConnection;
        if (headerToken) request.Headers.Add("RequestVerificationToken", token);
        using var response = await browser.SendAsync(request);
        if (totalBytes <= 30000000) await AssertUserInfoPostSuccess(response);
        else await AssertUserInfoPostFailure(response, HttpStatusCode.BadRequest);
    }
}
