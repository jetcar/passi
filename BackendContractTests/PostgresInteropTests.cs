using System.Net;
using System.Text.RegularExpressions;
using ConfigurationManager;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NodaTime;
using Npgsql;
using NUnit.Framework;
using Repos;

namespace BackendContractTests;

// Dedicated, disposable-by-the-caller database only. Tests never DROP, DELETE or
// truncate data. Real migration Up methods initialize an explicitly fresh database.
[TestFixture, NonParallelizable]
public sealed class PostgresInteropTests
{
    private static readonly string[] Tables = ["Certificates", "Devices", "Sessions", "UserDevices", "Users"];
    private static string Root()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "backend-contracts"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Compatibility fixtures not found.");
    }
    private static string FixturePath => Path.Combine(Root(), "backend-contracts", "postgres-schema.v1.json");
    private static PassiDbContext Context(string connection, long? actor = null) => new(
        new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build())
        { PrefferAppsettingFile = true }, new CurrentContext { CurrentUserId = actor }) { _connectionString = connection };

    private static JObject Schema(PassiDbContext db)
    {
        var model = db.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        return new JObject
        {
            ["schemaVersion"] = 1,
            ["scope"] = "five-auth-persistence-tables",
            ["tables"] = new JArray(model.Tables.Where(t => Tables.Contains(t.Name)).OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new JObject
            {
                ["name"] = t.Name,
                ["columns"] = new JArray(t.Columns.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => new JObject
                {
                    ["name"] = c.Name, ["type"] = c.StoreType, ["nullable"] = c.IsNullable,
                    ["identityByDefault"] = c.PropertyMappings.Any(m => m.Property.GetValueGenerationStrategy().ToString() == "IdentityByDefaultColumn")
                })),
                ["primaryKey"] = new JObject { ["name"] = t.PrimaryKey!.Name, ["columns"] = new JArray(t.PrimaryKey.Columns.Select(c => c.Name)) },
                ["indexes"] = new JArray(t.Indexes.OrderBy(i => i.Name, StringComparer.Ordinal).Select(i => new JObject
                {
                    ["name"] = i.Name, ["columns"] = new JArray(i.Columns.Select(c => c.Name)), ["unique"] = i.IsUnique
                })),
                ["foreignKeys"] = new JArray(t.ForeignKeyConstraints.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => new JObject
                {
                    ["name"] = f.Name, ["columns"] = new JArray(f.Columns.Select(c => c.Name)),
                    ["principalTable"] = f.PrincipalTable.Name, ["principalColumns"] = new JArray(f.PrincipalColumns.Select(c => c.Name)),
                    ["onDelete"] = f.OnDeleteAction.ToString()
                }))
            }))
        };
    }

    [Test, Category("PostgresSchemaOffline")]
    public void EfModelMatchesCheckedInSchema()
    {
        // Model construction does not open this deliberately unusable connection.
        using var db = Context("Host=127.0.0.1;Port=1;Database=offline_model;Username=offline;Password=offline");
        var actual = Schema(db);
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_EXPORT_SCHEMA") == "1")
        {
            if (File.Exists(FixturePath)) Assert.Fail("Schema export only initializes a missing fixture; review changes explicitly.");
            File.WriteAllText(FixturePath, actual.ToString(Formatting.Indented) + Environment.NewLine);
        }
        Assert.That(JToken.DeepEquals(actual, JObject.Parse(File.ReadAllText(FixturePath))), Is.True, "Current EF model differs from checked-in PostgreSQL contract.");
    }

    private static (string Connection, string Run) Settings()
    {
        var run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_RUN_ID") ?? "";
        var url = Environment.GetEnvironmentVariable("PASSI_CONTRACT_POSTGRES_URL");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "postgresql"
            || uri.Port <= 0 || uri.Port == 5432 || uri.Query != "" || uri.Fragment != ""
            || !IPAddress.TryParse(uri.Host, out var address) || !IPAddress.IsLoopback(address)
            || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !Regex.IsMatch(run, "\\A[A-Za-z0-9_-]{8,40}\\z")
            || uri.AbsolutePath != "/passi_contract_" + run.Replace('-', '_')
            || uri.UserInfo.Split(':').Length != 2)
            Assert.Ignore("PostgreSQL interop requires explicit dedicated IPv4 loopback non5432 port, unique run ID (8-40 safe chars), and database passi_contract_{RUN with hyphens replaced by underscores}.");
        var credentials = uri!.UserInfo.Split(':');
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host, Port = uri.Port, Database = uri.AbsolutePath[1..],
            Username = Uri.UnescapeDataString(credentials[0]), Password = Uri.UnescapeDataString(credentials[1]),
            SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 30
        };
        return (builder.ConnectionString, run);
    }

    private static void Phase(string phase)
    {
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE") != phase) Assert.Ignore("Set PASSI_CONTRACT_PHASE=" + phase + " through explicit interop orchestration.");
    }

    [Test, Category("PostgresLocal")]
    public void MigrateFreshDatabaseAndVerifySchema()
    {
        var (connection, _) = Settings();
        using var raw = new NpgsqlConnection(connection);
        raw.Open();
        using (var check = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema='public'", raw))
            Assert.That((long)check.ExecuteScalar()!, Is.Zero, "Fresh database required; existing schemas are never migrated by this test.");
        using var db = Context(connection);
        db.Database.Migrate();
        Assert.That(db.Database.GetPendingMigrations(), Is.Empty);
        AssertCatalog(raw, Schema(db));
    }

    [Test, Category("PgSeedDotnet")]
    public void SeedDotnetAndVerifyAuditUpdates()
    {
        Phase("PgSeedDotnet");
        var (connection, run) = Settings();
        using (var db = Context(connection))
        {
            Assert.That(db.Users.Any(), Is.False, "A fresh migrated contract database is required; existing users are never overwritten.");
            var user = new UserDb { EmailHash = run + ":dotnet", Guid = Guid.Parse("11111111-1111-4111-8111-111111111111") };
            var device = new DeviceDb { DeviceId = run + ":dotnet:device", Platform = "contract", NotificationToken = run + ":dotnet:push" };
            user.Device = device;
            db.Users.Add(user);
            db.UserDevices.Add(new UserDeviceDb { User = user, Device = device });
            db.Certificates.Add(new CertificateDb { User = user, Thumbprint = run + ":dotnet:cert", PublicCert = "synthetic-public-dotnet" });
            db.Sessions.Add(new SimpleSessionDb
            {
                Guid = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), User = user,
                ExpirationTime = Instant.FromUtc(2030, 1, 2, 3, 4, 5) + Duration.FromNanoseconds(123456000)
            });
            db.SaveChanges();
        }
        using (var db = Context(connection))
        {
            var user = db.Users.Single(u => u.EmailHash == run + ":dotnet");
            using var update = Context(connection, user.Id);
            var device = update.Devices.Single(d => d.DeviceId == run + ":dotnet:device");
            var session = update.Sessions.Single(s => s.UserId == user.Id);
            var created = device.CreationTime;
            device.NotificationToken = run + ":dotnet:push:updated";
            session.Status = SessionStatus.Confirmed;
            session.SignedHashNew = "synthetic-dotnet-signature";
            update.SaveChanges();
            Assert.That(device.CreationTime, Is.EqualTo(created));
        }
        VerifyRows(connection, run, "dotnet");
    }

    [Test, Category("PgVerifyRust")]
    public void DotnetReadsRustPersistenceAndAuditFields()
    {
        Phase("PgVerifyRust");
        var (connection, run) = Settings();
        VerifyRows(connection, run, "rust");
        VerifyRows(connection, run, "dotnet");
    }

    private static void VerifyRows(string connection, string run, string direction)
    {
        using var db = Context(connection);
        var user = db.Users.Single(u => u.EmailHash == run + ":" + direction);
        var device = db.Devices.Single(d => d.DeviceId == run + ":" + direction + ":device");
        var link = db.UserDevices.Single(l => l.UserId == user.Id && l.DeviceId == device.Id);
        var cert = db.Certificates.Single(c => c.UserId == user.Id);
        var session = db.Sessions.Single(s => s.UserId == user.Id);
        Assert.That(user.Guid, Is.EqualTo(Guid.Parse(direction == "dotnet" ? "11111111-1111-4111-8111-111111111111" : "22222222-2222-4222-8222-222222222222")));
        Assert.That(session.Guid, Is.EqualTo(Guid.Parse(direction == "dotnet" ? "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" : "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")));
        Assert.That(user.DeviceId, Is.EqualTo(device.Id));
        Assert.That(device.Platform, Is.EqualTo("contract"));
        Assert.That(device.NotificationToken, Is.EqualTo(run + ":" + direction + ":push:updated"));
        Assert.That(cert.Thumbprint, Is.EqualTo(run + ":" + direction + ":cert"));
        Assert.That(cert.PublicCert, Is.EqualTo("synthetic-public-" + direction));
        Assert.That(cert.PrivateCert, Is.Null);
        Assert.That(cert.ParentCertId, Is.Null);
        Assert.That(cert.ParentCertSignature, Is.Null);
        Assert.That(session.Status, Is.EqualTo(SessionStatus.Confirmed));
        Assert.That(session.SignedHashNew, Is.EqualTo("synthetic-" + direction + "-signature"));
        Assert.That(session.ExpirationTime, Is.EqualTo(Instant.FromUtc(2030, 1, 2, 3, 4, 5) + Duration.FromNanoseconds(123456000)));
        foreach (var row in new BaseModel[] { user, device, link, cert, session })
        {
            Assert.That(row.CreationTime, Is.GreaterThan(Instant.FromUtc(2026, 1, 1, 0, 0)));
            Assert.That(row.CreationTime, Is.LessThanOrEqualTo(SystemClock.Instance.GetCurrentInstant() + Duration.FromSeconds(5)));
            Assert.That(row.ModifiedTime, Is.Not.Null);
            if (ReferenceEquals(row, device) || ReferenceEquals(row, session))
                Assert.That(row.ModifiedTime, Is.GreaterThanOrEqualTo(row.CreationTime));
            else
                // Production SaveChanges assigns ModifiedTime just before CreationTime.
                Assert.That(Math.Abs((row.ModifiedTime!.Value - row.CreationTime).TotalMilliseconds), Is.LessThan(100));
        }
        Assert.That(device.ModifiedById, Is.EqualTo(user.Id));
        Assert.That(session.ModifiedById, Is.EqualTo(user.Id));
        Assert.That(user.ModifiedById, Is.Null);
        Assert.That(link.ModifiedById, Is.Null);
        Assert.That(cert.ModifiedById, Is.Null);
    }

    private static void AssertCatalog(NpgsqlConnection connection, JObject schema)
    {
        foreach (var table in schema["tables"]!)
        {
            var name = (string)table["name"]!;
            using var columns = new NpgsqlCommand("SELECT a.attname, pg_catalog.format_type(a.atttypid,a.atttypmod), NOT a.attnotnull, a.attidentity='d' FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relname=@table AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attname COLLATE \"C\"", connection);
            columns.Parameters.AddWithValue("table", name);
            var actualColumns = new JArray();
            using (var reader = columns.ExecuteReader()) while (reader.Read()) actualColumns.Add(new JObject { ["name"] = reader.GetString(0), ["type"] = reader.GetString(1), ["nullable"] = reader.GetBoolean(2), ["identityByDefault"] = reader.GetBoolean(3) });
            Assert.That(JToken.DeepEquals(actualColumns, table["columns"]), Is.True, name + " column catalog mismatch: " + actualColumns);
            using var constraints = new NpgsqlCommand("SELECT con.conname, con.contype::text, ARRAY(SELECT a.attname::text FROM unnest(con.conkey) WITH ORDINALITY k(num,ord) JOIN pg_attribute a ON a.attrelid=con.conrelid AND a.attnum=k.num ORDER BY k.ord), p.relname, ARRAY(SELECT a.attname::text FROM unnest(con.confkey) WITH ORDINALITY k(num,ord) JOIN pg_attribute a ON a.attrelid=con.confrelid AND a.attnum=k.num ORDER BY k.ord), con.confdeltype::text FROM pg_constraint con JOIN pg_class c ON c.oid=con.conrelid LEFT JOIN pg_class p ON p.oid=con.confrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relname=@table AND con.contype IN ('p','f') ORDER BY con.conname COLLATE \"C\"", connection);
            constraints.Parameters.AddWithValue("table", name);
            var actualForeign = new JArray();
            var primaryKeysFound = 0;
            using (var reader = constraints.ExecuteReader()) while (reader.Read())
            {
                var key = new JObject { ["name"] = reader.GetString(0), ["columns"] = new JArray(reader.GetFieldValue<string[]>(2)) };
                if (reader.GetString(1) == "p")
                {
                    primaryKeysFound++;
                    Assert.That(JToken.DeepEquals(key, table["primaryKey"]), Is.True, name + " primary key mismatch");
                }
                else
                {
                    key["principalTable"] = reader.GetString(3);
                    key["principalColumns"] = new JArray(reader.GetFieldValue<string[]>(4));
                    key["onDelete"] = reader.GetString(5) switch { "a" => "NoAction", "r" => "Restrict", "c" => "Cascade", "n" => "SetNull", "d" => "SetDefault", _ => throw new InvalidDataException("Unknown FK action") };
                    actualForeign.Add(key);
                }
            }
            Assert.That(primaryKeysFound, Is.EqualTo(1), name + " must have exactly one primary key");
            Assert.That(JToken.DeepEquals(actualForeign, table["foreignKeys"]), Is.True, name + " foreign key mismatch");
            using var indexes = new NpgsqlCommand("SELECT idx.relname, ARRAY(SELECT a.attname::text FROM unnest(i.indkey) WITH ORDINALITY k(num,ord) JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=k.num ORDER BY k.ord), i.indisunique FROM pg_index i JOIN pg_class c ON c.oid=i.indrelid JOIN pg_class idx ON idx.oid=i.indexrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relname=@table AND NOT i.indisprimary ORDER BY idx.relname COLLATE \"C\"", connection);
            indexes.Parameters.AddWithValue("table", name);
            var actualIndexes = new JArray();
            using (var reader = indexes.ExecuteReader()) while (reader.Read()) actualIndexes.Add(new JObject { ["name"] = reader.GetString(0), ["columns"] = new JArray(reader.GetFieldValue<string[]>(1)), ["unique"] = reader.GetBoolean(2) });
            Assert.That(JToken.DeepEquals(actualIndexes, table["indexes"]), Is.True, name + " index mismatch: " + actualIndexes);
        }
    }
}

