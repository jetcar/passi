using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using OpenIDC.Models;
using OpenIDC.Services;

namespace BackendContractTests;

public sealed partial class OidcClientsHttpContractTests
{
    private async Task<HttpResponseMessage> RotateRaw(string? token, string id, string? body = null, string? contentType = null, string? accept = null, string? charset = null, string? path = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path ?? "/openidc/api/clients/" + Uri.EscapeDataString(id) + "/secret");
        request.Headers.Add("X-Correlation-Id", "clients-contract");
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (body != null) { request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)); if (contentType != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType); }
        var response = await client.SendAsync(request); PublicHttpContractTests.AssertCorrelation(response, "echo", "clients-contract"); return response;
    }
    private async Task<(RegisteredClient Row, string Secret)> AssertRotated(HttpResponseMessage response, RegisteredClient original, DateTime before, string media = "application/json", string charset = "utf-8")
    {
        var text = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        Assert.That(response.Headers.Location, Is.Null);
        using var doc = JsonDocument.Parse(text); var dto = doc.RootElement;
        Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "clientId", "displayName", "clientType", "redirectUris", "createdAt", "clientSecret" }));
        Assert.That(dto.GetProperty("clientId").GetString(), Is.EqualTo(original.ClientId)); Assert.That(dto.GetProperty("clientType").GetString(), Is.EqualTo(original.ClientType));
        Assert.That(dto.GetProperty("displayName").GetString(), Is.EqualTo(original.DisplayName)); Assert.That(dto.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(original.RedirectUris));
        Assert.That(dto.GetProperty("createdAt").GetString(), Is.EqualTo(JsonSerializer.Serialize(original.CreatedAt).Trim('"')));
        var secret = dto.GetProperty("clientSecret").GetString()!; Assert.That(secret, Does.Match("^[A-Za-z0-9_-]{43}$"));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset);
        using var db = Database(); var row = db.RegisteredClients.AsNoTracking().Single(c => c.Id == original.Id);
        Assert.That(row.ClientId, Is.EqualTo(original.ClientId)); Assert.That(row.ClientSecretHash, Is.EqualTo(hash).And.Not.EqualTo(original.ClientSecretHash));
        Assert.That(row.OwnerSubject, Is.EqualTo(original.OwnerSubject)); Assert.That(row.ClientType, Is.EqualTo(original.ClientType)); Assert.That(row.CreatedAt, Is.EqualTo(original.CreatedAt));
        Assert.That(row.DisplayName, Is.EqualTo(original.DisplayName)); Assert.That(row.RedirectUris, Is.EqualTo(original.RedirectUris));
        Assert.That(row.UpdatedAt, Is.InRange(new DateTime(before.Ticks - before.Ticks % 10, DateTimeKind.Utc), DateTime.UtcNow));
        return (row, secret);
    }

    [TestCase("normal")][TestCase("padded-owner")][TestCase("missing-hash")][TestCase("invalid-hash")][TestCase("historical-fields")]
    [Category("OidcClientsRotateHttp")]
    public async Task RotateReplacesOnlySecretHashAndModificationTime(string variant)
    {
        var owner = NewOwner(); if (variant == "padded-owner") owner = " " + owner + " ";
        var original = Seed(owner, 1).Single(); Seed(NewOwner());
        if (variant is "missing-hash" or "invalid-hash" or "historical-fields")
        {
            using var db = Database(); var tracked = db.RegisteredClients.Single(c => c.Id == original.Id);
            if (variant != "historical-fields") tracked.ClientSecretHash = variant == "missing-hash" ? null! : "not-a-hash";
            else { tracked.DisplayName = " "; tracked.RedirectUris = [null!, "not-a-url", "", "not-a-url"]; }
            db.SaveChanges(); original = tracked;
        }
        var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertRotated(response, original, before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
        var after = Snapshot(); using var list = await Request(Token(Claims(owner, Caller))); await AssertRows(list, [result.Row]); Assert.That(Snapshot(), Is.EqualTo(after));
    }

    [Test] [Category("OidcClientsRotateHttp")]
    public async Task RepeatedRotationProducesDistinctSecretsAndNewestHash()
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var stable = SnapshotExcept(original.ClientId); var all = Snapshot(); var secrets = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var before = DateTime.UtcNow; using var response = await RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
            if (!CallerAllowed) await AssertForbidden(response);
            else { var result = await AssertRotated(response, original, before); original = result.Row; secrets.Add(result.Secret); }
        }
        Assert.That(CallerAllowed ? SnapshotExcept(original.ClientId) : Snapshot(), Is.EqualTo(CallerAllowed ? stable : all));
        Assert.That(secrets.Distinct().Count(), Is.EqualTo(secrets.Count));
        if (CallerAllowed)
        {
            Assert.That(secrets, Has.Count.EqualTo(3));
            Assert.That(original.ClientSecretHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secrets[^1]))).ToLowerInvariant()));
            foreach (var old in secrets.Take(2)) Assert.That(original.ClientSecretHash, Is.Not.EqualTo(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(old))).ToLowerInvariant()));
        }
    }

    [TestCase("app")][TestCase("WEB")][TestCase("legacy")][TestCase("")]
    [Category("OidcClientsRotateHttp")]
    public async Task RotationRequiresExactStoredWebType(string type)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        using (var db = Database()) { db.RegisteredClients.Single(c => c.Id == original.Id).ClientType = type; db.SaveChanges(); }
        var snapshot = Snapshot(); using var response = await RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
        await AssertRegistrationError(response, "Only website clients have a secret"); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("foreign")][TestCase("missing")][TestCase("case-id")][TestCase("case-owner")][TestCase("whitespace-id")]
    [Category("OidcClientsRotateHttp")]
    public async Task RotationDoesNotRevealUnownedOrUnknownClient(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner).Single(c => c.ClientType == "app");
        var requestedOwner = variant == "foreign" ? NewOwner() : variant == "case-owner" ? owner.ToUpperInvariant() : owner;
        var id = variant == "missing" ? "pc_missing_" + Guid.NewGuid().ToString("N") : variant == "case-id" ? original.ClientId.ToUpperInvariant() : variant == "whitespace-id" ? " \t " : original.ClientId;
        var snapshot = Snapshot(); using var response = await RotateRaw(Token(Claims(requestedOwner, Caller)), id, "{", "application/json");
        if (!CallerAllowed) await AssertForbidden(response); else await AssertUpdateNotFound(response);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("missing-auth")][TestCase("malformed-auth")][TestCase("untrusted")][TestCase("missing-owner")][TestCase("blank-owner")]
    [Category("OidcClientsRotateHttp")]
    public async Task RotationAuthorizationPrecedenceDoesNotWrite(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot();
        var token = variant == "missing-auth" ? null : variant == "malformed-auth" ? "bad" : Token(Claims(variant == "missing-owner" ? null : variant == "blank-owner" ? " \u0085 " : owner, variant == "untrusted" ? "foreign" : Caller));
        using var response = await RotateRaw(token, original.ClientId, "{", "application/json");
        if (variant is "missing-auth" or "malformed-auth")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized)); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(response.Headers.WwwAuthenticate.Single().ToString(), Is.EqualTo(variant == "missing-auth" ? "Bearer" : "Bearer error=\"invalid_token\""));
        }
        else if (variant == "untrusted" || !CallerAllowed) await AssertForbidden(response); else await AssertProblem(response, 401);
        Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("{", "application/json")][TestCase("ignored", "text/plain")][TestCase("{}", "application/json; charset=unsupported")][TestCase("", null)]
    [Category("OidcClientsRotateHttp")]
    public async Task RotationIgnoresUnboundBodyAndContentType(string body, string? contentType)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await RotateRaw(Token(Claims(owner, Caller)), original.ClientId, body, contentType);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertRotated(response, original, before); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [TestCase("text/json", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    [Category("OidcClientsRotateHttp")]
    public async Task RotationResponseNegotiationPreservesDto(string accept, string charset)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single(); var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await RotateRaw(Token(Claims(owner, Caller)), original.ClientId, accept: accept, charset: charset);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        await AssertRotated(response, original, before, accept == "text/json" ? "text/json" : "application/json", charset); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [Test] [Category("OidcClientsRotateHttp")]
    public async Task ConcurrentDistinctOwnedRotationsPreserveOtherRecords()
    {
        var originals = new[] { Seed(NewOwner(), 1).Single(), Seed(NewOwner(), 1).Single() };
        var snapshot = Snapshot(); var stable = SnapshotExcept(originals.Select(c => c.ClientId).ToArray()); var before = DateTime.UtcNow; var secrets = new List<string>();
        var responses = await Task.WhenAll(originals.Select(row => RotateRaw(Token(Claims(row.OwnerSubject, Caller)), row.ClientId)));
        try { for (var i = 0; i < originals.Length; i++) { if (!CallerAllowed) await AssertForbidden(responses[i]); else secrets.Add((await AssertRotated(responses[i], originals[i], before)).Secret); } }
        finally { foreach (var response in responses) response.Dispose(); }
        Assert.That(secrets.Distinct().Count(), Is.EqualTo(secrets.Count));
        Assert.That(CallerAllowed ? SnapshotExcept(originals.Select(c => c.ClientId).ToArray()) : Snapshot(), Is.EqualTo(CallerAllowed ? stable : snapshot));
    }

    [TestCase("GET")][TestCase("PATCH")][TestCase("PUT")][Category("OidcClientsRotateHttp")]
    public async Task UnsupportedRotationRouteMethodsNeverWrite(string method)
    {
        var original = Seed(NewOwner(), 1).Single(); var snapshot = Snapshot();
        using var response = await Request(null, method, "/openidc/api/clients/" + original.ClientId + "/secret");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed)); Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "POST" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(Snapshot(), Is.EqualTo(snapshot));
    }

    [TestCase("uppercase")][TestCase("trailing")][TestCase("encoded-unreserved")][TestCase("literal-percent")]
    [Category("OidcClientsRotateHttp")]
    public async Task RotationRouteDecodesIdentifierAndIgnoresRequestedSecret(string variant)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        if (variant == "literal-percent")
        {
            original.ClientId = "contract_%_" + Guid.NewGuid().ToString("N");
            using var db = Database(); db.RegisteredClients.Single(c => c.Id == original.Id).ClientId = original.ClientId; db.SaveChanges();
        }
        var path = variant switch
        {
            "uppercase" => "/openidc/API/CLIENTS/" + original.ClientId + "/SECRET",
            "trailing" => "/openidc/api/clients/" + original.ClientId + "/secret/",
            "encoded-unreserved" => "/openidc/api/clients/%63" + original.ClientId[1..] + "/%73ecret",
            _ => "/openidc/api/clients/" + Uri.EscapeDataString(original.ClientId) + "/secret"
        };
        var chosen = new string('A', 43);
        var body = JsonSerializer.Serialize(new { clientSecret = chosen, clientSecretHash = new string('B', 64), clientId = "foreign", ownerSubject = "foreign", clientType = "app", displayName = "changed", redirectUris = new[] { "https://foreign.example" } });
        var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        using var response = await RotateRaw(Token(Claims(owner, Caller)), original.ClientId, body, "application/json", path: path + "?clientSecret=" + chosen);
        if (!CallerAllowed) { await AssertForbidden(response); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var result = await AssertRotated(response, original, before); Assert.That(result.Secret, Is.Not.EqualTo(chosen)); Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }

    [TestCase("rotate-first")][TestCase("update-first")][Category("OidcClientsRotateHttp")]
    public async Task ConcurrentUpdateAndRotationKeepMetadataAndReturnedSecret(string first)
    {
        var owner = NewOwner(); var original = Seed(owner, 1).Single();
        var oldSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); original.ClientSecretHash = ClientSecretHasher.Hash(oldSecret);
        using (var db = Database()) { db.RegisteredClients.Single(c => c.Id == original.Id).ClientSecretHash = original.ClientSecretHash; db.SaveChanges(); }
        var snapshot = Snapshot(); var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
        Task<HttpResponseMessage> rotation, update;
        // Portable HTTP overlap only: no assumptions about backend connection counts or lock queues.
        if (first == "rotate-first")
        {
            rotation = RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
            update = UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody("concurrent-updated", ["https://client.example/concurrent-updated"]));
        }
        else
        {
            update = UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody("concurrent-updated", ["https://client.example/concurrent-updated"]));
            rotation = RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
        }
        await Task.WhenAll(rotation, update);
        using var rotationResponse = await rotation; using var updateResponse = await update;
        if (!CallerAllowed)
        { await AssertForbidden(rotationResponse); await AssertForbidden(updateResponse); Assert.That(Snapshot(), Is.EqualTo(snapshot)); return; }
        var rotationText = await rotationResponse.Content.ReadAsStringAsync(); var updateText = await updateResponse.Content.ReadAsStringAsync();
        Assert.That(rotationResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), rotationText); Assert.That(updateResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), updateText);
        foreach (var response in new[] { rotationResponse, updateResponse }) Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var rotationJson = JsonDocument.Parse(rotationText); using var updateJson = JsonDocument.Parse(updateText);
        var rotated = rotationJson.RootElement; var updated = updateJson.RootElement;
        foreach (var dto in new[] { rotated, updated })
        {
            Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "clientId", "displayName", "clientType", "redirectUris", "createdAt", "clientSecret" }));
            Assert.That(dto.GetProperty("clientId").GetString(), Is.EqualTo(original.ClientId)); Assert.That(dto.GetProperty("clientType").GetString(), Is.EqualTo(original.ClientType));
            Assert.That(dto.GetProperty("createdAt").GetString(), Is.EqualTo(JsonSerializer.Serialize(original.CreatedAt).Trim('"')));
        }
        Assert.That(updated.GetProperty("displayName").GetString(), Is.EqualTo("concurrent-updated"));
        Assert.That(updated.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "https://client.example/concurrent-updated" }));
        Assert.That(updated.GetProperty("clientSecret").ValueKind, Is.EqualTo(JsonValueKind.Null));
        // Rotation can read before or after Update; its response must represent one complete snapshot.
        var rotationName = rotated.GetProperty("displayName").GetString(); var rotationUris = rotated.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()).ToArray();
        Assert.That((rotationName == original.DisplayName && rotationUris.SequenceEqual(original.RedirectUris)) ||
            (rotationName == "concurrent-updated" && rotationUris.SequenceEqual(new[] { "https://client.example/concurrent-updated" })), Is.True);
        var newSecret = rotated.GetProperty("clientSecret").GetString()!; Assert.That(newSecret, Does.Match("^[A-Za-z0-9_-]{43}$"));
        using var readDb = Database(); var final = readDb.RegisteredClients.AsNoTracking().Single(c => c.Id == original.Id);
        Assert.That(final.ClientId, Is.EqualTo(original.ClientId)); Assert.That(final.OwnerSubject, Is.EqualTo(original.OwnerSubject));
        Assert.That(final.ClientType, Is.EqualTo(original.ClientType)); Assert.That(final.CreatedAt, Is.EqualTo(original.CreatedAt));
        Assert.That(final.DisplayName, Is.EqualTo("concurrent-updated")); Assert.That(final.RedirectUris, Is.EqualTo(new[] { "https://client.example/concurrent-updated" }));
        Assert.That(final.ClientSecretHash, Is.EqualTo(ClientSecretHasher.Hash(newSecret)).And.Not.EqualTo(original.ClientSecretHash));
        Assert.That(ClientSecretHasher.Verify(oldSecret, final.ClientSecretHash), Is.False); Assert.That(ClientSecretHasher.Verify(newSecret, final.ClientSecretHash), Is.True);
        // Either write may set the final audit value, but it must be from this operation interval.
        Assert.That(final.UpdatedAt, Is.InRange(new DateTime(before.Ticks - before.Ticks % 10, DateTimeKind.Utc), DateTime.UtcNow));
        Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
    }
}
