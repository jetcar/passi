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
    private UserInvitationDb SeedSignupCheck(int? tries = 0, bool confirmed = false, bool? deletion = null)
    {
        using var db = Database();
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = run + ":signup-check-a:" + Guid.NewGuid().ToString("N") };
        var invitation = new UserInvitationDb { User = user, Code = "Code-a42", TryCount = tries, IsConfirmed = confirmed, Delete = deletion };
        db.Invitations.Add(invitation);
        db.SaveChanges();
        return invitation;
    }

    private string SignupCheckSnapshot(long userId)
    {
        using var db = Database();
        return JsonSerializer.Serialize(new
        {
            User = db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Id, u.Guid, u.EmailHash, u.DeviceId, u.CreationTime, u.ModifiedTime, u.ModifiedById }).Single(),
            Invitations = db.Invitations.AsNoTracking().Where(i => i.UserId == userId).OrderBy(i => i.Id).Select(i => new
                { i.Id, i.UserId, i.Code, i.TryCount, i.Delete, i.IsConfirmed, i.CreationTime, i.ModifiedTime, i.ModifiedById }).ToArray()
        });
    }

    private async Task<HttpResponseMessage> SignupCheckRequest(string json, string media = "application/json", string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/passiapi/api/SignUp/check");
        request.Content = new StringContent(json, Encoding.UTF8);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(media);
        request.Headers.Add("X-Correlation-Id", "signup-check-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "signup-check-contract");
        return response;
    }

    private static async Task AssertSignupCheck(HttpResponseMessage response, bool success)
    {
        if (success) await AssertTokenUpdated(response);
        else await AssertCertificateUpdateError(response, 400, "Code not found");
    }

    [TestCase(0, false, null, true)]
    [TestCase(9, false, false, true)]
    [TestCase(-1, false, true, true)]
    [TestCase(10, false, null, false)]
    [TestCase(11, false, null, false)]
    [TestCase(null, false, null, false)]
    [TestCase(0, true, null, false)]
    [TestCase(0, false, true, true)]
    [TestCase(int.MinValue, false, null, true)]
    [TestCase(int.MaxValue, false, null, false)]
    public async Task SignupCheckInvitationEligibility(int? tries, bool confirmed, bool? deletion, bool success)
    {
        var invitation = SeedSignupCheck(tries, confirmed, deletion);
        var before = SignupCheckSnapshot(invitation.UserId);
        using var response = await SignupCheckRequest(JsonSerializer.Serialize(new { username = invitation.User.EmailHash, code = invitation.Code }));
        await AssertSignupCheck(response, success);
        Assert.That(SignupCheckSnapshot(invitation.UserId), Is.EqualTo(before));
    }

    [TestCase("trim-user", true)]
    [TestCase("unicode-trim-user", true)]
    [TestCase("case-user", false)]
    [TestCase("case-code", false)]
    [TestCase("padded-code", false)]
    [TestCase("unknown-user", false)]
    [TestCase("unknown-code", false)]
    [TestCase("old-invitation", true)]
    public async Task SignupCheckExactCodeAndTrimmedUsername(string variant, bool success)
    {
        var invitation = SeedSignupCheck();
        var username = invitation.User.EmailHash;
        var code = invitation.Code;
        if (variant == "trim-user") username = " \t" + username + "\r\n";
        if (variant == "unicode-trim-user") username = "\u0085" + username + "\u00a0";
        if (variant == "case-user") username = username.ToUpperInvariant();
        if (variant == "case-code") code = code.ToUpperInvariant();
        if (variant == "padded-code") code = " " + code + " ";
        if (variant == "unknown-user") username += "unknown";
        if (variant == "unknown-code") code = "unknown";
        if (variant == "old-invitation")
        {
            using var db = Database();
            db.Invitations.Single(i => i.Id == invitation.Id).CreationTime = Instant.FromUtc(2000, 1, 1, 0, 0);
            db.SaveChanges();
        }
        var before = SignupCheckSnapshot(invitation.UserId);
        using var response = await SignupCheckRequest(JsonSerializer.Serialize(new { username, code }));
        await AssertSignupCheck(response, success);
        Assert.That(SignupCheckSnapshot(invitation.UserId), Is.EqualTo(before));
    }

    [TestCase(10, 0, false)]
    [TestCase(0, 10, true)]
    public async Task SignupCheckFirstMatchingInvitationDeterminesEligibility(int firstTries, int laterTries, bool success)
    {
        var first = SeedSignupCheck(firstTries);
        using (var db = Database())
        {
            db.Invitations.Add(new UserInvitationDb { UserId = first.UserId, Code = first.Code, TryCount = laterTries });
            db.SaveChanges();
        }
        var before = SignupCheckSnapshot(first.UserId);
        using var response = await SignupCheckRequest(JsonSerializer.Serialize(new { username = first.User.EmailHash, code = first.Code }));
        await AssertSignupCheck(response, success);
        Assert.That(SignupCheckSnapshot(first.UserId), Is.EqualTo(before));
    }

    [TestCase("missing")]
    [TestCase("null")]
    [TestCase("empty")]
    [TestCase("space")]
    public async Task SignupCheckRequiredFields(string variant)
    {
        var fields = new[] { "Username", "Code" };
        var json = variant == "missing" ? "{}" : JsonSerializer.Serialize(fields.ToDictionary(f => f, _ => variant == "null" ? null : variant == "empty" ? "" : " \t"));
        using var response = await SignupCheckRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
        Assert.That(root.GetProperty("title").GetString(), Is.EqualTo("One or more validation errors occurred."));
        Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(400));
        Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        Assert.That(root.GetProperty("errors").EnumerateObject().Select(p => p.Name), Is.EquivalentTo(fields));
        foreach (var field in fields) Assert.That(root.GetProperty("errors").GetProperty(field).EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "The " + field + " field is required." }));
    }

    [TestCase("", "")]
    [TestCase("null", "")]
    [TestCase("{", "$")]
    [TestCase("{\"username\":123}", "$.username")]
    [TestCase("{\"code\":[]}", "$.code")]
    [TestCase("{\"code\":false,\"Code\":\"valid\"}", "$.code")]
    public async Task SignupCheckInvalidBinding(string json, string key)
    {
        using var response = await SignupCheckRequest(json);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 400, key);
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("DELETE")]
    public async Task SignupCheckOnlyAllowsPost(string method)
    {
        using var response = await Request("/passiapi/api/SignUp/check", new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("text/plain")]
    [TestCase("application/json; charset=unsupported")]
    public async Task SignupCheckUnsupportedMedia(string media)
    {
        using var response = await SignupCheckRequest("{}", media);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertSyncProblem(await response.Content.ReadAsStringAsync(), 415);
    }

    [TestCase("application/json", true)]
    [TestCase("text/plain", true)]
    [TestCase("text/json", false)]
    [TestCase("application/xml", false)]
    public async Task SignupCheckResponseIgnoresAccept(string accept, bool success)
    {
        var invitation = SeedSignupCheck(success ? 0 : 10);
        using var response = await SignupCheckRequest(JsonSerializer.Serialize(new { username = invitation.User.EmailHash, code = invitation.Code }), accept: accept);
        await AssertSignupCheck(response, success);
    }

    [Test]
    public async Task SignupCheckCaseInsensitiveDuplicateLastBinding()
    {
        var invitation = SeedSignupCheck();
        var json = "{\"USERNAME\":" + JsonSerializer.Serialize(invitation.User.EmailHash) + ",\"code\":\"wrong\",\"Code\":" + JsonSerializer.Serialize(invitation.Code) + ",\"ignored\":true}";
        using var response = await SignupCheckRequest(json, "application/vendor+json");
        await AssertSignupCheck(response, true);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SignupCheckStoredWhitespaceCodeRequiresExactMatch(bool exact)
    {
        var invitation = SeedSignupCheck();
        var stored = " " + invitation.Code + " ";
        using (var db = Database())
        {
            db.Invitations.Single(i => i.Id == invitation.Id).Code = stored;
            db.SaveChanges();
        }
        var before = SignupCheckSnapshot(invitation.UserId);
        using var response = await SignupCheckRequest(JsonSerializer.Serialize(new
            { username = " \t" + invitation.User.EmailHash + " ", code = exact ? stored : invitation.Code }));
        await AssertSignupCheck(response, exact);
        Assert.That(SignupCheckSnapshot(invitation.UserId), Is.EqualTo(before));
    }
}
