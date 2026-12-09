using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using OpenIDC.Data;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcCheckHttpContractTests
{
    private readonly Dictionary<string, string> registeredVariants = new();
    private string? identityBefore;

    private string? IdentitySnapshot()
    {
        if (identitySettings == null) return null;
        using var db = new OpenIdcDbContext(identitySettings);
        return JsonSerializer.Serialize(db.RegisteredClients.AsNoTracking().OrderBy(x => x.ClientId).ToArray());
    }

    private async Task SeedRegisteredCheckClients()
    {
        if (identitySettings == null) return;
        using var db = new OpenIdcDbContext(identitySettings);
        foreach (var variant in new[] { "app", "web", "WEB", "empty", "shadow", "null-cache" })
        {
            var id = "check-" + Guid.NewGuid().ToString("N");
            registeredVariants.Add(variant, id);
            db.RegisteredClients.Add(new RegisteredClient
            {
                Id = Guid.NewGuid(), ClientId = id, ClientType = variant == "WEB" ? "WEB" : variant == "web" ? "web" : "app",
                DisplayName = "Synthetic Check " + variant, OwnerSubject = id,
                ClientSecretHash = new string('a', 64),
                RedirectUris = variant == "empty" ? [] : ["https://client.example/callback", "http://127.0.0.1:12345/cb"],
                CreatedAt = DateTime.UtcNow.AddDays(-2), UpdatedAt = DateTime.UtcNow.AddDays(-1)
            });
            if (variant == "shadow")
                await clientStore.CreateClientAsync(new OidcClient { ClientId = id, IsPublicClient = false, RedirectUris = ["https://redis.example/callback", "http://127.0.0.1:12345/cb"] });
            if (variant == "null-cache")
                rawRedis.SetValue("OpenIDC.Models.OidcClient.oidc:client:" + id, "null");
        }
        await db.SaveChangesAsync();
    }

    [TestCase("app", "https://client.example/callback", true)]
    [TestCase("web", "https://client.example/callback", true)]
    [TestCase("app", "http://127.0.0.1:54321/cb", true)]
    [TestCase("WEB", "http://127.0.0.1:54321/cb", true)]
    [TestCase("web", "http://127.0.0.1:12345/cb", true)]
    [TestCase("web", "http://127.0.0.1:54321/cb", false)]
    [TestCase("app", "https://client.example/Callback", false)]
    [TestCase("app", "https://other.example/callback", false)]
    [TestCase("app", "http://client.example/callback", false)]
    [TestCase("app", "https://client.example:8443/callback", false)]
    [TestCase("app", "https://client.example:443/callback", true)]
    [TestCase("app", "https://client.example/callback?extra=1#fragment", true)]
    [TestCase("app", "relative", false)]
    [TestCase("app", null, false)]
    [TestCase("empty", "https://client.example/callback", false)]
    [TestCase("shadow", "https://client.example/callback", false)]
    [TestCase("shadow", "https://redis.example/callback", true)]
    [TestCase("shadow", "http://127.0.0.1:54321/cb", false)]
    [TestCase("null-cache", "https://client.example/callback", true)]
    [Category("OidcCheckRegistered")]
    public async Task RegisteredRedirectAndRedisPrecedence(string variant, string? redirect, bool allowed)
    {
        if (identitySettings == null) Assert.Ignore("Synthetic identity PostgreSQL is not enabled.");
        foreach (var method in new[] { "GET", "POST" })
        {
            captured.Clear();
            using var response = await Request(method: method, selectedClient: registeredVariants[variant], redirect: redirect);
            await AssertReply(response, allowed ? null : "Invalid redirect_uri - must exactly match registered URI including protocol (http/https)");
            if (allowed) AssertCall(); else Assert.That(captured, Is.Empty);
            ReadOnlyBranchesPreserveEveryStoredByte();
        }
    }

    [TestCase("app", false)]
    [TestCase("web", false)]
    [TestCase("app", true)]
    [TestCase("web", true)]
    [Category("OidcCheckRegistered")]
    public async Task RepeatedRegisteredReadsPreserveStores(string variant, bool concurrent)
    {
        if (identitySettings == null) Assert.Ignore("Synthetic identity PostgreSQL is not enabled.");
        async Task Read(int index)
        {
            using var response = await Request(method: index % 2 == 0 ? "GET" : "POST", selectedClient: registeredVariants[variant]);
            await AssertReply(response);
        }
        if (concurrent) await Task.WhenAll(Enumerable.Range(0, 4).Select(Read));
        else foreach (var index in Enumerable.Range(0, 4)) await Read(index);
        Assert.That(captured, Has.Count.EqualTo(4));
        Assert.That(captured.All(c => c.Method == "GET" && c.Path == "/controlled-check?sessionId=session-proof"), Is.True);
    }
}
