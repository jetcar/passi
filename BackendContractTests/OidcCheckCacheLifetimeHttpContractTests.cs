using NUnit.Framework;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcCheckHttpContractTests
{
    [TestCase(true, true, true)]
    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, true)]
    [TestCase(false, true, false)]
    [TestCase(false, false, true)]
    [TestCase(false, false, false)]
    public async Task CachedClientReadsPreserveExactExpiry(bool publicClient, bool expiring, bool validRedirect)
    {
        var id = "check-lifetime-" + Guid.NewGuid().ToString("N");
        await clientStore.CreateClientAsync(new OidcClient
        {
            ClientId = id, IsPublicClient = publicClient,
            RedirectUris = ["https://client.example/callback"]
        });
        var key = typeof(OidcClient).FullName + ".oidc:client:" + id;
        // Only this test's newly created record is changed. Long expiry keeps
        // retained evidence alive throughout both suite runs and graph refresh.
        if (expiring) rawRedis.Custom("PEXPIRE", key, 86_400_000);
        else rawRedis.Custom("PERSIST", key);
        var expiration = long.Parse(rawRedis.Custom("PEXPIRETIME", key).Text);
        if (expiring) Assert.That(expiration, Is.GreaterThan(0));
        else Assert.That(expiration, Is.EqualTo(-1));
        redisBefore = RedisSnapshot();

        foreach (var method in new[] { "GET", "POST" })
        {
            captured.Clear();
            using var response = await Request(method: method, selectedClient: id,
                redirect: validRedirect ? "https://client.example/callback" : "https://other.example/callback");
            await AssertReply(response, validRedirect ? null : "Invalid redirect_uri - must exactly match registered URI including protocol (http/https)");
            if (validRedirect) AssertCall(); else Assert.That(captured, Is.Empty);
            Assert.That(long.Parse(rawRedis.Custom("PEXPIRETIME", key).Text), Is.EqualTo(expiration),
                "Reading a client must neither renew its expiration nor change persistence.");
            ReadOnlyBranchesPreserveEveryStoredByte();
        }
    }
}
