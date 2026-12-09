using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcClientsHttpContractTests
{
    private static string NewOwner() => "create-owner-" + Guid.NewGuid().ToString("N");
    private static string Registration(string? type = "web", string? name = "Application", string?[]? uris = null) =>
        JsonSerializer.Serialize(new { clientType = type, displayName = name, redirectUris = uris ?? ["https://client.example/callback"] });
    private string SnapshotExcept(params string[] ids)
    { using var db = Database(); return JsonSerializer.Serialize(db.RegisteredClients.AsNoTracking().Where(c => !ids.Contains(c.ClientId)).OrderBy(c => c.ClientId).ToArray()); }
    private async Task<(RegisteredClient Row, string? Secret)> AssertCreated(HttpResponseMessage response, string owner, string type, string name, string?[] uris, DateTime before, string media = "application/json", string charset = "utf-8")
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset);
        Assert.That(response.Headers.Location, Is.Null);
        using var doc = JsonDocument.Parse(text); var dto = doc.RootElement;
        Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "clientId", "displayName", "clientType", "redirectUris", "createdAt", "clientSecret" }));
        var id = dto.GetProperty("clientId").GetString()!;
        Assert.That(id, Does.Match("^pc_[A-Za-z0-9_-]{24}$"));
        Assert.That(dto.GetProperty("displayName").GetString(), Is.EqualTo(name));
        Assert.That(dto.GetProperty("clientType").GetString(), Is.EqualTo(type));
        Assert.That(dto.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(uris));
        var secret = dto.GetProperty("clientSecret").GetString();
        if (type == "web") Assert.That(secret, Does.Match("^[A-Za-z0-9_-]{43}$")); else Assert.That(secret, Is.Null);
        var created = dto.GetProperty("createdAt").GetDateTime();
        Assert.That(created.Kind, Is.EqualTo(DateTimeKind.Utc)); Assert.That(created, Is.InRange(before, DateTime.UtcNow));
        using var db = Database(); var row = db.RegisteredClients.AsNoTracking().Single(c => c.ClientId == id);
        Assert.That(row.Id, Is.Not.EqualTo(Guid.Empty)); Assert.That(row.OwnerSubject, Is.EqualTo(owner));
        Assert.That(row.DisplayName, Is.EqualTo(name)); Assert.That(row.ClientType, Is.EqualTo(type)); Assert.That(row.RedirectUris, Is.EqualTo(uris));
        Assert.That(row.CreatedAt, Is.EqualTo(new DateTime(created.Ticks - created.Ticks % 10, DateTimeKind.Utc)));
        Assert.That(row.UpdatedAt, Is.EqualTo(row.CreatedAt));
        Assert.That(row.ClientSecretHash, Is.EqualTo(secret == null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant()));
        return (row, secret);
    }
    private async Task AssertRegistrationError(HttpResponseMessage response, string message)
    {
        if (!CallerAllowed) { await AssertForbidden(response); return; }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(doc.RootElement.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "errors" }));
        Assert.That(doc.RootElement.GetProperty("errors").GetString(), Is.EqualTo(message));
    }

    [TestCase("web")][TestCase("app")][TestCase("trim")][TestCase("padded-owner")]
    [Category("OidcClientsCreateHttp")]
    public async Task CreatePersistsOwnedRegistrationAndReturnsSecretOnlyOnce(string variant)
    {
        var owner = NewOwner(); if (variant == "padded-owner") owner = " " + owner + " ";
        var type = variant == "app" ? "app" : "web";
        Seed(NewOwner()); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        using var response = await Request(Token(Claims(owner, Caller)), "POST", body: Registration(variant == "trim" ? " WeB \t" : type, "  É😀 application  ", [null, "", "  ", " https://client.example/a ", "https://client.example/a", "HTTPS://client.example/a"]));
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var created = await AssertCreated(response, owner, type, "É😀 application", ["https://client.example/a", "HTTPS://client.example/a"], before);
        Assert.That(SnapshotExcept(created.Row.ClientId), Is.EqualTo(snapshot));
        var after = Snapshot(); using var list = await Request(Token(Claims(owner, Caller))); await AssertRows(list, [created.Row]); Assert.That(Snapshot(), Is.EqualTo(after));
    }

    [TestCase(19)][TestCase(20)] [Category("OidcClientsCreateHttp")]
    public async Task CreateEnforcesOwnerQuotaAfterValidation(int existing)
    {
        var owner = NewOwner(); Seed(owner, existing); Seed(NewOwner(), 21); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        using var response = await Request(Token(Claims(owner, Caller)), "POST", body: Registration());
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        if (existing == 20) { await AssertRegistrationError(response, "You can register at most 20 applications"); Assert.That(Snapshot(), Is.EqualTo(snapshot)); }
        else { var created = await AssertCreated(response, owner, "web", "Application", ["https://client.example/callback"], before); Assert.That(SnapshotExcept(created.Row.ClientId), Is.EqualTo(snapshot)); using var db = Database(); Assert.That(db.RegisteredClients.Count(c => c.OwnerSubject == owner), Is.EqualTo(20)); }
    }

    [Test] [Category("OidcClientsCreateHttp")]
    public async Task ReplayedCreateMakesDistinctRegistrationsAndSecrets()
    {
        var owner = NewOwner(); var snapshot = Snapshot(); var results = new List<(RegisteredClient Row, string? Secret)>();
        for (var i = 0; i < 2; i++)
        {
            var before = DateTime.UtcNow; using var response = await Request(Token(Claims(owner, Caller)), "POST", body: Registration());
            if (!CallerAllowed) await AssertForbidden(response); else results.Add(await AssertCreated(response, owner, "web", "Application", ["https://client.example/callback"], before));
        }
        Assert.That(SnapshotExcept(results.Select(r => r.Row.ClientId).ToArray()), Is.EqualTo(snapshot));
        if (CallerAllowed) { Assert.That(results.Select(r => r.Row.Id).Distinct().Count(), Is.EqualTo(2)); Assert.That(results.Select(r => r.Row.ClientId).Distinct().Count(), Is.EqualTo(2)); Assert.That(results.Select(r => r.Secret).Distinct().Count(), Is.EqualTo(2)); }
    }

    [Test] [Category("OidcClientsCreateHttp")]
    public async Task ConcurrentDistinctOwnersCreateWithoutCrossOwnerWrites()
    {
        var owners = Enumerable.Range(0, 3).Select(_ => NewOwner()).ToArray(); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        var responses = await Task.WhenAll(owners.Select(owner => Request(Token(Claims(owner, Caller)), "POST", body: Registration())));
        var ids = new List<string>();
        try { for (var i = 0; i < responses.Length; i++) { if (!CallerAllowed) await AssertForbidden(responses[i]); else ids.Add((await AssertCreated(responses[i], owners[i], "web", "Application", ["https://client.example/callback"], before)).Row.ClientId); } }
        finally { foreach (var response in responses) response.Dispose(); }
        Assert.That(ids.Distinct().Count(), Is.EqualTo(ids.Count)); Assert.That(SnapshotExcept(ids.ToArray()), Is.EqualTo(snapshot));
    }

    public static IEnumerable<object[]> RegistrationValidationCases()
    {
        foreach (var type in new string?[] { null, "", "  ", "native", "wéb" }) yield return [Registration(type), "Client type must be 'web' or 'app'"];
        foreach (var name in new string?[] { null, "", " \t\u0085 " }) yield return [Registration(name: name), "Name is required"];
        yield return [Registration(name: new string('n', 101)), "Name must be at most 100 characters"];
        yield return [Registration(name: string.Concat(Enumerable.Repeat("😀", 51))), "Name must be at most 100 characters"];
        yield return ["{}", "Client type must be 'web' or 'app'"];
        yield return ["{\"clientType\":\"web\",\"displayName\":\"Application\",\"redirectUris\":null}", "At least one redirect URI is required"];
        yield return [Registration(uris: []), "At least one redirect URI is required"];
        yield return [Registration(uris: [null, "", " \t\u0085"]), "At least one redirect URI is required"];
        yield return [Registration(uris: Enumerable.Range(0, 11).Select(i => "https://client.example/" + i).ToArray()), "At most 10 redirect URIs are allowed"];
        yield return [Registration(uris: ["https://client.example/" + new string('a', 2049 - "https://client.example/".Length)]), "Redirect URI is too long"];
        yield return [Registration(null, null, []), "Client type must be 'web' or 'app'"];
        yield return [Registration("app", null, []), "Name is required"];
        yield return [Registration(uris: Enumerable.Range(0, 11).Select(i => "relative" + i).ToArray()), "At most 10 redirect URIs are allowed"];
    }
    [TestCaseSource(nameof(RegistrationValidationCases))] [Category("OidcClientsCreateHttp")]
    public async Task RegistrationValidationIsOrderedAndDoesNotWrite(string body, string message)
    {
        var owner = NewOwner(); Seed(owner, 20); var snapshot = Snapshot();
        using var response = await Request(Token(Claims(owner, Caller)), "POST", body: body);
        await AssertRegistrationError(response, message); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("https://client.example/cb")][TestCase("HTTPS://CLIENT.EXAMPLE/cb")]
    [TestCase("http://localhost/cb")][TestCase("http://LOOPBACK/cb")]
    [TestCase("http://127.1/cb")][TestCase("http://127.2.3.4/cb")][TestCase("http://[::1]/cb")]
    [TestCase("http://[::ffff:127.0.0.1]/cb")]
    [TestCase("http://[::127.0.0.1]/cb")]
    [TestCase("https://例子.example/é")][TestCase("https://user:pass@client.example/cb?x=1")]
    [TestCase("https://ｌｏｃａｌｈｏｓｔ/cb")][TestCase("https://１２７.０.０.１/cb")]
    [Category("OidcClientsCreateHttp")]
    public async Task AllowedRedirectUriIsStoredWithoutCanonicalization(string uri)
    {
        var owner = NewOwner(); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        using var response = await Request(Token(Claims(owner, Caller)), "POST", body: Registration(uris: [" \t" + uri + " \u0085"]));
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertCreated(response, owner, "web", "Application", [uri], before);
        Assert.That(SnapshotExcept(result.Row.ClientId), Is.EqualTo(snapshot));
    }

    [TestCase("relative", "Redirect URI is not an absolute URL: ")]
    [TestCase("https:relative", "Redirect URI is not an absolute URL: ")]
    [TestCase("https:///client.example/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("https:////client.example/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("https://%65xample.com/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("https://example.com\\@evil.com/x", "Redirect URI is not an absolute URL: ")]
    [TestCase("https://exam\tple.com/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("https://exam\nple.com/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("https://client.example/#", "Redirect URI must not contain a fragment: ")]
    [TestCase("http://foreign.example/#part", "Redirect URI must not contain a fragment: ")]
    [TestCase("http://client.example/cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [TestCase("http://localhost./cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [TestCase("custom:callback", "Redirect URI must use https (http is allowed only for localhost): ")]
    [TestCase("http://[::2]/cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [TestCase("http://[::ffff:127.0.0.2]/cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [TestCase("http://ｌｏｃａｌｈｏｓｔ/cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [TestCase("http://１２７.０.０.１/cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [Category("OidcClientsCreateHttp")]
    public async Task DisallowedRedirectUriReturnsExactErrorWithoutWrites(string uri, string prefix)
    {
        var snapshot = Snapshot(); using var response = await Request(Token(Claims(NewOwner(), Caller)), "POST", body: Registration(uris: [uri]));
        await AssertRegistrationError(response, prefix + uri); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("name100")][TestCase("name50emoji")][TestCase("uri2048")][TestCase("ten-unique")]
    [Category("OidcClientsCreateHttp")]
    public async Task RegistrationAcceptsExactNormalizedLimits(string variant)
    {
        var name = variant == "name100" ? new string('n', 100) : variant == "name50emoji" ? string.Concat(Enumerable.Repeat("😀", 50)) : "Application";
        var uris = variant == "uri2048" ? ["https://client.example/" + new string('a', 2048 - "https://client.example/".Length)] : variant == "ten-unique" ? Enumerable.Range(0, 10).Select(i => "https://client.example/" + i).ToArray() : new[] { "https://client.example/cb" };
        var owner = NewOwner(); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        using var response = await Request(Token(Claims(owner, Caller)), "POST", body: Registration(" APP ", " " + name + " ", [.. uris, uris[0], null, " "]));
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertCreated(response, owner, "app", name, uris, before); Assert.That(SnapshotExcept(result.Row.ClientId), Is.EqualTo(snapshot));
    }

    private async Task<HttpResponseMessage> CreateRaw(string? token, string? body, string? contentType = "application/json", Encoding? encoding = null, string? accept = null, string? charset = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openidc/api/clients");
        request.Headers.Add("X-Correlation-Id", "clients-contract");
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (body != null) { request.Content = new ByteArrayContent((encoding ?? Encoding.UTF8).GetBytes(body)); if (contentType != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType); }
        var response = await client.SendAsync(request); PublicHttpContractTests.AssertCorrelation(response, "echo", "clients-contract"); return response;
    }
    private static async Task AssertCreateBindingProblem(HttpResponseMessage response, int status, string[]? keys = null, string? exactMessage = null)
    {
        var text = await response.Content.ReadAsStringAsync(); Assert.That((int)response.StatusCode, Is.EqualTo(status), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var doc = JsonDocument.Parse(text); var root = doc.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(keys == null ? new[] { "type", "title", "status", "traceId" } : new[] { "type", "title", "status", "traceId", "errors" }));
        Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(status));
        Assert.That(root.GetProperty("title").GetString(), Is.EqualTo(status == 415 ? "Unsupported Media Type" : "One or more validation errors occurred."));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5." + (status == 415 ? "16" : "1")));
        Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Empty);
        if (keys != null)
        {
            var errors = root.GetProperty("errors"); Assert.That(errors.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(keys));
            foreach (var key in keys) { var messages = errors.GetProperty(key).EnumerateArray().Select(v => v.GetString()).ToArray(); Assert.That(messages, Has.Length.EqualTo(1)); Assert.That(messages[0], Is.Not.Null.And.Not.Empty); if (exactMessage != null) Assert.That(messages[0], Is.EqualTo(exactMessage)); }
        }
    }

    [TestCase("", "")][TestCase("null", "")]
    [TestCase("{", "$")][TestCase("[]", "$")]
    [TestCase("{\"clientType\":1}", "$.clientType")]
    [TestCase("{\"displayName\":false}", "$.displayName")]
    [TestCase("{\"redirectUris\":\"https://client.example\"}", "$.redirectUris")]
    [TestCase("{\"redirectUris\":[1]}", "$.redirectUris[0]")]
    [TestCase("{\"clientType\":1,\"clientType\":\"web\"}", "$.clientType")]
    [Category("OidcClientsCreateHttp")]
    public async Task CreateBodyBindingFailsBeforeCallerPolicy(string body, string key)
    {
        var snapshot = Snapshot();
        // A valid but untrusted bearer proves MVC binding occurs before the action's caller allowlist.
        using var response = await CreateRaw(Token(Claims(NewOwner(), "foreign")), body);
        await AssertCreateBindingProblem(response, 400, [key], body is "" or "null" ? "A non-empty request body is required." : null);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase(null, null)][TestCase("text/plain", "{}")][TestCase("application/json; charset=unsupported", "{}")]
    [Category("OidcClientsCreateHttp")]
    public async Task UnsupportedCreateBodyIsRejectedWithoutWrites(string? contentType, string? body)
    {
        var snapshot = Snapshot(); using var response = await CreateRaw(Token(Claims(NewOwner(), Caller)), body, contentType);
        await AssertCreateBindingProblem(response, 415); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("missing-auth")][TestCase("malformed-auth")][TestCase("untrusted")][TestCase("missing-owner")]
    [Category("OidcClientsCreateHttp")]
    public async Task CreateAuthorizationPrecedenceDoesNotWrite(string variant)
    {
        var snapshot = Snapshot(); var token = variant == "missing-auth" ? null : variant == "malformed-auth" ? "bad" : Token(Claims(variant == "missing-owner" ? null : NewOwner(), variant == "untrusted" ? "foreign" : Caller));
        using var response = await CreateRaw(token, variant is "missing-auth" or "malformed-auth" ? "{" : Registration());
        if (variant is "missing-auth" or "malformed-auth")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized)); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(response.Headers.WwwAuthenticate.Single().ToString(), Is.EqualTo(variant == "missing-auth" ? "Bearer" : "Bearer error=\"invalid_token\""));
        }
        else if (variant == "untrusted" || !CallerAllowed) await AssertForbidden(response); else await AssertProblem(response, 401);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("application/json")][TestCase("text/json")][TestCase("application/vnd.contract+json")][TestCase("application/json; charset=utf-16")]
    [Category("OidcClientsCreateHttp")]
    public async Task CreateSupportedJsonMediaTypesUseRealFormatter(string contentType)
    {
        var owner = NewOwner(); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        using var response = await CreateRaw(Token(Claims(owner, Caller)), Registration("app"), contentType, contentType.Contains("utf-16") ? Encoding.Unicode : Encoding.UTF8);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertCreated(response, owner, "app", "Application", ["https://client.example/callback"], before); Assert.That(SnapshotExcept(result.Row.ClientId), Is.EqualTo(snapshot));
    }

    [TestCase("text/json", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    [Category("OidcClientsCreateHttp")]
    public async Task CreateResponseNegotiationPreservesDto(string accept, string charset)
    {
        var owner = NewOwner(); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        using var response = await CreateRaw(Token(Claims(owner, Caller)), Registration("app"), accept: accept, charset: charset);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertCreated(response, owner, "app", "Application", ["https://client.example/callback"], before, accept == "text/json" ? "text/json" : "application/json", charset);
        Assert.That(SnapshotExcept(result.Row.ClientId), Is.EqualTo(snapshot));
    }

    [TestCase("case")][TestCase("duplicate")][TestCase("unknown")][Category("OidcClientsCreateHttp")]
    public async Task CreateUsesCaseInsensitiveLastValidFieldsAndIgnoresUnboundIdentity(string variant)
    {
        var owner = NewOwner(); var snapshot = Snapshot(); var before = DateTime.UtcNow;
        var body = variant switch
        {
            "case" => "{\"CLIENTTYPE\":\"app\",\"DISPLAYNAME\":\"Application\",\"REDIRECTURIS\":[\"https://client.example/callback\"]}",
            "duplicate" => "{\"clientType\":\"web\",\"ClientType\":\"app\",\"displayName\":null,\"displayName\":\"Application\",\"redirectUris\":[],\"redirectUris\":[\"https://client.example/callback\"]}",
            _ => Registration("app")[..^1] + ",\"ownerSubject\":\"attacker\",\"clientId\":\"chosen\",\"clientSecretHash\":\"chosen\",\"unknown\":{\"number\":1e400}}"
        };
        using var response = await CreateRaw(Token(Claims(owner, Caller)), body);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertCreated(response, owner, "app", "Application", ["https://client.example/callback"], before); Assert.That(SnapshotExcept(result.Row.ClientId), Is.EqualTo(snapshot));
    }

    [Test] [Category("OidcClientsCreateHttp")]
    public async Task LastNullClientTypeReachesServiceValidation()
    {
        var snapshot = Snapshot(); using var response = await CreateRaw(Token(Claims(NewOwner(), Caller)), "{\"clientType\":\"app\",\"clientType\":null}");
        await AssertRegistrationError(response, "Client type must be 'web' or 'app'"); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }
}
