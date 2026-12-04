using System.Net;
using System.Text;
using NUnit.Framework;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcTokenExchangeHttpContractTests
{
    private static string RefreshKey(string token) => "OpenIDC.Models.RefreshToken.oidc:refresh:" + token;

    private async Task<string> SeedRefresh(bool confidential = false, bool expired = false)
    {
        var value = new RefreshToken { ClientId = confidential ? privateId : publicId, Subject = Subject,
            Scopes = ["openid", "profile", "email"], Claims = Claims() };
        var token = await refreshStore.CreateRefreshTokenAsync(value);
        if (expired) { value.ExpiresAt = DateTime.UtcNow.AddMinutes(-1); storage.Add("oidc:refresh:" + token, value, TimeSpan.FromMinutes(5)); }
        var key = RefreshKey(token); Assert.That(baseline.ContainsKey(key), Is.False);
        ownedCodes.Add(key, redis.GetValue(key)); return token;
    }

    private Dictionary<string, string> RefreshForm(string token, bool confidential = false) => new()
    { ["grant_type"] = "refresh_token", ["refresh_token"] = token, ["client_id"] = confidential ? privateId : publicId };

    private void AssertRefreshConsumed(string token)
    { var key = RefreshKey(token); Assert.That(ownedCodes.ContainsKey(key), Is.True); Assert.That(redis.GetValue(key), Is.Null); expectedConsumed.Add(key); }

    [TestCase("public")][TestCase("confidential")][TestCase("basic")][TestCase("ignored-scope")]
    public async Task RefreshRotatesOwnedTokenAndOmitsNonce(string variant)
    {
        var confidential = variant is "confidential" or "basic";
        var token = await SeedRefresh(confidential); var form = RefreshForm(token, confidential); string? auth = null;
        if (variant == "confidential") form["client_secret"] = Secret;
        if (variant == "basic") { form.Remove("client_id"); auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(privateId + ":" + Secret)); }
        if (variant == "ignored-scope") { form["scope"] = "different"; form["nonce"] = "ignored"; form["code_verifier"] = "ignored"; }
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form, auth); var after = DateTimeOffset.UtcNow;
        await AssertSuccess(response, token, before, after, confidential, refreshed: true);
    }

    [TestCase("unknown")][TestCase("wrong-secret")][TestCase("missing-secret")][TestCase("public-wrong-secret")]
    public async Task RefreshAuthenticationFailurePreservesOwnedToken(string variant)
    {
        var confidential = variant != "public-wrong-secret";
        var token = await SeedRefresh(confidential); var form = RefreshForm(token, confidential);
        if (variant == "unknown") form["client_id"] = publicId + "-missing";
        if (variant is "wrong-secret" or "public-wrong-secret") form["client_secret"] = "wrong";
        using var response = await Exchange(form); await AssertError(response, HttpStatusCode.Unauthorized, "invalid_client");
        Assert.That(redis.GetValue(RefreshKey(token)), Is.EqualTo(ownedCodes[RefreshKey(token)]));
    }

    [TestCase(false)][TestCase(true)]
    public async Task RefreshExpiryAndOwnershipFailureConsumeOwnedToken(bool expired)
    {
        var token = await SeedRefresh(expired: expired); var form = RefreshForm(token);
        if (!expired) { form["client_id"] = privateId; form["client_secret"] = Secret; }
        using var response = await Exchange(form);
        await AssertError(response, HttpStatusCode.BadRequest, "invalid_grant", expired ? "Invalid or expired refresh token" : "Client ID mismatch");
        AssertRefreshConsumed(token);
        using var replay = await Exchange(form);
        await AssertError(replay, HttpStatusCode.BadRequest, "invalid_grant", "Invalid or expired refresh token");
    }

    [TestCase(false)][TestCase(true)]
    public async Task RefreshReplayOrConcurrencyHasOneWinner(bool concurrent)
    {
        var token = await SeedRefresh(); var before = DateTimeOffset.UtcNow;
        var responses = concurrent ? await Task.WhenAll(Exchange(RefreshForm(token)), Exchange(RefreshForm(token))) : new[] { await Exchange(RefreshForm(token)), await Exchange(RefreshForm(token)) };
        var after = DateTimeOffset.UtcNow;
        try
        {
            Assert.That(responses.Count(r => r.StatusCode == HttpStatusCode.OK), Is.EqualTo(1));
            await AssertSuccess(responses.Single(r => r.StatusCode == HttpStatusCode.OK), token, before, after, refreshed: true);
            await AssertError(responses.Single(r => r.StatusCode != HttpStatusCode.OK), HttpStatusCode.BadRequest, "invalid_grant", "Invalid or expired refresh token");
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }
}
