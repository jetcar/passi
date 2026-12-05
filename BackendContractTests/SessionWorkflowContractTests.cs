using System.Net;
using System.Text.RegularExpressions;
using ConfigurationManager;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NodaTime;
using Npgsql;
using NUnit.Framework;
using RedisClient;
using Repos;

namespace BackendContractTests;

[TestFixture, NonParallelizable]
public sealed class SessionWorkflowContractTests
{
    private static string FixturePath()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "backend-contracts"))) directory = directory.Parent;
        return Path.Combine(directory?.FullName ?? throw new DirectoryNotFoundException(), "backend-contracts", "session.v1.json");
    }

    [Test, Category("SessionOffline")]
    public void SessionRecordsMatchSharedWireContract()
    {
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_EXPORT_SESSION") == "1")
        {
            Assert.That(File.Exists(FixturePath()), Is.False, "Export initializes only a missing fixture.");
            var records = new JArray();
            for (var index = 0; index < 4; index++)
            {
                var model = new SessionTempRecord
                {
                    Guid = Guid.Parse("55555555-5555-4555-8555-55555555555" + index), UserId = 101,
                    UserGuid = Guid.Parse("99999999-9999-4999-8999-999999999999"),
                    ExpirationTime = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(new[] { 0, 1200000, 1234560, 1234567 }[index]),
                    Status = index == 0 ? null : (SessionStatus)index,
                    CheckNumber = index == 0 ? null : index == 1 ? 0 : index == 2 ? 42 : 99,
                    ClientId = index == 0 ? null : "synthetic-client",
                    RandomString = index == 0 ? null : "synthetic-\"random\"\nÕun",
                    PublicCertThumbprint = index == 0 ? null : "synthetic-thumbprint",
                    CheckColor = index == 0 ? null : "blue",
                    ReturnUrl = index == 0 ? null : "https://client.example/callback?x=1&y=2",
                    ErrorMessage = index == 3 ? "synthetic error" : null,
                    Email = index == 0 ? null : "synthetic-email-hash"
                };
                var json = JsonConvert.SerializeObject(model);
                records.Add(new JObject
                {
                    ["name"] = index == 0 ? "pending-null-fields" : ((SessionStatus)index).ToString().ToLowerInvariant(),
                    ["key"] = typeof(SessionTempRecord).FullName + "." + model.Guid,
                    ["payload"] = JObject.Parse(json),
                    ["stored"] = ServiceStack.Text.JsonSerializer.SerializeToString(json)
                });
            }
            File.WriteAllText(FixturePath(), new JObject { ["schemaVersion"] = 1, ["records"] = records }.ToString(Formatting.Indented) + Environment.NewLine);
        }
        using var reader = new JsonTextReader(File.OpenText(FixturePath())) { DateParseHandling = DateParseHandling.None, CloseInput = true };
        var fixture = JObject.Load(reader);
        Assert.That((int?)fixture["schemaVersion"], Is.EqualTo(1));
        Assert.That(fixture["records"]!.Count(), Is.EqualTo(4));
        foreach (var item in fixture["records"]!)
        {
            var model = JsonConvert.DeserializeObject<SessionTempRecord>(item["payload"]!.ToString())!;
            var json = JsonConvert.SerializeObject(model);
            Assert.That(ServiceStack.Text.JsonSerializer.SerializeToString(json), Is.EqualTo((string)item["stored"]!));
            var restored = JsonConvert.DeserializeObject<SessionTempRecord>(RedisService.DecodeStoredString((string)item["stored"]!));
            Assert.That(JsonConvert.SerializeObject(restored), Is.EqualTo(json));
            Assert.That(typeof(SessionTempRecord).FullName + "." + model.Guid, Is.EqualTo((string)item["key"]!));
        }
    }

    private sealed class Scenario : IDisposable
    {
        public readonly AppSetting Settings;
        public readonly PassiDbContext Db;
        public readonly RedisService Redis;
        public readonly SessionsRepository Sessions;
        public readonly CurrentContext Actor = new();
        public readonly string Run;

        public Scenario(string phase, int timeout = 2)
        {
            if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE") != phase) Assert.Ignore("Explicit session phase required: " + phase);
            Run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_RUN_ID") ?? "";
            var postgresUrl = Environment.GetEnvironmentVariable("PASSI_CONTRACT_POSTGRES_URL");
            var redisUrl = Environment.GetEnvironmentVariable("PASSI_CONTRACT_REDIS_URL");
            Uri? pg = null, redis = null;
            if (!Regex.IsMatch(Run, "\\A[A-Za-z0-9_-]{8,40}\\z")
                || !SafeUri(postgresUrl, "postgresql", 5432, out pg)
                || !SafeUri(redisUrl, "redis", 6379, out redis)
                || pg!.AbsolutePath != "/passi_contract_" + Run.Replace('-', '_')
                || pg.UserInfo.Split(':').Length != 2 || pg.UserInfo.Split(':').Any(string.IsNullOrEmpty)
                || redis!.UserInfo != "" || (redis.AbsolutePath != "/" && redis.AbsolutePath != "/0"))
                Assert.Ignore("Session tests require both dedicated guarded loopback stores and a unique contract database/run ID.");
            var credentials = pg!.UserInfo.Split(':');
            var connection = new NpgsqlConnectionStringBuilder
            {
                Host = pg.Host, Port = pg.Port, Database = pg.AbsolutePath[1..],
                Username = Uri.UnescapeDataString(credentials[0]), Password = Uri.UnescapeDataString(credentials[1]),
                SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 30
            }.ConnectionString;
            Settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSetting:redis"] = redis!.Host, ["AppSetting:redisPort"] = redis.Port.ToString(),
                ["AppSetting:redisPassword"] = "", ["AppSetting:Timeout"] = timeout.ToString()
            }).Build()) { PrefferAppsettingFile = true };
            Db = new PassiDbContext(Settings, Actor) { _connectionString = connection };
            Redis = new RedisService(Settings);
            Sessions = new SessionsRepository(Db, Settings, Redis);
        }

        private static bool SafeUri(string? value, string scheme, int defaultPort, out Uri? uri) =>
            Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == scheme
            && uri.Port > 0 && uri.Port != defaultPort && uri.Query == "" && uri.Fragment == ""
            && IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)
            && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

        public UserDb User(string label, Guid? guid = null, bool link = true)
        {
            var name = Run + ":" + label;
            Assert.That(Db.Users.Any(u => u.EmailHash == name), Is.False, "Fresh synthetic user required.");
            var device = new DeviceDb { DeviceId = name + ":device", Platform = "contract" };
            var user = new UserDb { EmailHash = name, Guid = guid ?? Guid.NewGuid(), Device = device };
            Db.Users.Add(user);
            if (link) Db.UserDevices.Add(new UserDeviceDb { User = user, Device = device });
            Db.Certificates.Add(new CertificateDb { User = user, Thumbprint = name + ":cert", PublicCert = "synthetic-session-public" });
            Db.SaveChanges();
            return user;
        }

        public SessionTempRecord Begin(UserDb user, string random = "synthetic-random") =>
            Sessions.BeginSession(user.EmailHash, "contract-client", random, "blue", "https://client.example/callback", 42);

        public void Dispose() => Db.Dispose();
    }

    [Test, Category("SessionWorkflowDotnet")]
    public void BeginCheckCancelAndCanceledVerifyPreserveEstablishedFields()
    {
        using var s = new Scenario("SessionWorkflowDotnet");
        var user = s.User("workflow-" + Guid.NewGuid().ToString("N"));
        var otherActor = s.User("repeat-actor-" + Guid.NewGuid().ToString("N"));
        var before = DateTime.UtcNow.AddMinutes(2);
        var session = s.Begin(user);
        var after = DateTime.UtcNow.AddMinutes(2);
        Assert.That(session.Guid, Is.Not.EqualTo(Guid.Empty));
        Assert.That(session.UserId, Is.EqualTo(user.Id));
        Assert.That(session.UserGuid, Is.EqualTo(user.Guid));
        Assert.That(session.ExpirationTime, Is.InRange(before, after));
        Assert.That(session.Status, Is.Null);
        Assert.That(session.CheckNumber, Is.EqualTo(42));
        Assert.That(JsonConvert.SerializeObject(s.Sessions.CheckSessionAndReturnUser(session.Guid)), Is.EqualTo(JsonConvert.SerializeObject(session)));
        var sql = s.Db.Sessions.Single(row => row.Guid == session.Guid);
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.Null);
        Assert.That(sql.SignedHashNew, Is.Null);
        // PostgreSQL timestamps preserve microseconds, while the cache preserves .NET ticks.
        Assert.That(Math.Abs((sql.ExpirationTime - Instant.FromDateTimeUtc(session.ExpirationTime)).TotalNanoseconds), Is.LessThan(1000));
        s.Sessions.VerifySession(session.Guid, "original-signature", user.EmailHash + ":cert");
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Confirmed));
        Assert.That(sql.SignedHashNew, Is.EqualTo("original-signature"));
        var confirmedModified = sql.ModifiedTime;
        var confirmedActor = sql.ModifiedById;
        s.Actor.CurrentUserId = otherActor.Id;
        s.Sessions.VerifySession(session.Guid, "original-signature", "replacement-cache-cert");
        s.Db.Entry(sql).Reload();
        Assert.That(sql.ModifiedTime, Is.EqualTo(confirmedModified));
        Assert.That(sql.ModifiedById, Is.EqualTo(confirmedActor));
        Assert.That(s.Sessions.CheckSessionAndReturnUser(session.Guid).PublicCertThumbprint, Is.EqualTo("replacement-cache-cert"));
        s.Sessions.VerifySession(session.Guid, "original-signature", user.EmailHash + ":cert");
        using var raw = new ServiceStack.Redis.RedisClient(s.Settings["redis"], int.Parse(s.Settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + session.Guid;
        raw.Custom("PEXPIRE", key, 1000);
        s.Sessions.CancelSession(session.Guid);
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Canceled));
        Assert.That(sql.SignedHashNew, Is.EqualTo("original-signature"));
        var canceled = s.Sessions.CheckSessionAndReturnUser(session.Guid);
        Assert.That(canceled.Status, Is.EqualTo(SessionStatus.Canceled));
        Assert.That(canceled.PublicCertThumbprint, Is.EqualTo(user.EmailHash + ":cert"));
        Assert.That(canceled.ExpirationTime, Is.EqualTo(session.ExpirationTime));
        Assert.That(long.Parse(raw.Custom("PTTL", key).Text), Is.InRange(110000L, 120000L), "Cancel resets cache TTL to configured two minutes without extending embedded expiration.");
        var canceledModified = sql.ModifiedTime;
        var canceledActor = sql.ModifiedById;
        s.Actor.CurrentUserId = user.Id;
        raw.Custom("PEXPIRE", key, 1000);
        s.Sessions.CancelSession(session.Guid);
        s.Db.Entry(sql).Reload();
        Assert.That(sql.ModifiedTime, Is.EqualTo(canceledModified));
        Assert.That(sql.ModifiedById, Is.EqualTo(canceledActor));
        Assert.That(long.Parse(raw.Custom("PTTL", key).Text), Is.InRange(110000L, 120000L), "Repeated cancel resets cache TTL while unchanged SQL keeps its audit values.");
        s.Sessions.VerifySession(session.Guid, "replacement-signature", "replacement-cert");
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Canceled));
        Assert.That(sql.SignedHashNew, Is.EqualTo("original-signature"));
        Assert.That(JsonConvert.SerializeObject(s.Sessions.CheckSessionAndReturnUser(session.Guid)), Is.EqualTo(JsonConvert.SerializeObject(canceled)));
    }

    [Test, Category("SessionWorkflowDotnet")]
    public void MissingCacheLeavesSqlUntouchedAndAuthorizedLookupRequiresAllOwnershipFields()
    {
        using var s = new Scenario("SessionWorkflowDotnet");
        var user = s.User("missing-" + Guid.NewGuid().ToString("N"));
        var other = s.User("other-" + Guid.NewGuid().ToString("N"));
        var sql = new SimpleSessionDb { Guid = Guid.NewGuid(), User = user, Status = SessionStatus.Error,
            SignedHashNew = "preserved", ExpirationTime = SystemClock.Instance.GetCurrentInstant() + Duration.FromMinutes(2) };
        s.Db.Sessions.Add(sql);
        s.Db.SaveChanges();
        s.Db.Entry(sql).Reload();
        var modified = sql.ModifiedTime;
        Assert.That(s.Sessions.CheckSessionAndReturnUser(sql.Guid), Is.Null);
        s.Sessions.CancelSession(sql.Guid);
        s.Sessions.VerifySession(sql.Guid, "replacement", "replacement-cert");
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Error));
        Assert.That(sql.SignedHashNew, Is.EqualTo("preserved"));
        Assert.That(sql.ModifiedTime, Is.EqualTo(modified));
        Assert.That(s.Sessions.GetAuthorizedSession(sql.Guid, user.EmailHash + ":cert", user.EmailHash)!.Guid, Is.EqualTo(sql.Guid));
        Assert.That(s.Sessions.GetAuthorizedSession(sql.Guid, other.EmailHash + ":cert", other.EmailHash), Is.Null);
        Assert.That(s.Sessions.GetAuthorizedSession(sql.Guid, user.EmailHash + ":cert", other.EmailHash), Is.Null);
        Assert.That(s.Sessions.GetAuthorizedSession(sql.Guid, "missing-thumbprint", user.EmailHash), Is.Null);
        Assert.That(s.Sessions.GetCertificate(user.EmailHash, user.EmailHash + ":cert")!.UserId, Is.EqualTo(user.Id));
        Assert.That(s.Sessions.GetCertificate(other.EmailHash, user.EmailHash + ":cert"), Is.Null);
    }

    [Test, Category("SessionWorkflowDotnet")]
    public void ActiveSelectionUsesLinksStatusBoundaryAndDoesNotFallBackWhenNewestCacheIsMissing()
    {
        using var s = new Scenario("SessionWorkflowDotnet");
        var user = s.User("active-" + Guid.NewGuid().ToString("N"));
        var primaryOnly = s.User("primary-" + Guid.NewGuid().ToString("N"), link: false);
        s.Begin(primaryOnly);
        var boundary = Instant.FromUtc(2030, 1, 1, 0, 0);
        var start = Instant.FromUtc(2029, 1, 1, 0, 0);
        SimpleSessionDb Add(int order, SessionStatus? status, Instant expiry, bool cached)
        {
            var row = new SimpleSessionDb { Guid = Guid.NewGuid(), User = user, Status = status, ExpirationTime = expiry };
            s.Db.Sessions.Add(row);
            s.Db.SaveChanges();
            // Creation ordering is persisted fixture data; SaveChanges normally stamps current time.
            s.Db.Database.ExecuteSqlInterpolated($"UPDATE \"Sessions\" SET \"CreationTime\"={start + Duration.FromSeconds(order)} WHERE \"Guid\"={row.Guid}");
            if (cached) s.Redis.Add(row.Guid.ToString(), new SessionTempRecord { Guid = row.Guid, UserId = user.Id, UserGuid = user.Guid, Status = status, ExpirationTime = expiry.ToDateTimeUtc() }, TimeSpan.FromMinutes(2));
            return row;
        }
        var pending = Add(1, null, boundary, true);
        Assert.That(s.Sessions.GetActiveSession(user.Device.DeviceId, boundary)!.Guid, Is.EqualTo(pending.Guid));
        var error = Add(2, SessionStatus.Error, boundary, true);
        Add(3, SessionStatus.Confirmed, boundary + Duration.FromDays(1), true);
        Add(4, SessionStatus.Canceled, boundary + Duration.FromDays(1), true);
        Add(5, null, boundary - Duration.FromMilliseconds(1), true);
        Assert.That(s.Sessions.GetActiveSession(user.Device.DeviceId, boundary)!.Guid, Is.EqualTo(error.Guid));
        Assert.That(s.Sessions.GetActiveSession(primaryOnly.Device.DeviceId, Instant.FromUnixTimeSeconds(0)), Is.Null);
        Add(6, null, boundary, false);
        Assert.That(s.Sessions.GetActiveSession(user.Device.DeviceId, boundary), Is.Null);
    }

    [Test, Category("SessionWorkflowDotnet")]
    public void SqlFailureShowsVerifyAndCancelHaveDifferentCrossStoreOrdering()
    {
        using var s = new Scenario("SessionWorkflowDotnet");
        var user = s.User("failure-" + Guid.NewGuid().ToString("N"));
        var session = s.Begin(user);
        s.Sessions.VerifySession(session.Guid, "preserved-signature", user.EmailHash + ":cert");
        var sql = s.Db.Sessions.Single(row => row.Guid == session.Guid);
        s.Db.Entry(sql).Reload();
        var beforeModified = sql.ModifiedTime;
        var beforeCache = JsonConvert.SerializeObject(s.Sessions.CheckSessionAndReturnUser(session.Guid));
        Assert.That(s.Db.Users.Any(u => u.Id == long.MinValue), Is.False);
        s.Actor.CurrentUserId = long.MinValue; // deliberate nonexistent synthetic audit actor
        var verifyError = Assert.Throws<DbUpdateException>(() => s.Sessions.VerifySession(session.Guid, "rejected-signature", "rejected-cert"));
        Assert.That(verifyError!.InnerException, Is.TypeOf<PostgresException>());
        Assert.That(((PostgresException)verifyError.InnerException!).SqlState, Is.EqualTo("23503"));
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Confirmed));
        Assert.That(sql.SignedHashNew, Is.EqualTo("preserved-signature"));
        Assert.That(sql.ModifiedTime, Is.EqualTo(beforeModified));
        Assert.That(JsonConvert.SerializeObject(s.Sessions.CheckSessionAndReturnUser(session.Guid)), Is.EqualTo(beforeCache));
        var cancelError = Assert.Throws<DbUpdateException>(() => s.Sessions.CancelSession(session.Guid));
        Assert.That(((PostgresException)cancelError!.InnerException!).SqlState, Is.EqualTo("23503"));
        s.Db.Entry(sql).Reload();
        Assert.That(sql.Status, Is.EqualTo(SessionStatus.Confirmed));
        Assert.That(sql.SignedHashNew, Is.EqualTo("preserved-signature"));
        Assert.That(sql.ModifiedTime, Is.EqualTo(beforeModified));
        var cache = s.Sessions.CheckSessionAndReturnUser(session.Guid);
        Assert.That(cache.Status, Is.EqualTo(SessionStatus.Canceled));
        Assert.That(cache.PublicCertThumbprint, Is.EqualTo(user.EmailHash + ":cert"));
    }

    [Test, Category("SessionWorkflowDotnet")]
    public void SyncAccountsRequiresRequestedAccountGuidAndExplicitDeviceLink()
    {
        using var s = new Scenario("SessionWorkflowDotnet");
        var linked = s.User("sync-linked-" + Guid.NewGuid().ToString("N"));
        var primaryOnly = s.User("sync-primary-" + Guid.NewGuid().ToString("N"), link: false);
        var shared = s.User("sync-shared-" + Guid.NewGuid().ToString("N"));
        s.Db.UserDevices.Add(new UserDeviceDb { User = shared, Device = linked.Device });
        s.Db.SaveChanges();
        var requested = new List<string> { linked.Guid.ToString(), shared.Guid.ToString(), primaryOnly.Guid.ToString(), Guid.NewGuid().ToString() };
        Assert.That(s.Sessions.SyncAccounts(requested, linked.Device.DeviceId).Select(u => u.Guid), Is.EquivalentTo(new[] { linked.Guid, shared.Guid }));
        Assert.That(s.Sessions.SyncAccounts([linked.Guid.ToString()], linked.Device.DeviceId).Select(u => u.Guid), Is.EqualTo(new[] { linked.Guid }));
        Assert.That(s.Sessions.SyncAccounts(requested, primaryOnly.Device.DeviceId), Is.Empty);
        Assert.That(s.Sessions.SyncAccounts([], linked.Device.DeviceId), Is.Empty);
    }

    [Test, Category("SessionSeedDotnet")]
    public void SeedRealDotnetSessionAndRustOwner()
    {
        using var s = new Scenario("SessionSeedDotnet", 10);
        var dotnet = s.User("session-dotnet", Guid.Parse("33333333-3333-4333-8333-333333333333"));
        s.User("session-rust", Guid.Parse("44444444-4444-4444-8444-444444444444"));
        var session = s.Begin(dotnet, "dotnet-random");
        Assert.That(s.Sessions.CheckSessionAndReturnUser(session.Guid)!.RandomString, Is.EqualTo("dotnet-random"));
    }

    [Test, Category("SessionVerifyRust")]
    public void RealDotnetRepositoryReadsSessionsWrittenAndUpdatedByRust()
    {
        using var s = new Scenario("SessionVerifyRust", 10);
        foreach (var direction in new[] { "dotnet", "rust" })
        {
            var email = s.Run + ":session-" + direction;
            var user = s.Db.Users.Single(u => u.EmailHash == email);
            var sql = s.Db.Sessions.Single(row => row.UserId == user.Id);
            var cached = s.Sessions.CheckSessionAndReturnUser(sql.Guid);
            Assert.That(cached, Is.Not.Null);
            Assert.That(cached.Guid, Is.EqualTo(sql.Guid));
            Assert.That(cached.UserId, Is.EqualTo(user.Id));
            Assert.That(cached.UserGuid, Is.EqualTo(user.Guid));
            Assert.That(cached.Email, Is.EqualTo(email));
            Assert.That(cached.ClientId, Is.EqualTo("contract-client"));
            Assert.That(cached.RandomString, Is.EqualTo(direction + "-random"));
            Assert.That(cached.CheckColor, Is.EqualTo("blue"));
            Assert.That(cached.CheckNumber, Is.EqualTo(42));
            Assert.That(cached.ReturnUrl, Is.EqualTo("https://client.example/callback"));
            Assert.That(cached.PublicCertThumbprint, Is.EqualTo(email + ":cert"));
            Assert.That(cached.Status, Is.EqualTo(SessionStatus.Confirmed));
            Assert.That(sql.Status, Is.EqualTo(SessionStatus.Confirmed));
            Assert.That(sql.SignedHashNew, Is.EqualTo("synthetic-rust-session-signature"));
            Assert.That(Math.Abs((sql.ExpirationTime - Instant.FromDateTimeUtc(cached.ExpirationTime)).TotalNanoseconds), Is.LessThan(1000));
            Assert.That(s.Sessions.GetAuthorizedSession(sql.Guid, email + ":cert", email)!.Guid, Is.EqualTo(sql.Guid));
        }
    }
}
