using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcClientsHttpContractTests
{
    private static string UpdateBody(string? name = "Updated application", string?[]? uris = null) =>
        JsonSerializer.Serialize(new { displayName = name, redirectUris = uris ?? ["https://client.example/updated"] });
    private async Task<HttpResponseMessage> UpdateRaw(string? token, string id, string? body, string? contentType = "application/json", string? accept = null, string? charset = null, string? path = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path ?? "/openidc/api/clients/" + Uri.EscapeDataString(id));
        request.Headers.Add("X-Correlation-Id", "clients-contract");
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (body != null) { request.Content = new ByteArrayContent((contentType?.Contains("utf-16") == true ? Encoding.Unicode : Encoding.UTF8).GetBytes(body)); if (contentType != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType); }
        var response = await client.SendAsync(request); PublicHttpContractTests.AssertCorrelation(response, "echo", "clients-contract"); return response;
    }
    private static async Task AssertUpdateNotFound(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); var root = doc.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.5"));
        Assert.That(root.GetProperty("title").GetString(), Is.EqualTo("Not Found")); Assert.That(root.GetProperty("status").GetInt32(), Is.EqualTo(404));
        Assert.That(root.GetProperty("traceId").GetString(), Is.Not.Empty);
    }
    private async Task<RegisteredClient> AssertUpdated(HttpResponseMessage response, RegisteredClient original, string name, string?[] uris, DateTime before, string media = "application/json", string charset = "utf-8")
    {
        var text = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        using var doc = JsonDocument.Parse(text); var dto = doc.RootElement;
        Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "clientId", "displayName", "clientType", "redirectUris", "createdAt", "clientSecret" }));
        Assert.That(dto.GetProperty("clientId").GetString(), Is.EqualTo(original.ClientId)); Assert.That(dto.GetProperty("clientType").GetString(), Is.EqualTo(original.ClientType));
        Assert.That(dto.GetProperty("displayName").GetString(), Is.EqualTo(name)); Assert.That(dto.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(uris));
        Assert.That(dto.GetProperty("createdAt").GetString(), Is.EqualTo(JsonSerializer.Serialize(original.CreatedAt).Trim('"'))); Assert.That(dto.GetProperty("clientSecret").ValueKind, Is.EqualTo(JsonValueKind.Null));
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset);
        using var db = Database(); var row = db.RegisteredClients.AsNoTracking().Single(c => c.Id == original.Id);
        Assert.That(row.ClientId, Is.EqualTo(original.ClientId)); Assert.That(row.ClientSecretHash, Is.EqualTo(original.ClientSecretHash));
        Assert.That(row.OwnerSubject, Is.EqualTo(original.OwnerSubject)); Assert.That(row.ClientType, Is.EqualTo(original.ClientType)); Assert.That(row.CreatedAt, Is.EqualTo(original.CreatedAt));
        Assert.That(row.DisplayName, Is.EqualTo(name)); Assert.That(row.RedirectUris, Is.EqualTo(uris));
        var earliest = new DateTime(before.Ticks - before.Ticks % 10, DateTimeKind.Utc);
        Assert.That(row.UpdatedAt, Is.InRange(earliest, DateTime.UtcNow));
        return row;
    }

    [TestCase("web")][TestCase("app")][TestCase("padded-owner")][TestCase("over-quota")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateOnlyChangesMutableFieldsAndModificationTime(string variant)
    {
        var owner = NewOwner(); if (variant == "padded-owner") owner = " " + owner + " ";
        var rows = Seed(owner, variant == "over-quota" ? 21 : 2);
        var original = rows.Single(c => c.ClientType == (variant == "app" ? "app" : "web"));
        var stable = SnapshotExcept(original.ClientId); var all = Snapshot(); var before = DateTime.UtcNow;
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId,
            UpdateBody(" \tÉ😀 updated \u0085", [null, "", " https://client.example/new ", "https://client.example/new", "HTTPS://client.example/new"]));
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(all)); return; }
        var updated = await AssertUpdated(response, original, "É😀 updated", ["https://client.example/new", "HTTPS://client.example/new"], before);
        Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
        using var list = await Request(Token(Claims(owner, Caller)));
        await AssertRows(list, rows.Select(c => c.Id == updated.Id ? updated : c).ToArray());
    }

    [Test] [Category("OidcClientsUpdateHttp")]
    public async Task IdenticalUpdateStillRefreshesModificationTime()
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var stable = SnapshotExcept(original.ClientId); var all = Snapshot();
        for (var i = 0; i < 2; i++)
        {
            var before = DateTime.UtcNow; using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody("same", ["https://client.example/same"]));
            if (!CallerAllowed) await AssertForbidden(response);
            else original = await AssertUpdated(response, original, "same", ["https://client.example/same"], before);
        }
        Assert.That(CallerAllowed ? SnapshotExcept(original.ClientId) : Snapshot(), Is.EqualTo(CallerAllowed ? stable : all));
    }

    [TestCase("foreign")][TestCase("missing")][TestCase("case-id")][TestCase("case-owner")][TestCase("whitespace-id")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateDoesNotRevealUnownedOrUnknownClientEvenWithInvalidFields(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        var requestedOwner = variant == "foreign" ? NewOwner() : variant == "case-owner" ? owner.ToUpperInvariant() : owner;
        var id = variant == "missing" ? "pc_missing_" + Guid.NewGuid().ToString("N") : variant == "case-id" ? original.ClientId.ToUpperInvariant() : variant == "whitespace-id" ? " \t " : original.ClientId;
        var snapshot = Snapshot(); using var response = await UpdateRaw(Token(Claims(requestedOwner, Caller)), id, "{}");
        if (!CallerAllowed) await AssertForbidden(response); else await AssertUpdateNotFound(response);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("name")][TestCase("name-length")][TestCase("empty-uris")][TestCase("uri-count")][TestCase("uri-length")][TestCase("relative")][TestCase("fragment")][TestCase("http")]
    [Category("OidcClientsUpdateHttp")]
    public async Task OwnedUpdateValidationIsOrderedAndAtomic(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        var (body, error) = variant switch
        {
            "name" => ("{}", "Name is required"),
            "name-length" => (UpdateBody(new string('n', 101), []), "Name must be at most 100 characters"),
            "empty-uris" => (UpdateBody(uris: [null, "", " \t"]), "At least one redirect URI is required"),
            "uri-count" => (UpdateBody(uris: Enumerable.Range(0, 11).Select(i => "bad" + i).ToArray()), "At most 10 redirect URIs are allowed"),
            "uri-length" => (UpdateBody(uris: [new string('a', 2049)]), "Redirect URI is too long"),
            "relative" => (UpdateBody(uris: ["relative"]), "Redirect URI is not an absolute URL: relative"),
            "fragment" => (UpdateBody(uris: ["http://foreign.example/#"]), "Redirect URI must not contain a fragment: http://foreign.example/#"),
            _ => (UpdateBody(uris: ["http://foreign.example/cb"]), "Redirect URI must use https (http is allowed only for localhost): http://foreign.example/cb")
        };
        var snapshot = Snapshot(); using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, body);
        await AssertRegistrationError(response, error); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("", "")][TestCase("null", "")][TestCase("{", "$")][TestCase("[]", "$")]
    [TestCase("{\"displayName\":1}", "$.displayName")][TestCase("{\"redirectUris\":false}", "$.redirectUris")][TestCase("{\"redirectUris\":[1]}", "$.redirectUris[0]")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateBindingPrecedesCallerAndOwnership(string body, string key)
    {
        var snapshot = Snapshot(); using var response = await UpdateRaw(Token(Claims(NewOwner(), "foreign")), "pc_missing", body);
        await AssertCreateBindingProblem(response, 400, [key], body is "" or "null" ? "A non-empty request body is required." : null);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("missing-auth")][TestCase("malformed-auth")][TestCase("untrusted")][TestCase("missing-owner")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateAuthorizationPrecedenceDoesNotWrite(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot();
        var token = variant == "missing-auth" ? null : variant == "malformed-auth" ? "bad" : Token(Claims(variant == "missing-owner" ? null : owner, variant == "untrusted" ? "foreign" : Caller));
        using var response = await UpdateRaw(token, original.ClientId, variant is "missing-auth" or "malformed-auth" ? "{" : UpdateBody());
        if (variant is "missing-auth" or "malformed-auth")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized)); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(response.Headers.WwwAuthenticate.Single().ToString(), Is.EqualTo(variant == "missing-auth" ? "Bearer" : "Bearer error=\"invalid_token\""));
        }
        else if (variant == "untrusted" || !CallerAllowed) await AssertForbidden(response); else await AssertProblem(response, 401);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("text/json", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateResponseNegotiationPreservesDto(string accept, string charset)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody(), accept: accept, charset: charset);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertUpdated(response, original, "Updated application", ["https://client.example/updated"], before, accept == "text/json" ? "text/json" : "application/json", charset);
        Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [Test] [Category("OidcClientsUpdateHttp")]
    public async Task UpdateIgnoresUnboundImmutableFieldsAndUsesLastValidMutableValue()
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        var body = "{\"displayName\":null,\"DISPLAYNAME\":\"Updated application\",\"redirectUris\":[],\"REDIRECTURIS\":[\"https://client.example/updated\"],\"clientId\":\"chosen\",\"clientType\":\"app\",\"ownerSubject\":\"foreign\",\"clientSecretHash\":\"chosen\",\"createdAt\":\"2099-01-01\"}";
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, body);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertUpdated(response, original, "Updated application", ["https://client.example/updated"], before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [TestCase(null, null)][TestCase("text/plain", "{}")][TestCase("application/json; charset=unsupported", "{}")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UnsupportedUpdateMediaDoesNotWrite(string? contentType, string? body)
    {
        var snapshot = Snapshot(); using var response = await UpdateRaw(Token(Claims(NewOwner(), Caller)), "pc_missing", body, contentType);
        await AssertCreateBindingProblem(response, 415); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("text/json")][TestCase("application/vnd.contract+json")][TestCase("application/json; charset=utf-16")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateSupportedInputMediaUsesRealFormatter(string contentType)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody(), contentType);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertUpdated(response, original, "Updated application", ["https://client.example/updated"], before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [Test] [Category("OidcClientsUpdateHttp")]
    public async Task ConcurrentDistinctOwnedUpdatesPreserveOtherRecords()
    {
        var originals = new[] { Seed(NewOwner(), 1).Single(), Seed(NewOwner(), 1).Single() };
        var snapshot = Snapshot(); var stable = SnapshotExcept(originals.Select(c => c.ClientId).ToArray()); var before = DateTime.UtcNow;
        var responses = await Task.WhenAll(originals.Select(row => UpdateRaw(Token(Claims(row.OwnerSubject, Caller)), row.ClientId, UpdateBody(row.OwnerSubject))));
        try { for (var i = 0; i < originals.Length; i++) { if (!CallerAllowed) await AssertForbidden(responses[i]); else await AssertUpdated(responses[i], originals[i], originals[i].OwnerSubject, ["https://client.example/updated"], before); } }
        finally { foreach (var response in responses) response.Dispose(); }
        Assert.That(CallerAllowed ? SnapshotExcept(originals.Select(c => c.ClientId).ToArray()) : Snapshot(), Is.EqualTo(CallerAllowed ? stable : snapshot));
    }

    [TestCase("name50emoji")][TestCase("uri2048")][TestCase("ten-unique")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateAcceptsExactNormalizedLimits(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        var name = variant == "name50emoji" ? string.Concat(Enumerable.Repeat("😀", 50)) : "Updated application";
        var uris = variant == "uri2048" ? ["https://client.example/" + new string('a', 2048 - "https://client.example/".Length)] : variant == "ten-unique" ? Enumerable.Range(0, 10).Select(i => "https://client.example/" + i).ToArray() : new[] { "https://client.example/updated" };
        var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody(" " + name + " ", [.. uris, uris[0], null, " "]));
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertUpdated(response, original, name, uris, before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [TestCase("GET")][TestCase("PATCH")][TestCase("POST")][Category("OidcClientsUpdateHttp")]
    public async Task UnsupportedUpdateRouteMethodsNeverWrite(string method)
    {
        var original = Seed(NewOwner(), 1).Single(); var snapshot = Snapshot();
        using var response = await Request(null, method, "/openidc/api/clients/" + original.ClientId);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed)); Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "PUT", "DELETE" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("uppercase")][TestCase("trailing")][TestCase("encoded-unreserved")][TestCase("literal-percent")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateRouteBindsDecodedIdentifierAndIgnoresUnboundType(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        if (variant == "literal-percent")
        {
            original.ClientId = "contract_%_" + Guid.NewGuid().ToString("N");
            using var db = Database(); db.RegisteredClients.Single(c => c.Id == original.Id).ClientId = original.ClientId; db.SaveChanges();
        }
        var path = variant switch
        {
            "uppercase" => "/openidc/API/CLIENTS/" + original.ClientId,
            "trailing" => "/openidc/api/clients/" + original.ClientId + "/",
            "encoded-unreserved" => "/openidc/api/clients/%63" + original.ClientId[1..],
            _ => "/openidc/api/clients/" + Uri.EscapeDataString(original.ClientId)
        };
        var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        var body = UpdateBody()[..^1] + ",\"clientType\":123,\"clientId\":{},\"ownerSubject\":[],\"clientSecretHash\":false}";
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, body, path: path + "?clientId=foreign&ownerSubject=foreign");
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertUpdated(response, original, "Updated application", ["https://client.example/updated"], before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [TestCase("http://[::ffff:127.0.0.1]/cb")][TestCase("http://127.1/cb")][TestCase("https://ｌｏｃａｌｈｏｓｔ/cb")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateUsesSharedUriValidationAndPreservesRawAllowedUri(string uri)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody(uris: [" " + uri + " "]));
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertUpdated(response, original, "Updated application", [uri], before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [TestCase("https:///client.example/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("https://%65xample.com/cb", "Redirect URI is not an absolute URL: ")]
    [TestCase("http://ｌｏｃａｌｈｏｓｔ/cb", "Redirect URI must use https (http is allowed only for localhost): ")]
    [Category("OidcClientsUpdateHttp")]
    public async Task UpdateRejectsSharedUriEdgeCasesWithoutMutation(string uri, string prefix)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot();
        using var response = await UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody(uris: [uri]));
        await AssertRegistrationError(response, prefix + uri); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }
}
