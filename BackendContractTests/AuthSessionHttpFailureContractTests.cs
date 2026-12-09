using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    // Both targets receive the same real Redis corruption. Only runtime-specific
    // exception wording is normalized; the envelope and all persistent state are exact.
    [TestCase("check")]
    [TestCase("Cancel")]
    public async Task CorruptSessionPayloadReturnsErrorEnvelopeWithoutMutation(string action)
    {
        var session = Seed(SessionStatus.Confirmed);
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + session.Guid;
        // Correct outer JSON-string layer, deliberately truncated inner object.
        var corrupt = Newtonsoft.Json.JsonConvert.SerializeObject("{");
        var original = raw.GetValue(key);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var originalTtl = long.Parse(raw.Custom("PTTL", key).Text);
        Assert.That(original, Is.Not.Null.And.Not.Empty);
        Assert.That(originalTtl, Is.GreaterThan(0));
        try
        {
            raw.Custom("SET", key, corrupt, "PX", 60000);
            var before = PersistentSessionSnapshot(session.Guid);
    
            using var response = await Request("/passiapi/api/Auth/" + action + "?sessionId=" + session.Guid);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.That(body.RootElement.EnumerateObject().Select(property => property.Name),
                Is.EquivalentTo(new[] { "Data", "Succeeded", "errors" }));
            Assert.That(body.RootElement.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(body.RootElement.GetProperty("Succeeded").GetBoolean(), Is.False);
            var error = body.RootElement.GetProperty("errors").GetString();
            Assert.That(error, Is.Not.Null.And.Not.Empty);
            Assert.That(error, Does.Not.Contain(session.RandomString));
            Assert.That(error, Does.Not.Contain(session.PublicCertThumbprint));
            Assert.That(error, Does.Not.Contain("synthetic-preserved-signature"));
            Assert.That(error, Does.Not.Contain(new Npgsql.NpgsqlConnectionStringBuilder(connection).Password!));
            TestContext.Progress.WriteLine("Observed cache decoding error: " + error);
    
            Assert.That(raw.GetValue(key), Is.EqualTo(corrupt), "Failed decoding must not rewrite the cache.");
            var remaining = long.Parse(raw.Custom("PTTL", key).Text);
            Assert.That(remaining, Is.InRange(1L, 60000L), "Failed decoding must not refresh the original TTL.");
            Assert.That(PersistentSessionSnapshot(session.Guid), Is.EqualTo(before), "No SQL fields may change.");
        }
        finally
        {
            // Restore the synthetic fixture even when an assertion fails, so later
            // real-store tests can scan session keys safely. Do not extend its lifetime.
            var remainingTtl = Math.Max(1L, originalTtl - elapsed.ElapsedMilliseconds);
            raw.Custom("SET", key, original, "PX", remainingTtl);
        }
    }

    private object PersistentSessionSnapshot(Guid guid)
    {
        using var db = Database();
        return db.Sessions.AsNoTracking().Where(session => session.Guid == guid).Select(session => new
        {
            session.Guid, session.UserId, session.Status, session.SignedHashNew,
            session.CreationTime, session.ModifiedTime, session.ModifiedById, session.ExpirationTime
        }).Single();
    }
}


