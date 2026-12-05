using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("AdminUsersRuntimeKeyRefreshHttp")]
public sealed class AdminUsersRuntimeKeyRefreshHttpContractTests
{
    private readonly AdminUsersHttpContractTests fixture = new();
    [OneTimeSetUp] public Task Start() => fixture.Start();
    [OneTimeTearDown] public Task Stop() => fixture.Stop();
    [Test] public Task ExternalKeyWritesAreDiscoveredOnlyThroughUnknownKeyEnvelopes() => fixture.VerifyRuntimeKeyRefresh();
}

public sealed partial class AdminUsersHttpContractTests
{
    internal async Task VerifyRuntimeKeyRefresh()
    {
        var elapsed = Stopwatch.StartNew();
        var appSnapshot = await RuntimeApplicationSnapshot();
        var baselineRecords = await RuntimeKeyRecords();
        Assert.That(baselineRecords.Count, Is.EqualTo(7));
        using (var warm = await RawCookieRequest(CookieName + "=" + config["cookies"]!["admin"]!.GetValue<string>()))
            await AssertPage(warm, 0);
        await Unchanged();

        var a = await AppendKey("runtimeA", -15, null, 1);
        // All requests share the same unknown-key discovery event and exact API contract.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Accepted("runtimeAFresh")));
        await Unchanged();
        var b = await AppendKey("runtimeB", -10, a, 3);
        await Accepted("runtimeAFresh"); // Known keys use the already-warmed cache.
        var tampered = WebEncoders.Base64UrlDecode(Value("runtimeAFresh"));
        tampered[^1] ^= 1;
        await Rejected(WebEncoders.Base64UrlEncode(tampered));
        await Accepted("runtimeAFresh"); // Bad MAC must not discover external revocation.
        await Rejected("malformed-cookie");
        await Accepted("runtimeAFresh");
        await Accepted("runtimeBFresh"); // Unknown B refreshes the repository.
        await Rejected(Value("runtimeAFresh"));
        await Rejected(Value("runtimeAAged"));
        config["activeKeyId"] = b.ToString();
        _ = await VerifyCookieRenewal("runtimeBAged");
        await Unchanged();

        var c = await AppendKey("runtimeC", -5, b, 5);
        var envelope = WebEncoders.Base64UrlDecode(Value("runtimeCFresh"));
        var invalidMagic = envelope[..20]; invalidMagic[0] ^= 1;
        await Rejected(WebEncoders.Base64UrlEncode(invalidMagic));
        await Accepted("runtimeBFresh"); // Bad magic does not trigger unknown-key lookup.
        await Rejected(WebEncoders.Base64UrlEncode(envelope[..20]));
        await Rejected(Value("runtimeBFresh")); // Valid framing discovers C before ciphertext validation.
        await Rejected(Value("runtimeBAged"));
        await Accepted("runtimeCFresh");
        config["activeKeyId"] = c.ToString();
        _ = await VerifyCookieRenewal("runtimeCAged");
        await Unchanged();
        var d = await AppendKey("runtimeD", -1, null, 6);
        string shortCookie;
        DateTimeOffset expires;
        using (var issuer = ProtectionServices(false))
        {
            var format = new TicketDataFormat(issuer.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));
            var ticket = format.Unprotect(Value("runtimeDFresh"))!;
            ticket.Properties.IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
            ticket.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(8);
            shortCookie = format.Protect(ticket);
            Assert.That(CookieKeyId(shortCookie), Is.EqualTo(d));
            expires = format.Unprotect(shortCookie)!.Properties.ExpiresUtc!.Value;
        }
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
        await using (var blocker = new NpgsqlConnection(connection))
        await using (var observer = new NpgsqlConnection(connection))
        {
            await blocker.OpenAsync(deadline.Token); await observer.OpenAsync(deadline.Token);
            await using var transaction = await blocker.BeginTransactionAsync(deadline.Token);
            Task<HttpResponseMessage>? pending = null;
            try
            {
                await using (var command = blocker.CreateCommand())
                {
                    command.Transaction = transaction; command.CommandTimeout = 5;
                    command.CommandText = "LOCK TABLE \"DataProtectionKeys\" IN ACCESS EXCLUSIVE MODE";
                    await command.ExecuteNonQueryAsync(deadline.Token);
                }
                pending = RawCookieRequest(CookieName + "=" + shortCookie);
                var observedWait = false;
                var pollDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (DateTimeOffset.UtcNow < pollDeadline)
                {
                    await using var command = observer.CreateCommand(); command.CommandTimeout = 2;
                    command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND query LIKE '%DataProtectionKeys%')";
                    observedWait = (bool)(await command.ExecuteScalarAsync(deadline.Token))!;
                    if (observedWait) break;
                    await Task.Delay(50, deadline.Token);
                }
                Assert.That(observedWait, Is.True, "The HTTP host must be observed waiting to read the key repository.");
                Assert.That(DateTimeOffset.UtcNow, Is.LessThan(expires), "Observe the blocked lookup while the ticket is still valid.");
                Assert.That(pending.IsCompleted, Is.False);
                await Task.Delay(expires - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(250), deadline.Token);
                Assert.That(DateTimeOffset.UtcNow, Is.GreaterThan(expires));
            }
            finally
            {
                // This transaction only holds a lock; rollback releases it on every outcome.
                await transaction.RollbackAsync(CancellationToken.None);
            }
            using var response = await pending!.WaitAsync(TimeSpan.FromSeconds(10));
            await AssertCookieChallenge(response);
        }
        await Unchanged();
        await Accepted("runtimeDFresh");
        var e = await AppendKey("runtimeE", 0, null, 7);
        var beforeRevocation = await RuntimeKeyRecords();
        var absentId = Guid.NewGuid();
        Assert.That(beforeRevocation.Values.Where(record => XDocument.Parse(record.Xml).Root!.Name.LocalName == "key")
            .Select(record => Guid.Parse(XDocument.Parse(record.Xml).Root!.Attribute("id")!.Value)), Does.Not.Contain(absentId));
        using (var writer = ProtectionServices(false))
            writer.GetRequiredService<IKeyManager>().RevokeKey(absentId, "Synthetic owned runtime failure probe");
        var withProbe = await RuntimeKeyRecords();
        Assert.That(withProbe.Count, Is.EqualTo(15));
        foreach (var record in beforeRevocation) Assert.That(withProbe[record.Key], Is.EqualTo(record.Value));
        var probe = withProbe.Single(record => !beforeRevocation.ContainsKey(record.Key));
        var probeXml = XDocument.Parse(probe.Value.Xml);
        Assert.That(probeXml.Root!.Name.LocalName, Is.EqualTo("revocation"));
        Assert.That(Guid.Parse(probeXml.Root.Element("key")!.Attribute("id")!.Value), Is.EqualTo(absentId));
        probeXml.Root.Element("key")!.SetAttributeValue("id", "not-a-guid");
        var malformedXml = probeXml.ToString(SaveOptions.DisableFormatting);
        var malformedInstalled = false;
        try
        {
            await ReplaceProbe(probe.Value.Xml, malformedXml);
            originalSnapshot = await Snapshot();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await Rejected(Value("runtimeEFresh"));
                await Accepted("runtimeDFresh");
            }
        }
        finally
        {
            if (malformedInstalled)
            {
                await ReplaceProbe(malformedXml, probe.Value.Xml);
                originalSnapshot = await Snapshot();
            }
        }
        var restored = await RuntimeKeyRecords();
        Assert.That(restored, Is.EquivalentTo(withProbe), "Restore the exact owned XML and preserve every other row.");
        await Accepted("runtimeEFresh");
        config["activeKeyId"] = e.ToString();
        _ = await VerifyCookieRenewal("runtimeEAged");
        await Accepted("runtimeDFresh");
        await Unchanged();
        var renewalFormat = new TicketDataFormat(cookieProtection.CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));
        var originalAgedE = renewalFormat.Unprotect(Value("runtimeEAged"))!;
        Assert.That(originalAgedE, Is.Not.Null);
        Guid g = default;
        Dictionary<int, (string? FriendlyName, string Xml)>? rotatedRecords = null;
        var renewalBefore = DateTimeOffset.UtcNow;
        var renewalBlockedAt = DateTimeOffset.MinValue;
        var gDiscoveredAt = TimeSpan.Zero;
        HttpResponseMessage? pendingResponse = null;
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
        await using (var blocker = new NpgsqlConnection(connection))
        await using (var observer = new NpgsqlConnection(connection))
        {
            await blocker.OpenAsync(deadline.Token); await observer.OpenAsync(deadline.Token);
            await using var transaction = await blocker.BeginTransactionAsync(deadline.Token);
            Task<HttpResponseMessage>? pending = null;
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.Add("Cookie", CookieName + "=" + Value("runtimeEAged"));
            request.Headers.Add("X-Correlation-Id", "admin-inflight-renewal");
            try
            {
                await using (var command = blocker.CreateCommand())
                {
                    command.Transaction = transaction; command.CommandTimeout = 5;
                    command.CommandText = "LOCK TABLE \"Users\" IN ACCESS EXCLUSIVE MODE";
                    await command.ExecuteNonQueryAsync(deadline.Token);
                }
                renewalBefore = DateTimeOffset.UtcNow;
                pending = client.SendAsync(request, deadline.Token);
                var observedWait = false;
                var pollDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (DateTimeOffset.UtcNow < pollDeadline)
                {
                    await using var command = observer.CreateCommand(); command.CommandTimeout = 2;
                    command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND query LIKE '%\"Users\"%')";
                    observedWait = (bool)(await command.ExecuteScalarAsync(deadline.Token))!;
                    if (observedWait) break;
                    await Task.Delay(50, deadline.Token);
                }
                Assert.That(observedWait, Is.True, "The aged E request must pass authentication and block in its Users query.");
                Assert.That(pending.IsCompleted, Is.False);
                renewalBlockedAt = DateTimeOffset.UtcNow;
                await Task.Delay(TimeSpan.FromMilliseconds(1100), deadline.Token);
                g = await AppendKey("runtimeG", 0, e, 10, keyOnly: true);
                rotatedRecords = await RuntimeKeyRecords();
                var gRecord = rotatedRecords.Values.Select(record => XDocument.Parse(record.Xml).Root!)
                    .Single(record => record.Name.LocalName == "key" && record.Attribute("id")!.Value == g.ToString());
                Assert.That(DateTimeOffset.Parse(gRecord.Element("activationDate")!.Value, System.Globalization.CultureInfo.InvariantCulture), Is.GreaterThan(renewalBlockedAt));
                using var independentIssuer = ProtectionServices(false);
                var discoveryFormat = new TicketDataFormat(independentIssuer.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));
                var originalG = discoveryFormat.Unprotect(Value("runtimeGAged"))!;
                using var discoveryRequest = new HttpRequestMessage(HttpMethod.Post, Endpoint);
                discoveryRequest.Headers.Add("Cookie", CookieName + "=" + Value("runtimeGAged"));
                discoveryRequest.Headers.Add("X-Correlation-Id", "admin-inflight-discovery");
                var discoveryBefore = DateTimeOffset.UtcNow;
                using var discovery = await client.SendAsync(discoveryRequest, deadline.Token).WaitAsync(TimeSpan.FromSeconds(8));
                gDiscoveredAt = elapsed.Elapsed;
                await AssertInflightRenewal(discovery, originalG, discoveryFormat, g, discoveryBefore, DateTimeOffset.UtcNow, post: true);
                Assert.That(await RuntimeKeyRecords(), Is.EquivalentTo(rotatedRecords));
                Assert.That(pending.IsCompleted, Is.False, "G discovery must complete before releasing the pending Users query.");
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
                if (pending != null) pendingResponse = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        using (pendingResponse)
        {
            Assert.That(await RuntimeKeyRecords(), Is.EquivalentTo(rotatedRecords));
            Assert.That(await RuntimeApplicationSnapshot(), Is.EqualTo(appSnapshot));
            originalSnapshot = await Snapshot();
            await AssertInflightRenewal(pendingResponse!, originalAgedE, renewalFormat, g, renewalBefore, renewalBlockedAt);
        }
        await Rejected(Value("runtimeEFresh"));
        await Rejected(Value("runtimeEAged"));
        await Accepted("runtimeGFresh");
        await Unchanged();
        Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromMinutes(2)), "Unknown-key discovery is bounded to the initial two-minute refresh window.");
        var untilClosed = TimeSpan.FromSeconds(124) - elapsed.Elapsed;
        if (untilClosed > TimeSpan.Zero) await Task.Delay(untilClosed);
        _ = await AppendKey("runtimeF", 0, g, 12);
        await Accepted("runtimeGFresh");
        await Rejected(Value("runtimeFFresh"));
        await Accepted("runtimeGFresh");
        await Unchanged();
        Assert.That(elapsed.Elapsed - gDiscoveredAt, Is.LessThan(TimeSpan.FromMinutes(2)),
            "The entire closure probe must finish within two minutes of G discovery to distinguish an incorrectly reset window.");

        async Task ReplaceProbe(string expectedXml, string replacementXml)
        {
            await using var db = new NpgsqlConnection(connection); await db.OpenAsync();
            await using var command = db.CreateCommand(); command.CommandTimeout = 5;
            command.CommandText = "UPDATE \"DataProtectionKeys\" SET \"Xml\"=@replacement WHERE \"Id\"=@id AND \"Xml\"=@expected AND \"FriendlyName\" IS NOT DISTINCT FROM @friendly";
            command.Parameters.AddWithValue("replacement", replacementXml);
            command.Parameters.AddWithValue("id", probe.Key);
            command.Parameters.AddWithValue("expected", expectedXml);
            command.Parameters.AddWithValue("friendly", NpgsqlTypes.NpgsqlDbType.Text, (object?)probe.Value.FriendlyName ?? DBNull.Value);
            var affected = await command.ExecuteNonQueryAsync();
            if (affected == 1 && replacementXml == malformedXml) malformedInstalled = true;
            Assert.That(affected, Is.EqualTo(1), "Only the owned, unchanged revocation probe may be replaced.");
            var actual = await RuntimeKeyRecords();
            Assert.That(actual.Count, Is.EqualTo(withProbe.Count));
            foreach (var record in withProbe)
                Assert.That(actual[record.Key], Is.EqualTo(record.Key == probe.Key ? (record.Value.FriendlyName, replacementXml) : record.Value));
            Assert.That(await RuntimeApplicationSnapshot(), Is.EqualTo(appSnapshot));
        }

        string Value(string name) => config["cookies"]![name]!.GetValue<string>();
        async Task Accepted(string name)
        {
            using var response = await RawCookieRequest(CookieName + "=" + Value(name));
            Assert.That(response.Headers.Location, Is.Null);
            await AssertPage(response, 0);
            await Unchanged();
        }
        async Task Rejected(string value)
        {
            using var response = await RawCookieRequest(CookieName + "=" + value);
            await AssertCookieChallenge(response);
            await Unchanged();
        }
        async Task Unchanged()
        {
            Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot), "HTTP requests cannot modify persisted state.");
            Assert.That(await RuntimeApplicationSnapshot(), Is.EqualTo(appSnapshot));
        }
        async Task<Guid> AppendKey(string name, int activationMinutes, Guid? revoke, int totalAppends, bool keyOnly = false)
        {
            if (!keyOnly) await Unchanged();
            var beforeRecords = await RuntimeKeyRecords();
            var beforeWrite = DateTimeOffset.UtcNow;
            Guid id;
            using (var writer = ProtectionServices(false))
            {
                var manager = writer.GetRequiredService<IKeyManager>();
                var now = DateTimeOffset.UtcNow;
                id = manager.CreateNewKey(now.AddMinutes(activationMinutes), now.AddDays(6)).KeyId;
                if (revoke.HasValue) manager.RevokeKey(revoke.Value, "Synthetic external runtime revocation");
            }
            var afterWrite = DateTimeOffset.UtcNow;
            // Writer and host never share a provider or key-manager invalidation token.
            using (var issuer = ProtectionServices(false))
            {
                var savedCookies = config["cookies"]!.DeepClone();
                IssueCookies(issuer.GetRequiredService<IDataProtectionProvider>());
                var fresh = Value("admin"); var aged = Value("agedPersistent");
                Assert.That(CookieKeyId(fresh), Is.EqualTo(id));
                Assert.That(CookieKeyId(aged), Is.EqualTo(id));
                config["cookies"] = savedCookies;
                config["cookies"]![name + "Fresh"] = fresh;
                config["cookies"]![name + "Aged"] = aged;
            }
            var records = await RuntimeKeyRecords();
            Assert.That(records.Count, Is.EqualTo(baselineRecords.Count + totalAppends));
            foreach (var record in beforeRecords) Assert.That(records[record.Key], Is.EqualTo(record.Value));
            var appended = records.Where(record => !beforeRecords.ContainsKey(record.Key)).Select(record => XDocument.Parse(record.Value.Xml).Root!).ToArray();
            Assert.That(appended.Length, Is.EqualTo(revoke.HasValue ? 2 : 1));
            var keyRecord = appended.Single(record => record.Name.LocalName == "key");
            Assert.That(Guid.Parse(keyRecord.Attribute("id")!.Value), Is.EqualTo(id));
            if (revoke.HasValue)
            {
                var revocation = appended.Single(record => record.Name.LocalName == "revocation");
                Assert.That(Guid.Parse(revocation.Element("key")!.Attribute("id")!.Value), Is.EqualTo(revoke.Value));
                Assert.That(DateTimeOffset.Parse(revocation.Element("revocationDate")!.Value, System.Globalization.CultureInfo.InvariantCulture), Is.InRange(beforeWrite, afterWrite));
            }
            if (!keyOnly)
            {
                Assert.That(await RuntimeApplicationSnapshot(), Is.EqualTo(appSnapshot));
                originalSnapshot = await Snapshot();
            }
            return id;
        }
    }

    private async Task AssertInflightRenewal(HttpResponseMessage response, AuthenticationTicket original,
        TicketDataFormat format, Guid expectedKey, DateTimeOffset before, DateTimeOffset after, bool post = false)
    {
        PublicHttpContractTests.AssertCorrelation(response, "echo", post ? "admin-inflight-discovery" : "admin-inflight-renewal");
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        if (post)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET" }));
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        }
        else await AssertPage(response, 0);
        Assert.That(response.Headers.TryGetValues("Set-Cookie", out var values), Is.True);
        var cookie = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(values!.Single());
        Assert.That(cookie.Name.ToString(), Is.EqualTo(CookieName));
        Assert.That(cookie.Path.ToString(), Is.EqualTo("/passiapi"));
        Assert.That(cookie.HttpOnly, Is.True); Assert.That(cookie.Secure, Is.False);
        Assert.That(cookie.SameSite, Is.EqualTo(Microsoft.Net.Http.Headers.SameSiteMode.Lax));
        Assert.That(cookie.Domain.HasValue, Is.False); Assert.That(cookie.MaxAge, Is.Null);
        Assert.That(cookie.Extensions, Is.Empty); Assert.That(cookie.Expires.HasValue, Is.True);
        Assert.That(response.Headers.GetValues("Cache-Control"), Is.EqualTo(new[] { "no-store, no-cache" }));
        Assert.That(response.Headers.Pragma.Select(value => value.ToString()), Is.EqualTo(new[] { "no-cache" }));
        Assert.That(response.Content.Headers.Expires, Is.EqualTo(DateTimeOffset.UnixEpoch));
        Assert.That(CookieKeyId(cookie.Value.ToString()), Is.EqualTo(expectedKey));
        var renewed = format.Unprotect(cookie.Value.ToString());
        Assert.That(renewed, Is.Not.Null, "In-flight renewal must remain decryptable using real .NET protection after rotation.");
        Assert.That(renewed!.Properties.IssuedUtc, Is.Not.Null);
        Assert.That(renewed.Properties.ExpiresUtc, Is.Not.Null);
        Assert.That(renewed.Properties.IssuedUtc!.Value, Is.InRange(before.AddSeconds(-1), after));
        Assert.That(renewed.Properties.ExpiresUtc!.Value - renewed.Properties.IssuedUtc.Value,
            Is.EqualTo(original.Properties.ExpiresUtc!.Value - original.Properties.IssuedUtc!.Value));
        Assert.That(cookie.Expires, Is.EqualTo(renewed.Properties.ExpiresUtc));
        // Compare every serialized identity/claim/property/scheme field, allowing only renewed timestamps.
        original.Properties.IssuedUtc = renewed.Properties.IssuedUtc;
        original.Properties.ExpiresUtc = renewed.Properties.ExpiresUtc;
        Assert.That(TicketSerializer.Default.Serialize(renewed), Is.EqualTo(TicketSerializer.Default.Serialize(original)));
        if (post) return; // Users is still locked; only header/ticket checks may run here.
        using var replay = await RawCookieRequest(CookieName + "=" + cookie.Value);
        Assert.That(replay.Headers.Location, Is.Null);
        await AssertPage(replay, 0);
        Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot));
    }

    private async Task<Dictionary<int, (string? FriendlyName, string Xml)>> RuntimeKeyRecords()
    {
        using var db = Database();
        var records = await db.DataProtectionKeys.AsNoTracking().ToArrayAsync();
        return records.ToDictionary(key => key.Id, key => (key.FriendlyName, key.Xml!));
    }

    private async Task<string> RuntimeApplicationSnapshot()
    {
        await using var db = new NpgsqlConnection(connection); await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT jsonb_build_object(" + string.Join(",", new[] { "Users", "Devices", "Certificates", "Invitations", "Sessions", "Admins" }
            .Select(table => "'" + table + "',(SELECT coalesce(jsonb_agg(row_data ORDER BY row_data::text),'[]'::jsonb) FROM (SELECT to_jsonb(t) row_data FROM \"" + table + "\" t) rows)")) + ")::text";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes((string)(await command.ExecuteScalarAsync())!)));
    }
}
