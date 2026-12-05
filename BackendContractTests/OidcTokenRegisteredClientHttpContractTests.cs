using System.Net;
using NUnit.Framework;
using OpenIDC.Models;
using OpenIDC.Services;

namespace BackendContractTests;

// Composition deliberately avoids inheriting the 57 Redis-only NUnit cases.
// The same production host, token assertions, ownership guard, and snapshots
// are reused, with real EF-backed ClientStore fallback enabled.
[TestFixture, NonParallelizable, Category("OidcTokenRegisteredClientHttp")]
public sealed class OidcTokenRegisteredClientHttpContractTests
{
    private OidcTokenExchangeHttpContractTests fixture = null!;
    private readonly List<OidcTokenExchangeHttpContractTests> invocations = new();

    [SetUp]
    public async Task Start()
    {
        // IdentityModel caches signing providers by key identity. All per-case
        // hosts use one configured signing identity; retain its RSA instances
        // until every host has finished rather than disposing cached providers' keys.
        fixture = new OidcTokenExchangeHttpContractTests { RegisteredClients = true, DeferSigningKeyDisposal = true };
        invocations.Add(fixture);
        await fixture.Start();
        fixture.BeginCase();
    }

    [OneTimeTearDown]
    public void DisposeSigningKeys()
    { foreach (var invocation in invocations) invocation.DisposeSigningKey(); }

    [TearDown]
    public async Task Stop()
    {
        if (fixture == null) return;
        try { fixture.AssertOnlyAuthorizedOwnedChanges(); }
        finally { await fixture.Stop(); }
    }

    [TestCase(false)][TestCase(true)]
    public Task RegisteredCodeExchange(bool web) => fixture.CodeExchangeUsesRealSigningAndCreatesRefreshRecord(web ? null : "S256", web, false);

    [TestCase("public")][TestCase("confidential")]
    public Task RegisteredRefresh(string variant) => fixture.RefreshRotatesOwnedTokenAndOmitsNonce(variant);

    [TestCase("bad-secret")][TestCase("missing-secret")]
    public Task RegisteredCodeAuthenticationFailureConsumes(string variant) => fixture.FailureAfterConsumeCannotReuseCode(variant);

    [TestCase("wrong-secret")][TestCase("missing-secret")]
    public Task RegisteredRefreshAuthenticationFailurePreserves(string variant) => fixture.RefreshAuthenticationFailurePreservesOwnedToken(variant);

    [Test]
    public Task UnknownRegisteredCodeClientPreserves() => fixture.EarlyValidationPreservesOwnedCode("unknown-client");

    [Test]
    public Task RegisteredClientIdIsCaseSensitive() => fixture.RegisteredCaseMismatch();

    [Test]
    public Task UnknownRegisteredRefreshClientPreserves() => fixture.RefreshAuthenticationFailurePreservesOwnedToken("unknown");

    [Test]
    public Task RegisteredAppStillRequiresCodeAuthentication() => fixture.FailureAfterConsumeCannotReuseCode("no-auth-method");

    [TestCase(false)][TestCase(true)]
    public Task RedisPublicClientShadowsRegisteredWeb(bool refresh) => fixture.RegisteredShadow(refresh, false);

    [TestCase(false)][TestCase(true)]
    public Task RedisSecretShadowsRegisteredSecret(bool refresh) => fixture.RegisteredShadow(refresh, true);
}

public sealed partial class OidcTokenExchangeHttpContractTests
{
    internal async Task RegisteredCaseMismatch()
    {
        var code = await SeedCode(); var form = Form(code); form["client_id"] = publicId.ToUpperInvariant();
        using var response = await Exchange(form); await AssertError(response, HttpStatusCode.Unauthorized, "invalid_client");
        Assert.That(redis.GetValue(CodeKey(code)), Is.EqualTo(ownedCodes[CodeKey(code)]));
    }

    internal async Task RegisteredShadow(bool refresh, bool shadowSecret)
    {
        var key = "OpenIDC.Models.OidcClient.oidc:client:" + privateId;
        Assert.That(redis.GetValue(key), Is.Null);
        await clients.CreateClientAsync(new OidcClient { ClientId = privateId, IsPublicClient = !shadowSecret,
            RequireClientSecret = shadowSecret, ClientSecretHash = shadowSecret ? ClientSecretHasher.Hash("different-synthetic-secret") : null,
            RedirectUris = ["https://redis-only.example/callback"] });
        ownedCodes.Add(key, redis.GetValue(key));
        var token = refresh ? await SeedRefresh(true) : await SeedCode(true);
        var form = refresh ? RefreshForm(token, true) : Form(token, true);
        if (shadowSecret) form["client_secret"] = Secret; // Correct for PG, incorrect for the higher-priority Redis client.
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form); var after = DateTimeOffset.UtcNow;
        if (!shadowSecret) await AssertSuccess(response, token, before, after, true, refreshed: refresh);
        else
        {
            await AssertError(response, HttpStatusCode.Unauthorized, "invalid_client");
            if (refresh) Assert.That(redis.GetValue(RefreshKey(token)), Is.EqualTo(ownedCodes[RefreshKey(token)]));
            else AssertConsumed(token);
        }
    }
}
