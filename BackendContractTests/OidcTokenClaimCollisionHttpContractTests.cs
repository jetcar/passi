using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcTokenExchangeHttpContractTests
{
    [TestCase("accumulated", false)][TestCase("accumulated", true)]
    [TestCase("descriptor", false)][TestCase("descriptor", true)]
    [TestCase("nonce-authorized-party", false)][TestCase("nonce-authorized-party", true)]
    [TestCase("roles", false)][TestCase("roles", true)]
    [TestCase("email-scoped", false)][TestCase("email-scoped", true)]
    [TestCase("email-unscoped", false)][TestCase("email-unscoped", true)]
    [TestCase("outbound-aliases", false)][TestCase("outbound-aliases", true)]
    [Category("OidcTokenClaimCollisionHttp")]
    public async Task TokenClaimCollisionsPreserveHandlerSemanticsAndConsumeOnlyOwnedGrant(string variant, bool refreshed)
    {
        var claims = Claims(); var scopes = variant == "email-unscoped" ? new[] { "openid" } : new[] { "openid", "profile", "email" };
        switch (variant)
        {
            case "accumulated":
                claims["sub"] = "custom-subject"; claims["jti"] = "custom-jti"; claims["client_id"] = "custom-client"; claims["scope"] = "custom-scope";
                claims["SUB"] = "uppercase-subject"; break;
            case "descriptor":
                claims["iss"] = "https://synthetic-override.invalid"; claims["aud"] = "custom-audience";
                claims["exp"] = "not-a-number"; claims["nbf"] = "not-a-number"; claims["iat"] = "not-a-number"; claims["ISS"] = "uppercase-issuer"; break;
            case "nonce-authorized-party": claims["azp"] = "custom-party"; claims["nonce"] = "custom-nonce"; break;
            case "roles": claims["role"] = "direct-role"; claims["roles"] = "plural-role"; claims[ClaimTypes.Role] = "alias-role"; break;
            case "email-scoped": case "email-unscoped": claims[ClaimTypes.Email] = "alias@example.invalid"; break;
            case "outbound-aliases":
                // Verified against IdentityModel 8.23.0 ClaimTypeMapping.cs; the payload
                // oracle below is explicit and never queries the handler's mapping table.
                claims[ClaimTypes.Name] = "alias-name"; claims[ClaimTypes.NameIdentifier] = "alias-name-id";
                claims[ClaimTypes.Thumbprint] = "synthetic-thumbprint"; claims[ClaimTypes.Actor] = "synthetic-actor";
                claims[ClaimTypes.DateOfBirth] = "2000-01-02"; claims[ClaimTypes.GivenName] = "Synthetic Given";
                claims[ClaimTypes.Surname] = "Synthetic Surname"; claims[ClaimTypes.Gender] = "synthetic-gender";
                claims[ClaimTypes.Webpage] = "https://synthetic.example.invalid/profile"; claims[ClaimTypes.Upn] = "synthetic@example.invalid";
                claims[ClaimTypes.AuthenticationMethod] = "synthetic-auth-method"; claims[ClaimTypes.Rsa] = "synthetic-public-key";
                claims[ClaimTypes.SerialNumber] = "synthetic-serial"; claims[ClaimTypes.WindowsAccountName] = "synthetic-account";
                claims[ClaimTypes.GroupSid] = "synthetic-group-sid";
                break;
            default: throw new InvalidOperationException(variant);
        }
        string source;
        if (refreshed)
        {
            source = await refreshStore.CreateRefreshTokenAsync(new RefreshToken { ClientId = publicId, Subject = Subject, Scopes = scopes.ToList(), Claims = claims });
            var key = RefreshKey(source); Assert.That(baseline.ContainsKey(key), Is.False); ownedCodes.Add(key, redis.GetValue(key));
        }
        else
        {
            source = await codes.CreateAuthorizationCodeAsync(new AuthorizationCode { ClientId = publicId, Subject = Subject, RedirectUri = Redirect,
                Scopes = scopes.ToList(), Claims = claims, Nonce = "synthetic-nonce", CodeChallengeMethod = "S256",
                CodeChallenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))) });
            var key = CodeKey(source); Assert.That(baseline.ContainsKey(key), Is.False); ownedCodes.Add(key, redis.GetValue(key));
        }
        var form = refreshed ? RefreshForm(source) : Form(source);
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form); var after = DateTimeOffset.UtcNow;
        var text = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(response.Headers.Contains("WWW-Authenticate"), Is.False); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.Location, Is.Null);
        var body = JsonNode.Parse(text)!.AsObject();
        Assert.That(body.Select(pair => pair.Key), Is.EquivalentTo(new[] { "access_token", "token_type", "expires_in", "id_token", "refresh_token" }));
        Assert.That(body["token_type"]!.GetValue<string>(), Is.EqualTo("Bearer")); Assert.That(body["expires_in"]!.GetValue<int>(), Is.EqualTo(3600));
        string VerifyCollisionJwt(string token, bool identity, bool? fromRefresh = null)
        {
            var refreshIssuance = fromRefresh ?? refreshed;
            var pieces = token.Split('.'); Assert.That(pieces, Has.Length.EqualTo(3));
            var header = JsonNode.Parse(Base64UrlEncoder.DecodeBytes(pieces[0]))!;
            Assert.That(JsonNode.DeepEquals(header, new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = kid }), Is.True);
            Assert.That(rsa.VerifyData(Encoding.ASCII.GetBytes(pieces[0] + "." + pieces[1]), Base64UrlEncoder.DecodeBytes(pieces[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
            var actual = JsonNode.Parse(Base64UrlEncoder.DecodeBytes(pieces[1]))!.AsObject();
            var jti = (variant == "accumulated" ? actual["jti"]![0]! : actual["jti"]!).GetValue<string>(); Assert.That(Guid.TryParseExact(jti, "D", out _), Is.True);
            var expected = new JsonObject { ["sub"] = Subject, ["jti"] = jti, ["iss"] = issuer,
                ["aud"] = identity ? new JsonArray(publicId, publicId) : JsonValue.Create(publicId) };
            foreach (var name in new[] { "iat", "nbf", "exp" })
            {
                var value = actual[name]!.GetValue<long>();
                Assert.That(value, Is.InRange((name == "exp" ? before.AddHours(1) : before).ToUnixTimeSeconds(), (name == "exp" ? after.AddHours(1) : after).ToUnixTimeSeconds())); expected[name] = value;
            }
            foreach (var claim in Claims())
                if (!identity || (claim.Key != "email" || scopes.Contains("email")) && (claim.Key is not ("name" or "preferred_username") || scopes.Contains("profile"))) expected[claim.Key] = claim.Value;
            if (identity) { expected["azp"] = publicId; if (!refreshIssuance) expected["nonce"] = "synthetic-nonce"; }
            else { expected["client_id"] = publicId; expected["scope"] = string.Join(" ", scopes); }
            // These are explicit expected payloads, not output from TokenService or an inferred merge algorithm.
            switch (variant)
            {
                case "accumulated":
                    expected["sub"] = new JsonArray(Subject, "custom-subject"); expected["jti"] = new JsonArray(jti, "custom-jti"); expected["SUB"] = "uppercase-subject";
                    expected["client_id"] = identity ? JsonValue.Create("custom-client") : new JsonArray(publicId, "custom-client");
                    expected["scope"] = identity ? JsonValue.Create("custom-scope") : new JsonArray(string.Join(" ", scopes), "custom-scope"); break;
                case "descriptor":
                    expected["aud"] = identity ? new JsonArray(publicId, "custom-audience", publicId) : new JsonArray("custom-audience", publicId);
                    expected["ISS"] = "uppercase-issuer"; break;
                case "nonce-authorized-party":
                    expected["azp"] = identity ? new JsonArray(publicId, "custom-party") : JsonValue.Create("custom-party");
                    expected["nonce"] = identity && !refreshIssuance ? new JsonArray("synthetic-nonce", "custom-nonce") : JsonValue.Create("custom-nonce"); break;
                case "roles": expected["role"] = new JsonArray("direct-role", "alias-role"); expected["roles"] = "plural-role"; break;
                case "email-scoped": case "email-unscoped":
                    expected["email"] = identity && !scopes.Contains("email") ? JsonValue.Create("alias@example.invalid") : new JsonArray(Claims()["email"], "alias@example.invalid"); break;
                case "outbound-aliases":
                    expected["unique_name"] = "alias-name"; expected["nameid"] = "alias-name-id";
                    expected["certthumbprint"] = "synthetic-thumbprint"; expected["actort"] = "synthetic-actor";
                    expected["birthdate"] = "2000-01-02"; expected["given_name"] = "Synthetic Given";
                    expected["family_name"] = "Synthetic Surname"; expected["gender"] = "synthetic-gender";
                    expected["website"] = "https://synthetic.example.invalid/profile"; expected["upn"] = "synthetic@example.invalid";
                    expected["authmethod"] = "synthetic-auth-method"; expected["certpublickey"] = "synthetic-public-key";
                    expected["certserialnumber"] = "synthetic-serial"; expected["winaccountname"] = "synthetic-account";
                    expected["groupsid"] = "synthetic-group-sid";
                    break;
            }
            Assert.That(JsonNode.DeepEquals(actual, expected), Is.True, "Exact " + (identity ? "ID" : "access") + " collision payload. Actual: " + actual.ToJsonString() + "; expected: " + expected.ToJsonString());
            return jti;
        }
        var accessJti = VerifyCollisionJwt(body["access_token"]!.GetValue<string>(), false); var idJti = VerifyCollisionJwt(body["id_token"]!.GetValue<string>(), true);
        Assert.That(accessJti, Is.Not.EqualTo(idJti));
        string VerifyReplacement(string replacement, string previous)
        {
            Assert.That(replacement, Does.Match("^[a-f0-9]{32}$")); Assert.That(replacement, Is.Not.EqualTo(previous));
            var replacementKey = RefreshKey(replacement); Assert.That(baseline.ContainsKey(replacementKey), Is.False); Assert.That(ownedCodes.ContainsKey(replacementKey), Is.False);
            using var outer = JsonDocument.Parse(redis.GetValue(replacementKey)); Assert.That(outer.RootElement.ValueKind, Is.EqualTo(JsonValueKind.String));
            using var stored = JsonDocument.Parse(outer.RootElement.GetString()!); var record = stored.RootElement;
            Assert.That(record.EnumerateObject().Select(property => property.Name), Is.EquivalentTo(new[] { "Token", "ClientId", "Subject", "Scopes", "ExpiresAt", "Claims" }));
            Assert.That(record.GetProperty("Token").GetString(), Is.EqualTo(replacement)); Assert.That(record.GetProperty("ClientId").GetString(), Is.EqualTo(publicId));
            Assert.That(record.GetProperty("Subject").GetString(), Is.EqualTo(Subject)); Assert.That(record.GetProperty("Scopes").EnumerateArray().Select(value => value.GetString()), Is.EqualTo(scopes));
            Assert.That(record.GetProperty("Claims").EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetString()), Is.EqualTo(claims));
            Assert.That(record.GetProperty("ExpiresAt").GetDateTimeOffset(), Is.InRange(before.AddDays(30), after.AddDays(30)));
            Assert.That(redis.GetTimeToLive(replacementKey)?.TotalSeconds, Is.InRange(2_591_940, 2_592_001)); verifiedRefresh.Add(replacementKey);
            return replacementKey;
        }
        var replacement = body["refresh_token"]!.GetValue<string>(); var replacementKey = VerifyReplacement(replacement, source);
        if (refreshed) AssertRefreshConsumed(source); else AssertConsumed(source);
        var replacementBytes = redis.GetValue(replacementKey);
        using var replay = await Exchange(form); await AssertError(replay, HttpStatusCode.BadRequest, "invalid_grant", refreshed ? "Invalid or expired refresh token" : "Invalid or expired authorization code");
        Assert.That(redis.GetValue(replacementKey), Is.EqualTo(replacementBytes));
        if (variant == "roles")
        {
            // Redeem the server-persisted replacement, so dictionary reordering cannot hide
            // behind the first generation's correct JWT or order-insensitive storage checks.
            ownedCodes.Add(replacementKey, replacementBytes);
            var rotationForm = RefreshForm(replacement);
            before = DateTimeOffset.UtcNow; using var rotated = await Exchange(rotationForm); after = DateTimeOffset.UtcNow;
            var rotatedText = await rotated.Content.ReadAsStringAsync(); Assert.That(rotated.StatusCode, Is.EqualTo(HttpStatusCode.OK), rotatedText);
            Assert.That(rotated.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            Assert.That(rotated.Headers.Contains("WWW-Authenticate"), Is.False); Assert.That(rotated.Headers.Contains("Set-Cookie"), Is.False); Assert.That(rotated.Headers.Location, Is.Null);
            var rotatedBody = JsonNode.Parse(rotatedText)!.AsObject();
            Assert.That(rotatedBody.Select(pair => pair.Key), Is.EquivalentTo(new[] { "access_token", "token_type", "expires_in", "id_token", "refresh_token" }));
            Assert.That(rotatedBody["token_type"]!.GetValue<string>(), Is.EqualTo("Bearer")); Assert.That(rotatedBody["expires_in"]!.GetValue<int>(), Is.EqualTo(3600));
            var rotatedAccessJti = VerifyCollisionJwt(rotatedBody["access_token"]!.GetValue<string>(), false, fromRefresh: true);
            var rotatedIdJti = VerifyCollisionJwt(rotatedBody["id_token"]!.GetValue<string>(), true, fromRefresh: true);
            Assert.That(new[] { accessJti, idJti, rotatedAccessJti, rotatedIdJti }.Distinct().Count(), Is.EqualTo(4));
            var next = rotatedBody["refresh_token"]!.GetValue<string>(); var nextKey = VerifyReplacement(next, replacement);
            AssertRefreshConsumed(replacement); var nextBytes = redis.GetValue(nextKey);
            using var rotationReplay = await Exchange(rotationForm);
            await AssertError(rotationReplay, HttpStatusCode.BadRequest, "invalid_grant", "Invalid or expired refresh token");
            Assert.That(redis.GetValue(nextKey), Is.EqualTo(nextBytes)); AssertRefreshConsumed(replacement);
        }
    }
}
