using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NUnit.Framework;
using OpenIDC.Models;
using OpenIDC.Services;

namespace BackendContractTests;

// Deliberately separate: no OidcClientsHttp category, inheritance, or external target.
// This deterministically guards the .NET race fix; it is not a shared parity test.
[TestFixture, NonParallelizable, Category("OidcClientsReferenceRace")]
public sealed class OidcClientsReferenceRaceTests
{
    private readonly OidcClientsHttpContractTests reference = new();
    [OneTimeSetUp]
    public async Task Start()
    {
        Assert.That(Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL"), Is.Null.Or.Empty,
            "Reference-only race must never target an external implementation.");
        await reference.Start();
    }
    [OneTimeTearDown] public Task Stop() => reference.Stop();
    [TestCase("rotate-first")][TestCase("update-first")]
    public Task ConcurrentUpdateAndRotationPreserveBothChanges(string first) => reference.ObserveUpdateSecretRaceRegression(first);
}

public sealed partial class OidcClientsHttpContractTests
{
    private sealed record BlockedReferenceWrite(int Pid, string Query, string WaitEvent);
    private static async Task<List<BlockedReferenceWrite>> WaitForReferenceWrites(NpgsqlConnection observer, int guardPid, int count)
    {
        const string sql = """
            WITH RECURSIVE blocked(pid) AS (
                SELECT a.pid FROM pg_stat_activity a WHERE @guard = ANY(pg_blocking_pids(a.pid))
                UNION
                SELECT a.pid FROM pg_stat_activity a JOIN blocked b ON b.pid = ANY(pg_blocking_pids(a.pid))
            )
            SELECT a.pid, a.query, a.wait_event
            FROM pg_stat_activity a JOIN blocked b USING(pid)
            WHERE a.datname = current_database()
              AND a.query LIKE 'UPDATE "RegisteredClients" SET%'
              AND a.wait_event_type = 'Lock'
            ORDER BY a.pid
            """;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            await using var command = new NpgsqlCommand(sql, observer); command.Parameters.AddWithValue("guard", guardPid);
            var writes = new List<BlockedReferenceWrite>();
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) writes.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            if (writes.Count >= count) return writes;
            await Task.Delay(25);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException($"Did not observe {count} .NET UPDATE backends blocked behind the fixture-owned row lock.");
    }

    internal async Task ObserveUpdateSecretRaceRegression(string first)
    {
        Assert.That(CallerAllowed, Is.True, "Reference diagnostic requires a trusted synthetic caller.");
        var evidencePath = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG"))!, "registered-client-reference-race-" + first + ".json");
        var attempts = new List<object>();
        // Both pre-write reads complete behind the row lock, in each requested queue order.
        // Correctness must not depend on PostgreSQL's eventual wake-up order.
        const int attempt = 1;
        {
            var owner = NewOwner(); var original = Seed(owner, 1).Single();
            var oldSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            original.ClientSecretHash = ClientSecretHasher.Hash(oldSecret);
            using (var seedDb = Database()) { seedDb.RegisteredClients.Single(c => c.Id == original.Id).ClientSecretHash = original.ClientSecretHash; seedDb.SaveChanges(); }
            var stable = SnapshotExcept(original.ClientId); var before = DateTime.UtcNow;
            using var guardDb = Database(); using var observerDb = Database();
            var guard = (NpgsqlConnection)guardDb.Database.GetDbConnection(); var observer = (NpgsqlConnection)observerDb.Database.GetDbConnection();
            await guard.OpenAsync(); await observer.OpenAsync();
            await using var transaction = await guard.BeginTransactionAsync();
            int guardPid;
            await using (var pid = new NpgsqlCommand("SELECT pg_backend_pid()", guard, transaction)) guardPid = (int)(await pid.ExecuteScalarAsync())!;
            await using (var rowLock = new NpgsqlCommand("SELECT \"Id\" FROM \"RegisteredClients\" WHERE \"Id\" = @id FOR UPDATE", guard, transaction))
            { rowLock.Parameters.AddWithValue("id", original.Id); Assert.That(await rowLock.ExecuteScalarAsync(), Is.EqualTo(original.Id)); }

            Task<HttpResponseMessage>? rotation = null, update = null;
            if (first == "rotate-first") rotation = RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
            else update = UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody("race-updated", ["https://client.example/race-updated"]));
            List<BlockedReferenceWrite> firstWrites = [], bothWrites = [];
            Exception? coordinationFailure = null;
            try
            {
                firstWrites = await WaitForReferenceWrites(observer, guardPid, 1);
                if (rotation == null) rotation = RotateRaw(Token(Claims(owner, Caller)), original.ClientId);
                else update = UpdateRaw(Token(Claims(owner, Caller)), original.ClientId, UpdateBody("race-updated", ["https://client.example/race-updated"]));
                bothWrites = await WaitForReferenceWrites(observer, guardPid, 2);
            }
            catch (Exception error) { coordinationFailure = error; }
            finally { await transaction.CommitAsync(); } // Releases a read lock; no fixture deletion or rollback cleanup.

            using var rotationResponse = rotation == null ? null : await rotation;
            using var updateResponse = update == null ? null : await update;
            var rotationText = rotationResponse == null ? null : await rotationResponse.Content.ReadAsStringAsync();
            var updateText = updateResponse == null ? null : await updateResponse.Content.ReadAsStringAsync();
            if (coordinationFailure != null)
            {
                attempts.Add(new { attempt, queueOrder = first, original.ClientId, guardPid, firstWrites, bothWrites, coordinationError = coordinationFailure.ToString(), rotationStatus = rotationResponse == null ? (int?)null : (int)rotationResponse.StatusCode, updateStatus = updateResponse == null ? (int?)null : (int)updateResponse.StatusCode });
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(attempts, new JsonSerializerOptions { WriteIndented = true }));
                Assert.Fail(coordinationFailure.Message);
            }
            Assert.That(rotationResponse!.StatusCode, Is.EqualTo(HttpStatusCode.OK), rotationText);
            Assert.That(updateResponse!.StatusCode, Is.EqualTo(HttpStatusCode.OK), updateText);
            using var rotationJson = JsonDocument.Parse(rotationText!); using var updateJson = JsonDocument.Parse(updateText!);
            var rotated = rotationJson.RootElement; var updated = updateJson.RootElement;
            foreach (var dto in new[] { rotated, updated })
            {
                Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "clientId", "displayName", "clientType", "redirectUris", "createdAt", "clientSecret" }));
                Assert.That(dto.GetProperty("clientId").GetString(), Is.EqualTo(original.ClientId)); Assert.That(dto.GetProperty("clientType").GetString(), Is.EqualTo(original.ClientType));
                Assert.That(dto.GetProperty("createdAt").GetString(), Is.EqualTo(JsonSerializer.Serialize(original.CreatedAt).Trim('"')));
            }
            Assert.That(rotated.GetProperty("displayName").GetString(), Is.EqualTo(original.DisplayName));
            Assert.That(rotated.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(original.RedirectUris));
            Assert.That(updated.GetProperty("displayName").GetString(), Is.EqualTo("race-updated"));
            Assert.That(updated.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "https://client.example/race-updated" }));
            Assert.That(updated.GetProperty("clientSecret").ValueKind, Is.EqualTo(JsonValueKind.Null));
            var newSecret = rotated.GetProperty("clientSecret").GetString()!; Assert.That(newSecret, Does.Match("^[A-Za-z0-9_-]{43}$"));
            var newHash = ClientSecretHasher.Hash(newSecret); Assert.That(newHash, Is.Not.EqualTo(original.ClientSecretHash));
            using var readDb = Database(); var final = readDb.RegisteredClients.AsNoTracking().Single(c => c.Id == original.Id);
            Assert.That(final.ClientId, Is.EqualTo(original.ClientId)); Assert.That(final.OwnerSubject, Is.EqualTo(original.OwnerSubject));
            Assert.That(final.ClientType, Is.EqualTo(original.ClientType)); Assert.That(final.CreatedAt, Is.EqualTo(original.CreatedAt));
            Assert.That(final.UpdatedAt, Is.InRange(new DateTime(before.Ticks - before.Ticks % 10, DateTimeKind.Utc), DateTime.UtcNow));
            var combined = final.DisplayName == "race-updated" && final.RedirectUris.SequenceEqual(new[] { "https://client.example/race-updated" }) && final.ClientSecretHash == newHash;
            attempts.Add(new
            {
                attempt, queueOrder = first, original.ClientId, guardPid, firstWrites, bothWrites,
                rotationStatus = (int)rotationResponse.StatusCode, updateStatus = (int)updateResponse.StatusCode,
                previousHash = original.ClientSecretHash, returnedSecretHash = newHash, finalHash = final.ClientSecretHash,
                final.DisplayName, final.RedirectUris, final.UpdatedAt, combined,
                previousSecretMatchesFinalHash = ClientSecretHasher.Verify(oldSecret, final.ClientSecretHash),
                returnedSecretMatchesFinalHash = ClientSecretHasher.Verify(newSecret, final.ClientSecretHash)
            });
            File.WriteAllText(evidencePath, JsonSerializer.Serialize(attempts, new JsonSerializerOptions { WriteIndented = true }));
            Assert.That(combined, Is.True, "Final row must preserve the metadata update AND the returned rotated secret hash; evidence: " + evidencePath);
            Assert.That(SnapshotExcept(original.ClientId), Is.EqualTo(stable));
            Assert.That(ClientSecretHasher.Verify(oldSecret, final.ClientSecretHash), Is.False);
            Assert.That(ClientSecretHasher.Verify(newSecret, final.ClientSecretHash), Is.True);
        }
        TestContext.Progress.WriteLine("Retained .NET-only race evidence: " + evidencePath);
    }
}
