using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NodaTime;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    private static bool SignupCodeEnabled => bool.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_DO_NOT_SEND_MAIL") is { Length: > 0 } value ? value : "false");

    private UserInvitationDb SeedSignupCode(int? tries = 0, bool confirmed = false, string? code = "Code-a42", bool? deletion = null)
    {
        using var db = Database();
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + "." + Guid.NewGuid().ToString("N") + "@contract.example" };
        var invitation = new UserInvitationDb { User = user, Code = code!, TryCount = tries, IsConfirmed = confirmed, Delete = deletion };
        db.Invitations.Add(invitation);
        db.SaveChanges();
        return invitation;
    }

    private static string SignupCodeBody(string? email) => JsonSerializer.Serialize(new { email, deviceId = "synthetic-device", userGuid = Guid.Empty });

    private async Task<HttpResponseMessage> SignupCodeRequest(string body, string? media = "application/json", string? accept = null, string? charset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/SignUp/Code");
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = media == null ? null : System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "signup-code-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "signup-code-contract");
        return response;
    }

    private static async Task AssertSignupCode(HttpResponseMessage response, string? enabledValue, bool json = false, string encoding = "utf-8", string jsonMedia = "application/json")
    {
        var expected = SignupCodeEnabled ? enabledValue : "test";
        var text = await response.Content.ReadAsStringAsync();
        if (expected == null)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(text, Is.Empty);
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            return;
        }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo($"{(json ? jsonMedia : "text/plain")}; charset={encoding}"));
        if (json)
        {
            using var document = JsonDocument.Parse(text);
            Assert.That(document.RootElement.GetString(), Is.EqualTo(expected));
        }
        else Assert.That(text, Is.EqualTo(expected));
        await PublicHttpContractTests.AssertBodyEncoding(response, text, encoding);
    }

    [TestCase(0, false, null, true)]
    [TestCase(9, false, false, true)]
    [TestCase(-1, false, true, true)]
    [TestCase(int.MinValue, false, null, true)]
    [TestCase(10, false, null, false)]
    [TestCase(int.MaxValue, false, null, false)]
    [TestCase(null, false, null, false)]
    [TestCase(0, true, null, false)]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeEligibility(int? tries, bool confirmed, bool? deletion, bool eligible)
    {
        var item = SeedSignupCode(tries, confirmed, deletion: deletion);
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(item.User.EmailHash));
        await AssertSignupCode(response, eligible ? item.Code : null);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [TestCase("newest")]
    [TestCase("ineligible-newest")]
    [TestCase("confirmed-newest")]
    [TestCase("null-code")]
    [TestCase("empty-code")]
    [TestCase("old-date")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeNewestEligibleId(string variant)
    {
        var item = SeedSignupCode();
        var expected = variant == "null-code" ? null : variant == "empty-code" ? "" : "new-code";
        using (var db = Database())
        {
            var next = new UserInvitationDb { UserId = item.UserId, Code = expected!, TryCount = variant == "ineligible-newest" ? 10 : 0, IsConfirmed = variant == "confirmed-newest", Delete = true };
            db.Invitations.Add(next);
            db.SaveChanges();
            next.CreationTime = Instant.FromUtc(2000, 1, 1, 0, 0);
            db.SaveChanges();
        }
        if (variant is "ineligible-newest" or "confirmed-newest") expected = item.Code;
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(item.User.EmailHash));
        await AssertSignupCode(response, expected);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [TestCase("exact")]
    [TestCase("trim")]
    [TestCase("unicode-trim")]
    [TestCase("case")]
    [TestCase("unknown")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeEmailLookup(string variant)
    {
        var item = SeedSignupCode();
        var email = variant switch { "trim" => " " + item.User.EmailHash + " ", "unicode-trim" => "\u0085" + item.User.EmailHash + "\u00a0", "case" => item.User.EmailHash.ToUpperInvariant(), "unknown" => "unknown@contract.example", _ => item.User.EmailHash };
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(email));
        await AssertSignupCode(response, variant is "case" or "unknown" ? null : item.Code);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeMissingEmailDependsOnConfiguration(bool explicitNull)
    {
        var body = explicitNull ? SignupCodeBody(null) : "{\"deviceId\":\"synthetic\",\"userGuid\":\"00000000-0000-0000-0000-000000000000\"}";
        using var response = await SignupCodeRequest(body);
        if (!SignupCodeEnabled) { await AssertSignupCode(response, null); return; }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(json.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
        Assert.That(json.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(json.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
        Assert.That(json.RootElement.GetProperty("errors").GetString(), Is.Not.Null.And.Not.Empty);
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("missing-at")]
    [TestCase("a@@b")]
    [TestCase("@b")]
    [TestCase("a@")]
    [TestCase("a@b\r\n")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeInvalidEmail(string email)
    {
        using var response = await SignupCodeRequest(SignupCodeBody(email));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var text = await response.Content.ReadAsStringAsync();
        AssertSyncProblem(text, 400, "Email");
        using var json = JsonDocument.Parse(text);
        Assert.That(json.RootElement.GetProperty("errors").GetProperty("Email")[0].GetString(), Is.EqualTo("The Email field is not a valid e-mail address."));
    }

    [TestCase("{}")]
    [TestCase("{\"deviceId\":null,\"userGuid\":null}")]
    [TestCase("{\"deviceId\":\" \\t\"}")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeRequiredFields(string body)
    {
        using var response = await SignupCodeRequest(body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(json.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "DeviceId", "UserGuid" }));
        foreach (var name in new[] { "DeviceId", "UserGuid" }) Assert.That(json.RootElement.GetProperty("errors").GetProperty(name)[0].GetString(), Is.EqualTo($"The {name} field is required."));
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("[]", "$")]
    [TestCase("{\"email\":1}", "$.email")]
    [TestCase("{\"deviceId\":false}", "$.deviceId")]
    [TestCase("{\"userGuid\":\"bad\"}", "$.userGuid")]
    [TestCase("{\"userGuid\":123}", "$.userGuid")]
    [TestCase("{\"email\":false,\"Email\":\"a@b\"}", "$.email")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeBindingErrors(string body, string path)
    {
        using var response = await SignupCodeRequest(body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, path);
    }

    [TestCase("application/json", true, "application/json", "utf-8")]
    [TestCase("text/json", true, "text/json", "utf-8")]
    [TestCase("text/plain", false, "", "utf-8")]
    [TestCase("application/xml", false, "", "utf-8")]
    [TestCase("application/json", true, "application/json", "utf-16")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeNegotiation(string accept, bool json, string media, string charset)
    {
        var item = SeedSignupCode(code: "é\"\\");
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(item.User.EmailHash), accept: accept, charset: charset);
        await AssertSignupCode(response, item.Code, json, charset, media);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeOnlyPost(string method)
    {
        using var response = await Request("/passiapi/api/SignUp/Code", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase(null)]
    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeUnsupportedMedia(string? media)
    {
        using var response = await SignupCodeRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("a@b")]
    [TestCase(" @ ")]
    [TestCase("\ta@b\t")]
    [TestCase("é@例子")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodePermissiveEmailValidation(string suffix)
    {
        var item = SeedSignupCode();
        // Keep every identity unique while preserving the address feature under test.
        var email = suffix == " @ " ? " " + item.User.Id + "@ " : item.User.Id + suffix;
        using (var db = Database())
        {
            db.Users.Single(u => u.Id == item.UserId).EmailHash = email.Trim();
            db.SaveChanges();
        }
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(email));
        await AssertSignupCode(response, item.Code);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [Test, Category("SignupCodeHttp")]
    public async Task SignupCodeOrderedDuplicatePropertiesAndUnknownField()
    {
        var item = SeedSignupCode();
        var before = SignupCheckSnapshot(item.UserId);
        var body = "{\"email\":\"wrong@contract.example\",\"EMAIL\":" + JsonSerializer.Serialize(item.User.EmailHash)
            + ",\"deviceId\":\"synthetic\",\"USERGUID\":\"00000000-0000-0000-0000-000000000000\",\"guids\":123}";
        using var response = await SignupCodeRequest(body, "application/vendor+json");
        await AssertSignupCode(response, item.Code);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [TestCase("application/json")]
    [TestCase("text/plain")]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeNullResultIgnoresAccept(string accept)
    {
        var item = SeedSignupCode(code: null);
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(item.User.EmailHash), accept: accept);
        await AssertSignupCode(response, null, json: accept == "application/json");
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [TestCase("D", true)]
    [TestCase("N", false)]
    [TestCase("B", false)]
    [TestCase("P", false)]
    [TestCase("X", false)]
    [Category("SignupCodeHttp")]
    public async Task SignupCodeGuidFormats(string format, bool accepted)
    {
        var item = SeedSignupCode();
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(JsonSerializer.Serialize(new { email = item.User.EmailHash, deviceId = "synthetic", userGuid = Guid.NewGuid().ToString(format).ToUpperInvariant() }));
        if (accepted) await AssertSignupCode(response, item.Code);
        else { Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest)); AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, "$.userGuid"); }
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }

    [Test, Category("SignupCodeHttp")]
    public async Task SignupCodeDuplicateGuidNullLastIsRequiredError()
    {
        using var response = await SignupCodeRequest("{\"email\":\"a@b\",\"deviceId\":\"synthetic\",\"userGuid\":\"00000000-0000-0000-0000-000000000000\",\"UserGuid\":null}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, "UserGuid");
    }

    [Test, Category("SignupCodeHttp")]
    public async Task SignupCodeCombinedValidationErrors()
    {
        using var response = await SignupCodeRequest("{\"email\":\"invalid\",\"deviceId\":\" \"}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var errors = json.RootElement.GetProperty("errors");
        Assert.That(errors.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Email", "DeviceId", "UserGuid" }));
        Assert.That(errors.GetProperty("Email")[0].GetString(), Is.EqualTo("The Email field is not a valid e-mail address."));
        foreach (var name in new[] { "DeviceId", "UserGuid" }) Assert.That(errors.GetProperty(name)[0].GetString(), Is.EqualTo($"The {name} field is required."));
    }

    [Test, Category("SignupCodeHttp")]
    public async Task SignupCodeEmptyResultJson()
    {
        var item = SeedSignupCode(code: "");
        var before = SignupCheckSnapshot(item.UserId);
        using var response = await SignupCodeRequest(SignupCodeBody(item.User.EmailHash), accept: "application/json");
        await AssertSignupCode(response, "", json: true);
        Assert.That(SignupCheckSnapshot(item.UserId), Is.EqualTo(before));
    }
}
