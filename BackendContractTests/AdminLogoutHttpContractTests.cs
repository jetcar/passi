using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NUnit.Framework;

namespace BackendContractTests;

// PROVISIONAL: establish every literal against .NET before any Rust implementation.
// Partial of the existing guarded AdminUsers fixture; no real browser cookie jar.
public sealed partial class AdminUsersHttpContractTests
{
    [TestCase("missing")][TestCase("malformed")][TestCase("expired")]
    [TestCase("admin")][TestCase("nonAdmin")][TestCase("noNameId")]
    [Category("AdminLogoutHttp")]
    public async Task LogoutDoesNotRequireAdminOrAuthentication(string identity)
    {
        var value = identity == "missing" ? null : identity == "malformed" ? "invalid" : config["cookies"]![identity]!.GetValue<string>();
        await VerifyLogout(value == null ? null : CookieName + "=" + value,
            value == null ? [] : [CookieName]);
    }

    [Test, Category("AdminLogoutHttp")]
    public async Task LogoutExpiresEveryDistinctRequestCookieOnly()
    {
        await VerifyLogout("visitor=fresh; " + CookieName + "=" + config["cookies"]!["admin"]!.GetValue<string>() + "; theme=dark",
            ["visitor", CookieName, "theme"]);
        await VerifyLogout("visitor=first; visitor=last; theme=dark", ["visitor", "theme"]);
    }

    [TestCase("/passiapi/api/Admin/Logout?returnUrl=https%3A%2F%2Foutside.example.test%2F")]
    [TestCase("/PASSIAPI/API/ADMIN/LOGOUT/")]
    [Category("AdminLogoutHttp")]
    public Task LogoutAlwaysRedirectsToLiteralRoot(string path) => VerifyLogout("visitor=fresh", ["visitor"], path);

    [TestCase("POST")][TestCase("PUT")][TestCase("DELETE")][TestCase("OPTIONS")]
    [Category("AdminLogoutHttp")]
    public async Task UnsupportedLogoutMethodsDoNotClearCookies(string method)
    {
        var before = await LogoutFullStoreSnapshot();
        using var request = new HttpRequestMessage(new HttpMethod(method), "/passiapi/api/Admin/Logout");
        request.Headers.TryAddWithoutValidation("Cookie", "visitor=fresh");
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET" }));
        Assert.That(await LogoutFullStoreSnapshot(), Is.EqualTo(before));
    }

    [Test, Category("AdminLogoutHttp")]
    public async Task CookieDeletionIsNotServerSideTicketRevocation()
    {
        // Cookies are manual headers with UseCookies=false: no real browser is involved.
        using (var before = await Request()) await AssertPage(before, 0);
        var header = CookieName + "=" + config["cookies"]!["admin"]!.GetValue<string>();
        await VerifyLogout(header, [CookieName]);
        using (var replay = await Request()) await AssertPage(replay, 0);
        await VerifyLogout(header, [CookieName]);
        await VerifyLogout(null, []);
    }

    private async Task VerifyLogout(string? cookie, string[] names, string path = "/passiapi/api/Admin/Logout")
    {
        var before = await LogoutFullStoreSnapshot();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "logout-" + run);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("/"));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Headers.CacheControl, Is.Null);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "logout-" + run);
        var actual = response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.ToArray() : [];
        Assert.That(actual, Is.EquivalentTo(names.Select(name => name + "=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure")));
        Assert.That(await LogoutFullStoreSnapshot(), Is.EqualTo(before));
    }

    private async Task<string> LogoutFullStoreSnapshot()
    {
        await using var db = new NpgsqlConnection(connection); await db.OpenAsync();
        await using var names = db.CreateCommand();
        names.CommandText = "SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename";
        var tables = new List<string>();
        await using (var reader = await names.ExecuteReaderAsync()) while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var rows = new List<(string, string)>();
        foreach (var table in tables)
        {
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT COALESCE(jsonb_agg(j ORDER BY j::text),'[]'::jsonb)::text FROM (SELECT to_jsonb(t) j FROM public.\"" + table.Replace("\"", "\"\"") + "\" t) q";
            rows.Add((table, (string)(await query.ExecuteScalarAsync())!));
        }
        // No raw key material emitted or persisted. Hash table names and complete rows.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows.Select(x => new { table = x.Item1, rows = x.Item2 })))));
    }
}
