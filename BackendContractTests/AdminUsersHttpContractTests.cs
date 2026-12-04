using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Models;
using NodaTime;
using Npgsql;
using NUnit.Framework;
using passi_webapi.Controllers;
using Repos;
using Services;

namespace BackendContractTests;

// Selected production controller, custom authorization filter, Cookies handler,
// ObjectMapper, error middleware and migrated synthetic PostgreSQL. No Startup,
// real cookie keys, notification adapters, outbound clients or device operations.
[TestFixture, NonParallelizable, Category("AdminUsersHttp")]
public sealed partial class AdminUsersHttpContractTests
{
    private const string Endpoint = "/passiapi/api/Admin/GetUsers";
    private const string CookieName = ".AspNetCore.Cookies";
    private static readonly DateTime Epoch = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private IWebHost? host;
    private HttpClient client = null!;
    private AppSetting settings = null!;
    private string connection = null!, run = null!;
    private JsonObject config = null!;
    private string originalSnapshot = null!;
    private IDataProtectionProvider cookieProtection = null!;
    private ServiceProvider? cookieServices;
    private string AdminEmail => run + "@admin.example.test";

    [OneTimeSetUp]
    public async Task Start()
    {
        var path = Environment.GetEnvironmentVariable("PASSI_CONTRACT_ADMIN_CONFIG");
        if (string.IsNullOrEmpty(path)) Assert.Ignore("Explicit isolated AdminUsersHttp runner required.");
        config = JsonNode.Parse(File.ReadAllText(path!))!.AsObject();
        run = config["run"]!.GetValue<string>();
        Assert.That(run, Does.Match("\\A[a-f0-9]{32}\\z"));
        var pg = new Uri(config["postgresUrl"]!.GetValue<string>());
        Assert.That(pg.Scheme, Is.EqualTo("postgresql")); Assert.That(pg.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
        Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_admin_contract_" + run));
        Assert.That(pg.UserInfo, Does.Match("\\Apassi_contract:[a-f0-9]{32}\\z"));
        Assert.That(pg.Query + pg.Fragment, Is.Empty);
        Assert.That(config["applicationName"]!.GetValue<string>(), Is.EqualTo("PassiApp"));
        Assert.That(config["scheme"]!.GetValue<string>(), Is.EqualTo("Cookies"));
        Assert.That(config["cookieName"]!.GetValue<string>(), Is.EqualTo(CookieName));
        Assert.That(config["keySource"]!.GetValue<string>(), Is.EqualTo("database"));
        connection = new NpgsqlConnectionStringBuilder { Host = pg.Host, Port = pg.Port, Database = pg.AbsolutePath[1..],
            Username = "passi_contract", Password = pg.UserInfo.Split(':')[1], SslMode = SslMode.Disable,
            Timeout = 5, CommandTimeout = 30 }.ConnectionString;
        settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build()) { PrefferAppsettingFile = true };
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        var reference = string.IsNullOrEmpty(target);
        using (var db = Database())
        {
            if (reference && config["cookies"] == null)
            {
                await db.Database.MigrateAsync();
                Assert.That(await db.Users.CountAsync(), Is.Zero, "Fresh isolated database required.");
                await Seed(db);
            }
            Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
            Assert.That(await db.Users.CountAsync(), Is.EqualTo(101));
            Assert.That(await db.Admins.Select(x => x.Email).ToArrayAsync(), Is.EqualTo(new[] { AdminEmail }));
        }
        // Use the production EF key repository against this run's isolated database.
        // Both HTTP targets read the same persisted keys; no exported key list is used.
        JsonObject? lifecycleCookies = null;
        if (reference && config["cookies"] == null) lifecycleCookies = IssueLifecycleCookies();
        cookieServices = ProtectionServices(true);
        var protection = cookieServices.GetRequiredService<IDataProtectionProvider>();
        cookieProtection = protection;
        if (reference && config["cookies"] == null)
        {
            IssueCookies(protection);
            foreach (var item in lifecycleCookies!) config["cookies"]![item.Key] = item.Value!.DeepClone();
            config["snapshot"] = await Snapshot();
            File.WriteAllText(path!, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        using (var db = Database())
        {
            var storedKeys = await db.DataProtectionKeys.AsNoTracking().Select(key => key.Xml).ToArrayAsync();
            Assert.That(storedKeys, Has.Length.EqualTo(7), "Four synthetic keys and three revocation records must remain persisted.");
            var records = storedKeys.Select(xml => XDocument.Parse(xml).Root!).ToArray();
            Assert.That(records.Count(record => record.Name.LocalName == "revocation"), Is.EqualTo(3));
            var keys = records.Where(record => record.Name.LocalName == "key").ToArray();
            Assert.That(keys.Select(key => key.Attribute("id")!.Value), Is.EquivalentTo(new[] { "globalRevokedKeyId", "expiredKeyId", "revokedKeyId", "activeKeyId" }.Select(name => config[name]!.GetValue<string>())));
            var cutoff = DateTimeOffset.Parse(config["globalRevocationCutoff"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
            var boundaryKey = keys.Single(key => key.Attribute("id")!.Value == config["expiredKeyId"]!.GetValue<string>());
            Assert.That(DateTimeOffset.Parse(boundaryKey.Element("creationDate")!.Value, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(cutoff));
            var globalRevocations = records.Where(record => record.Name.LocalName == "revocation" && record.Element("key")!.Attribute("id")!.Value == "*").ToArray();
            Assert.That(globalRevocations, Has.Length.EqualTo(2));
            Assert.That(globalRevocations.Max(record => DateTimeOffset.Parse(record.Element("revocationDate")!.Value, System.Globalization.CultureInfo.InvariantCulture)), Is.EqualTo(cutoff));
            var key = keys.Single(key => key.Attribute("id")!.Value == config["activeKeyId"]!.GetValue<string>());
            Assert.That(key.Descendants("encryptedSecret"), Is.Empty);
            Assert.That(key.Descendants("encryption").Single().Attribute("algorithm")!.Value, Is.EqualTo("AES_256_CBC"));
            Assert.That(key.Descendants("validation").Single().Attribute("algorithm")!.Value, Is.EqualTo("HMACSHA256"));
            var now = DateTimeOffset.UtcNow;
            Assert.That(DateTimeOffset.Parse(key.Element("activationDate")!.Value, System.Globalization.CultureInfo.InvariantCulture), Is.LessThanOrEqualTo(now));
            Assert.That(DateTimeOffset.Parse(key.Element("expirationDate")!.Value, System.Globalization.CultureInfo.InvariantCulture), Is.GreaterThan(now));
        }
        Assert.That(config["cookies"]?.AsObject().Count, Is.GreaterThanOrEqualTo(8), "Reuse reference-issued cookies; never generate Rust-only identities.");
        originalSnapshot = config["snapshot"]!.GetValue<string>();
        Assert.That(originalSnapshot, Does.Match("\\A[A-F0-9]{64}\\z"), "Persist only the canonical database snapshot hash.");
        Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot), "Both targets must start from the same persisted rows.");
        Uri address;
        if (reference)
        {
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddSingleton<IDataProtectionProvider>(protection);
                services.AddScoped(_ => Database());
                services.AddSingleton<Services.IMapper, ObjectMapper>();
                services.AddAuthentication(options => options.DefaultAuthenticateScheme = "Cookies").AddCookie("Cookies", options =>
                {
                    options.AccessDeniedPath = "/Home/Error";
                    options.SlidingExpiration = true; options.ExpireTimeSpan = TimeSpan.FromDays(30);
                });
                services.AddAuthorization();
                services.AddControllers().ConfigureApplicationPartManager(parts =>
                {
                    parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(AdminController).Assembly));
                    parts.FeatureProviders.Add(new OnlyAdmin());
                });
            }).Configure(app => app.Map("/passiapi", branch =>
            {
                branch.UseRouting(); branch.UseMiddleware<CorrelationIdMiddleware>();
                branch.UseMiddleware<passi_webapi.ErrorHandlerMiddleware>();
                branch.UseAuthentication(); branch.UseAuthorization();
                branch.UseEndpoints(endpoints => endpoints.MapControllers());
            })).Build();
            await host.StartAsync();
            address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target!);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
    }

    private sealed class OnlyAdmin : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var controller in feature.Controllers.Where(x => x != typeof(AdminController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(controller); }
    }

    private PassiDbContext Database() => new(settings, new CurrentContext()) { _connectionString = connection };
    private ServiceProvider ProtectionServices(bool generate)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Database());
        services.AddDataProtection().SetApplicationName("PassiApp")
            .AddKeyManagementOptions(options => { options.AutoGenerateKeys = generate; options.NewKeyLifetime = TimeSpan.FromDays(7); })
            .UseCryptographicAlgorithms(new AuthenticatedEncryptorConfiguration { EncryptionAlgorithm = EncryptionAlgorithm.AES_256_CBC, ValidationAlgorithm = ValidationAlgorithm.HMACSHA256 })
            .PersistKeysToDbContext<PassiDbContext>();
        return services.BuildServiceProvider();
    }

    private JsonObject IssueLifecycleCookies()
    {
        var result = new JsonObject();
        var now = DateTimeOffset.UtcNow;
        Guid globalRevoked, expired, revoked, active;
        using (var services = ProtectionServices(false))
            globalRevoked = services.GetRequiredService<IKeyManager>().CreateNewKey(now.AddHours(-3), now.AddMinutes(-150)).KeyId;
        Capture("globalRevoked", globalRevoked);
        using (var services = ProtectionServices(false))
        {
            var manager = services.GetRequiredService<IKeyManager>();
            var key = manager.CreateNewKey(now.AddHours(-2), now.AddHours(-1));
            expired = key.KeyId;
            // Strictly older creation dates are revoked; this exact-boundary key survives.
            manager.RevokeAllKeys(key.CreationDate, "Synthetic contract global revocation");
            // A later repository row with an earlier cutoff must not weaken revocation.
            var oldest = manager.GetAllKeys().Single(candidate => candidate.KeyId == globalRevoked);
            manager.RevokeAllKeys(oldest.CreationDate, "Synthetic earlier global cutoff");
            config["globalRevocationCutoff"] = key.CreationDate.ToString("O");
        }
        Capture("expired", expired);
        using (var services = ProtectionServices(false))
            revoked = services.GetRequiredService<IKeyManager>().CreateNewKey(now.AddMinutes(-45), now.AddDays(5)).KeyId;
        Capture("revoked", revoked);
        using (var services = ProtectionServices(false))
        {
            var manager = services.GetRequiredService<IKeyManager>();
            active = manager.CreateNewKey(now.AddMinutes(-30), now.AddDays(6)).KeyId;
            manager.RevokeKey(revoked, "Synthetic contract revocation");
        }
        config["expiredKeyId"] = expired.ToString();
        config["globalRevokedKeyId"] = globalRevoked.ToString();
        config["revokedKeyId"] = revoked.ToString();
        config["activeKeyId"] = active.ToString();
        config.Remove("cookies");
        return result;

        void Capture(string prefix, Guid expectedKey)
        {
            // A fresh provider selects from the repository at each stage; no cached keyring.
            using var services = ProtectionServices(false);
            IssueCookies(services.GetRequiredService<IDataProtectionProvider>());
            foreach (var (suffix, source) in new[] { ("Fresh", "admin"), ("Aged", "agedPersistent") })
            {
                var cookie = config["cookies"]![source]!.GetValue<string>();
                Assert.That(CookieKeyId(cookie), Is.EqualTo(expectedKey));
                result[prefix + suffix] = cookie;
            }
        }
    }

    private static Guid CookieKeyId(string value)
    {
        var bytes = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(value);
        Assert.That(bytes.Take(4), Is.EqualTo(new byte[] { 9, 240, 201, 240 }));
        return new Guid(bytes.AsSpan(4, 16));
    }
    private Guid SeedGuid(string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(run + ":" + label)).AsSpan(0, 16));

    private async Task Seed(PassiDbContext db)
    {
        db.Admins.Add(new AdminDb { Email = AdminEmail });
        for (var index = 0; index < 101; index++)
            db.Users.Add(new UserDb { Id = index + 1, EmailHash = run + ":user:" + index, Guid = SeedGuid("user:" + index) });
        db.SaveChanges();
        for (var index = 0; index < 101; index++)
        {
            var id = index + 1; var time = Instant.FromDateTimeUtc(Epoch.AddSeconds(index).AddMilliseconds(120));
            await db.Users.Where(x => x.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CreationTime, time));
        }
        db.Devices.Add(new DeviceDb { Id = 1, DeviceId = "synthetic-device", NotificationToken = "synthetic-notification", Platform = "contract" });
        db.SaveChanges();
        await db.Devices.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreationTime, Instant.FromDateTimeUtc(Epoch.AddTicks(1234500))));
        await db.Users.Where(x => x.Id == 101).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeviceId, (long?)1));
        for (var index = 0; index < 2; index++)
        {
            db.Certificates.Add(new CertificateDb { Thumbprint = run + ":cert:" + index, UserId = 101,
                PublicCert = "synthetic-public-" + index, PrivateCert = "synthetic-private-never-returned-" + index,
                ParentCertSignature = "synthetic-signature-" + index });
            db.Invitations.Add(new UserInvitationDb { Id = index + 1, UserId = 101, Code = "code-" + index, IsConfirmed = index == 1 });
            db.Sessions.Add(new SimpleSessionDb { Guid = SeedGuid("session:" + index), UserId = 101, Status = index == 1 ? SessionStatus.Confirmed : SessionStatus.Canceled,
                SignedHashNew = "synthetic-signed-" + index, ExpirationTime = Instant.FromDateTimeUtc(Epoch.AddDays(1).AddTicks(1234500)) });
            db.SaveChanges();
            var time = Instant.FromDateTimeUtc(Epoch.AddMinutes(index).AddMilliseconds(120)); var thumb = run + ":cert:" + index; var id = index + 1; var guid = SeedGuid("session:" + index);
            await db.Certificates.Where(x => x.Thumbprint == thumb).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreationTime, time));
            await db.Invitations.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreationTime, time));
            await db.Sessions.Where(x => x.Guid == guid).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreationTime, time));
        }
    }

    private void IssueCookies(IDataProtectionProvider provider)
    {
        var format = new TicketDataFormat(provider.CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));
        var cookies = new JsonObject();
        foreach (var variant in new[] { "admin", "nonAdmin", "noNameId", "expired", "roleOnly", "caseMismatch", "adminFirst", "nonAdminFirst" })
        {
            var claims = new List<Claim> { new(ClaimTypes.Name, "synthetic-name") };
            if (variant is not "noNameId" and not "roleOnly")
                claims.Add(new(ClaimTypes.NameIdentifier, variant is "nonAdmin" or "nonAdminFirst" ? run + "@reader.example.test" : variant == "caseMismatch" ? AdminEmail.ToUpperInvariant() : AdminEmail));
            if (variant is "adminFirst" or "nonAdminFirst") claims.Add(new(ClaimTypes.NameIdentifier, variant == "adminFirst" ? run + "@reader.example.test" : AdminEmail));
            if (variant == "roleOnly") claims.Add(new(ClaimTypes.Role, "admin"));
            var now = DateTimeOffset.UtcNow;
            var properties = new AuthenticationProperties { IssuedUtc = now.AddMinutes(-1), ExpiresUtc = variant == "expired" ? now.AddSeconds(-1) : now.AddDays(1), IsPersistent = true };
            cookies[variant] = format.Protect(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies")), properties, "Cookies"));
        }
        var adminClaims = new[] { new Claim(ClaimTypes.NameIdentifier, AdminEmail) };
        var freshProperties = new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-1), ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1) };
        var adminTicket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(adminClaims, "Cookies")), freshProperties, "Cookies");
        cookies["wrongPurpose"] = new TicketDataFormat(provider.CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "OtherCookies", "v2")).Protect(adminTicket);
        cookies["wrongKey"] = new TicketDataFormat(new EphemeralDataProtectionProvider().CreateProtector("PassiApp", "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2")).Protect(adminTicket);
        cookies["unauthenticated"] = format.Protect(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(adminClaims)), freshProperties, "Cookies"));
        foreach (var variant in new[] { "agedPersistent", "agedSession", "agedNoRefresh", "agedNonAdmin", "agedTrue", "agedUnauthenticated", "agedBadPage", "agedNegativePage", "agedPost", "agedOtherScheme" })
        {
            var now = DateTimeOffset.UtcNow;
            var properties = new AuthenticationProperties { IssuedUtc = now.AddHours(-18), ExpiresUtc = now.AddHours(6), IsPersistent = variant != "agedSession" };
            properties.Items["contract-property"] = "preserved-renewal-value";
            if (variant == "agedNoRefresh") properties.AllowRefresh = false;
            if (variant == "agedTrue") properties.AllowRefresh = true;
            var customClaim = new Claim("contract-claim", "preserved-renewal-claim", "contract-value-type", "contract-issuer", "contract-original-issuer");
            customClaim.Properties["contract-claim-property"] = "preserved-claim-property";
            var claims = new[] { new Claim(ClaimTypes.Name, "synthetic-aged"),
                new Claim(ClaimTypes.NameIdentifier, variant == "agedNonAdmin" ? run + "@reader.example.test" : AdminEmail),
                customClaim };
            cookies[variant] = format.Protect(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, variant == "agedUnauthenticated" ? "" : "Cookies")), properties, variant == "agedOtherScheme" ? "OtherScheme" : "Cookies"));
        }
        config["cookies"] = cookies;
    }

    private async Task<string> Snapshot()
    {
        await using var db = new NpgsqlConnection(connection); await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT jsonb_build_object(" + string.Join(",", new[] { "Users", "Devices", "Certificates", "Invitations", "Sessions", "Admins", "DataProtectionKeys" }
            .Select(table => "'" + table + "',(SELECT COALESCE(jsonb_agg(j ORDER BY j::text),'[]'::jsonb) FROM (SELECT to_jsonb(t) j FROM \"" + table + "\" t) q)")) + ")::text";
        var snapshot = (string)(await command.ExecuteScalarAsync())!;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)));
    }

    [TearDown]
    public async Task RowsRemainUnchanged() => Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot));

    [OneTimeTearDown]
    public async Task Stop()
    {
        client?.Dispose();
        try { if (host != null) { try { await host.StopAsync(); } finally { host.Dispose(); } } }
        finally { if (cookieServices != null) await cookieServices.DisposeAsync(); }
    }

    private async Task<HttpResponseMessage> Request(string identity = "admin", string query = "", string method = "GET")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), Endpoint + query);
        if (identity != "missing")
        {
            var value = identity == "malformed" ? "not-a-cookie" : config["cookies"]![identity == "tampered" ? "admin" : identity]!.GetValue<string>();
            if (identity == "tampered") value = value[..40] + (value[40] == 'A' ? 'B' : 'A') + value[41..];
            request.Headers.Add("Cookie", CookieName + "=" + value);
        }
        request.Headers.Add("X-Correlation-Id", "admin-users-contract");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "admin-users-contract");
        if (identity is "missing" or "malformed" or "tampered" or "expired")
            Assert.That(response.Headers.Location?.AbsoluteUri, Is.EqualTo(new Uri(client.BaseAddress!, "/passiapi/Account/Login").AbsoluteUri + "?ReturnUrl=" + Uri.EscapeDataString(Endpoint + query)));
        else Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        return response;
    }

    [TestCase("missing")][TestCase("malformed")][TestCase("tampered")][TestCase("expired")]
    [TestCase("nonAdmin")][TestCase("noNameId")][TestCase("roleOnly")][TestCase("caseMismatch")][TestCase("nonAdminFirst")]
    public async Task OnlyAuthenticatedFirstNameIdentifierInAdminsIsAuthorized(string identity)
    {
        using var response = await Request(identity);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        if (identity is "missing" or "malformed" or "tampered" or "expired")
        {
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        }
        else
        {
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.That(json.RootElement.EnumerateObject().Select(x => x.Name), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
            Assert.That(json.RootElement.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.2"));
            Assert.That(json.RootElement.GetProperty("title").GetString(), Is.EqualTo("Unauthorized"));
            Assert.That(json.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(401));
            Assert.That(json.RootElement.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        }
    }

    private object ExpectedUser(int index)
    {
        var nested = index == 100;
        return new { creationTime = Epoch.AddSeconds(index).AddMilliseconds(120), id = index + 1L, emailHash = run + ":user:" + index, guid = SeedGuid("user:" + index), deviceId = nested ? (long?)1 : null,
            device = nested ? new { id = 1, deviceId = "synthetic-device", notificationToken = "synthetic-notification", platform = "contract", creationTime = Epoch.AddTicks(1234500) } : null,
            certificates = nested ? new object[] { new { thumbprint = run + ":cert:1", userId = 101, publicCert = "synthetic-public-1", parentCertSignature = "synthetic-signature-1", parentCertId = (string?)null, creationTime = Epoch.AddMinutes(1).AddMilliseconds(120) } } : Array.Empty<object>(),
            invitations = nested ? new object[] { new { creationTime = Epoch.AddMinutes(1).AddMilliseconds(120), id = 2, userId = 101, code = "code-1", isConfirmed = true } } : Array.Empty<object>(),
            sessionUsers = nested ? new object[] { new { creationTime = Epoch.AddMinutes(1).AddMilliseconds(120), guid = SeedGuid("session:1"), userId = 101, status = 2, signedHash = "synthetic-signed-1", expirationTime = Epoch.AddDays(1).AddTicks(1234500), clientId = (string?)null, randomString = (string?)null, publicCertThumbprint = (string?)null, checkColor = (string?)null, returnUrl = (string?)null, errorMessage = (string?)null } } : Array.Empty<object>() };
    }

    [TestCase("", 0)][TestCase("?page=0", 0)][TestCase("?page=1", 1)][TestCase("?page=2", 2)]
    [TestCase("?page=100", 100)][TestCase("?page=0&page=1", 0)][TestCase("?PAGE=1", 1)]
    public async Task PagesHaveExactProjectionAndLatestRelatedRows(string query, int page)
    {
        using var response = await Request(query: query);
        await AssertPage(response, page);
    }

    private async Task AssertPage(HttpResponseMessage response, int page, int? explicitOffset = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var actual = JsonDocument.Parse(body);
        using var expected = JsonDocument.Parse(JsonSerializer.Serialize(Enumerable.Range(0, 101).Reverse().Skip(explicitOffset ?? page * 100).Take(100).Select(ExpectedUser)));
        Assert.That(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), Is.True, body);
    }

    [Test]
    public async Task FirstMatchingIdentifierWinsEvenWhenSecondIsNotAdmin()
    { using var response = await Request("adminFirst"); await AssertPage(response, 0); }

    [TestCase("abc")][TestCase("2147483648")][TestCase("")]
    public async Task InvalidPageBindingIsBadRequest(string page)
    {
        using var response = await Request(query: "?page=" + page);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(actual.RootElement.EnumerateObject().Select(x => x.Name), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
        Assert.That(actual.RootElement.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
        Assert.That(actual.RootElement.GetProperty("title").GetString(), Is.EqualTo("One or more validation errors occurred."));
        Assert.That(actual.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(400));
        Assert.That(actual.RootElement.GetProperty("errors").EnumerateObject().Select(x => x.Name), Is.EqualTo(new[] { "page" }));
        Assert.That(actual.RootElement.GetProperty("errors").GetProperty("page").EnumerateArray().Select(x => x.GetString()), Is.EqualTo(new[] { "The value '" + page + (page.Length == 0 ? "' is invalid." : "' is not valid.") }));
        Assert.That(actual.RootElement.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
    }

    [TestCase("-1")][TestCase("2147483647")]
    public async Task NegativeComputedOffsetUsesProductionErrorEnvelope(string page)
    {
        using var response = await Request(query: "?page=" + page);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var expected = JsonDocument.Parse("{\"Data\":null,\"Succeeded\":false,\"errors\":\"2201X: OFFSET must not be negative\"}");
        Assert.That(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), Is.True, actual.RootElement.GetRawText());
    }

    [TestCase("POST")][TestCase("PUT")][TestCase("DELETE")]
    public async Task UnsupportedMethodsAreRejected(string method)
    {
        using var response = await Request(method: method);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET" }));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    private async Task<HttpResponseMessage> RawCookieRequest(string? cookie, string path = Endpoint, string method = "GET")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Add("X-Correlation-Id", "admin-users-contract");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "admin-users-contract");
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        return response;
    }

    private async Task AssertCookieChallenge(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Headers.Location?.AbsoluteUri, Is.EqualTo(new Uri(client.BaseAddress!, "/passiapi/Account/Login").AbsoluteUri + "?ReturnUrl=" + Uri.EscapeDataString(Endpoint)));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("wrongPurpose")][TestCase("wrongKey")][TestCase("truncated")]
    [TestCase("unknownKey")][TestCase("unauthenticated")][TestCase("empty")]
    public async Task InvalidProtectedCookieOrUnauthenticatedIdentityIsChallenged(string variant)
    {
        var value = config["cookies"]![variant is "truncated" or "unknownKey" or "empty" ? "admin" : variant]!.GetValue<string>();
        if (variant == "truncated") value = value[..60];
        if (variant == "empty") value = "";
        if (variant == "unknownKey")
        {
            var bytes = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(value);
            // Replace the DP key id; preserve the real framing and remaining ciphertext.
            SeedGuid("unknown-cookie-key").TryWriteBytes(bytes.AsSpan(4, 16));
            value = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(bytes);
        }
        using var response = await RawCookieRequest(CookieName + "=" + value);
        if (variant == "unauthenticated")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(response.Headers.Location?.AbsoluteUri, Is.EqualTo(new Uri(client.BaseAddress!, "/passiapi/Home/Error").AbsoluteUri + "?ReturnUrl=" + Uri.EscapeDataString(Endpoint)));
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        }
        else await AssertCookieChallenge(response);
    }

    [TestCase("complete")][TestCase("missing-part")][TestCase("marker-only")]
    public async Task CookieChunksAreReassembledOnlyWhenComplete(string variant)
    {
        var value = config["cookies"]!["admin"]!.GetValue<string>();
        var split = value.Length / 2;
        var cookie = CookieName + "=chunks-2";
        if (variant != "marker-only") cookie += "; " + CookieName + "C1=" + value[..split];
        if (variant == "complete") cookie += "; " + CookieName + "C2=" + value[split..];
        using var response = await RawCookieRequest(cookie);
        if (variant == "complete") { Assert.That(response.Headers.Location, Is.Null); await AssertPage(response, 0); }
        else await AssertCookieChallenge(response);
    }

    [TestCase("lowercase-name", true)][TestCase("admin-last", true)][TestCase("nonadmin-last", false)]
    public async Task CookieNameCaseAndDuplicateSelection(string variant, bool authorized)
    {
        var admin = config["cookies"]!["admin"]!.GetValue<string>();
        var nonAdmin = config["cookies"]!["nonAdmin"]!.GetValue<string>();
        var cookie = variant == "lowercase-name" ? CookieName.ToLowerInvariant() + "=" + admin :
            CookieName + "=" + (authorized ? nonAdmin : admin) + "; " + CookieName + "=" + (authorized ? admin : nonAdmin);
        using var response = await RawCookieRequest(cookie);
        Assert.That(response.Headers.Location, Is.Null);
        if (authorized) await AssertPage(response, 0);
        else
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.That(json.RootElement.EnumerateObject().Select(x => x.Name), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
            Assert.That(json.RootElement.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.2"));
            Assert.That(json.RootElement.GetProperty("title").GetString(), Is.EqualTo("Unauthorized"));
            Assert.That(json.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(401));
            Assert.That(json.RootElement.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        }
    }

    [TestCase("/passiapi/API/admin/getusers")][TestCase("/passiapi/api/Admin/GetUsers/")]
    public async Task RouteCaseAndTrailingSlashPreserveReadContract(string path)
    {
        using var response = await RawCookieRequest(CookieName + "=" + config["cookies"]!["admin"]!.GetValue<string>(), path);
        Assert.That(response.Headers.Location, Is.Null);
        await AssertPage(response, 0);
    }

    [TestCase("-2147483648", 0)][TestCase("42949673", 4)]
    [TestCase("%2B1", 100)][TestCase("%201%20", 100)]
    public async Task PageParsingAndUncheckedMultiplicationMatchReference(string queryValue, int expectedOffset)
    {
        using var response = await Request(query: "?page=" + queryValue);
        await AssertPage(response, 0, expectedOffset);
    }

    [Test]
    public async Task ConcurrentPageReadsKeepProjectionAndPersistedRowsStable()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            var page = index % 2;
            using var response = await Request(query: "?page=" + page);
            await AssertPage(response, page);
        }));
        Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot));
    }

    [TestCase("invalid")][TestCase("long")][TestCase("duplicate")]
    public async Task CorrelationRejectsInvalidLongAndRepeatedValues(string variant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.Add("Cookie", CookieName + "=" + config["cookies"]!["admin"]!.GetValue<string>());
        var values = variant switch
        {
            "invalid" => new[] { "bad value" },
            "long" => new[] { new string('x', 65) },
            _ => new[] { "first", "second" }
        };
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", values);
        using var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "generated", string.Join(",", values));
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        await AssertPage(response, 0);
    }

    [TestCase("agedPersistent")][TestCase("agedSession")][TestCase("agedNoRefresh")][TestCase("agedNonAdmin")]
    [TestCase("agedTrue")][TestCase("agedUnauthenticated")][TestCase("agedBadPage")][TestCase("agedNegativePage")][TestCase("agedPost")][TestCase("agedOtherScheme")]
    public async Task SlidingCookieRenewalPreservesTicketAndCanBeReplayed(string variant)
    { _ = await VerifyCookieRenewal(variant); }

    [TestCase("expiredFresh")][TestCase("expiredAged")]
    [TestCase("revokedFresh")][TestCase("revokedAged")]
    [TestCase("globalRevokedFresh")][TestCase("globalRevokedAged")]
    public async Task PersistedKeyExpirationAndRevocationControlCookieAcceptance(string variant)
    {
        var value = config["cookies"]![variant]!.GetValue<string>();
        var globalRevoked = variant.StartsWith("globalRevoked", StringComparison.Ordinal);
        var revoked = globalRevoked || variant.StartsWith("revoked", StringComparison.Ordinal);
        Assert.That(CookieKeyId(value), Is.EqualTo(Guid.Parse(config[globalRevoked ? "globalRevokedKeyId" : revoked ? "revokedKeyId" : "expiredKeyId"]!.GetValue<string>())));
        if (variant == "expiredAged")
        {
            var renewed = await VerifyCookieRenewal(variant);
            Assert.That(CookieKeyId(renewed!), Is.EqualTo(Guid.Parse(config["activeKeyId"]!.GetValue<string>())));
            // Rotation does not consume the original expired-key cookie.
            var renewedAgain = await VerifyCookieRenewal(variant);
            Assert.That(renewedAgain, Is.Not.EqualTo(renewed));
        }
        else
        {
            using var response = await RawCookieRequest(CookieName + "=" + value);
            if (revoked) await AssertCookieChallenge(response);
            else { Assert.That(response.Headers.Location, Is.Null); await AssertPage(response, 0); }
        }
        Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot));
    }

    private async Task<string?> VerifyCookieRenewal(string variant)
    {
        var format = new TicketDataFormat(cookieProtection.CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));
        var originalValue = config["cookies"]![variant]!.GetValue<string>();
        var original = format.Unprotect(originalValue)!;
        Assert.That(original, Is.Not.Null);
        var path = Endpoint + (variant == "agedBadPage" ? "?page=abc" : variant == "agedNegativePage" ? "?page=-1" : "");
        var method = variant == "agedPost" ? "POST" : "GET";
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Cookie", CookieName + "=" + originalValue);
        request.Headers.Add("X-Correlation-Id", "admin-renewal-contract");
        var before = DateTimeOffset.UtcNow;
        using var response = await client.SendAsync(request);
        var after = DateTimeOffset.UtcNow;
        PublicHttpContractTests.AssertCorrelation(response, "echo", "admin-renewal-contract");
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        await AssertRenewalBody(response, variant);
        if (variant == "agedNoRefresh")
        {
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            return null;
        }
        Assert.That(response.Headers.TryGetValues("Set-Cookie", out var values), Is.True);
        var header = values!.Single();
        var cookie = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(header);
        Assert.That(cookie.Name.ToString(), Is.EqualTo(CookieName));
        Assert.That(cookie.Path.ToString(), Is.EqualTo("/passiapi"));
        Assert.That(cookie.HttpOnly, Is.True);
        Assert.That(cookie.Secure, Is.False);
        Assert.That(cookie.SameSite, Is.EqualTo(Microsoft.Net.Http.Headers.SameSiteMode.Lax));
        Assert.That(cookie.Domain.HasValue, Is.False);
        Assert.That(cookie.MaxAge, Is.Null);
        Assert.That(cookie.Extensions, Is.Empty);
        Assert.That(cookie.Expires.HasValue, Is.EqualTo(variant != "agedSession"));
        Assert.That(cookie.Value.ToString(), Is.Not.EqualTo(originalValue));
        Assert.That(CookieKeyId(cookie.Value.ToString()), Is.EqualTo(Guid.Parse(config["activeKeyId"]!.GetValue<string>())));
        Assert.That(response.Headers.GetValues("Cache-Control"), Is.EqualTo(new[] { "no-store, no-cache" }));
        Assert.That(response.Headers.Pragma.Select(x => x.ToString()), Is.EqualTo(new[] { "no-cache" }));
        Assert.That(response.Content.Headers.Expires, Is.EqualTo(DateTimeOffset.UnixEpoch));
        var renewed = format.Unprotect(cookie.Value.ToString());
        Assert.That(renewed, Is.Not.Null, "Both targets must emit a cookie decryptable by the real .NET TicketDataFormat.");
        Assert.That(renewed!.AuthenticationScheme, Is.EqualTo(variant == "agedOtherScheme" ? "OtherScheme" : "Cookies"));
        Assert.That(renewed.Principal.Identities.Count(), Is.EqualTo(1));
        var identity = renewed.Principal.Identities.Single();
        Assert.That(identity.AuthenticationType, Is.EqualTo(variant == "agedUnauthenticated" ? "" : "Cookies"));
        Assert.That(identity.NameClaimType, Is.EqualTo(ClaimTypes.Name));
        Assert.That(identity.RoleClaimType, Is.EqualTo(ClaimTypes.Role));
        Assert.That(identity.Actor, Is.Null); Assert.That(identity.BootstrapContext, Is.Null);
        Assert.That(identity.Claims.Select(c => (c.Type, c.Value, c.ValueType, c.Issuer, c.OriginalIssuer)), Is.EqualTo(new[]
        {
            (ClaimTypes.Name, "synthetic-aged", ClaimValueTypes.String, ClaimsIdentity.DefaultIssuer, ClaimsIdentity.DefaultIssuer),
            (ClaimTypes.NameIdentifier, variant == "agedNonAdmin" ? run + "@reader.example.test" : AdminEmail, ClaimValueTypes.String, ClaimsIdentity.DefaultIssuer, ClaimsIdentity.DefaultIssuer),
            ("contract-claim", "preserved-renewal-claim", "contract-value-type", "contract-issuer", "contract-original-issuer")
        }));
        Assert.That(identity.Claims.Take(2).All(c => c.Properties.Count == 0), Is.True);
        Assert.That(identity.Claims.Last().Properties, Is.EquivalentTo(new Dictionary<string, string> { ["contract-claim-property"] = "preserved-claim-property" }));
        Assert.That(renewed.Properties.Items.Where(p => p.Key is not ".issued" and not ".expires"),
            Is.EquivalentTo(original.Properties.Items.Where(p => p.Key is not ".issued" and not ".expires")));
        Assert.That(renewed.Properties.Items.Count, Is.EqualTo(original.Properties.Items.Count));
        Assert.That(renewed.Properties.IssuedUtc, Is.Not.Null);
        Assert.That(renewed.Properties.ExpiresUtc, Is.Not.Null);
        Assert.That(renewed.Properties.IssuedUtc!.Value, Is.InRange(before.AddSeconds(-1), after));
        Assert.That(renewed.Properties.ExpiresUtc!.Value - renewed.Properties.IssuedUtc.Value,
            Is.EqualTo(original.Properties.ExpiresUtc!.Value - original.Properties.IssuedUtc!.Value));
        if (cookie.Expires.HasValue) Assert.That(cookie.Expires.Value, Is.EqualTo(renewed.Properties.ExpiresUtc.Value));
        using var replay = await RawCookieRequest(CookieName + "=" + cookie.Value, path, method);
        await AssertRenewalBody(replay, variant);
        Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot));
        return cookie.Value.ToString();
    }

    [Test]
    public async Task ConcurrentOriginalCookieRenewalsRemainIndependentAndReplayable()
    {
        var cookies = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => VerifyCookieRenewal("agedPersistent")));
        Assert.That(cookies.All(value => !string.IsNullOrEmpty(value)), Is.True);
        Assert.That(cookies.Distinct().Count(), Is.EqualTo(4), "Each renewal must use fresh cryptographic randomness, even for the same original ticket.");
        Assert.That(await Snapshot(), Is.EqualTo(originalSnapshot));
    }

    private async Task AssertRenewalBody(HttpResponseMessage response, string variant)
    {
        if (variant == "agedUnauthenticated")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(response.Headers.Location?.AbsoluteUri, Is.EqualTo(new Uri(client.BaseAddress!, "/passiapi/Home/Error").AbsoluteUri + "?ReturnUrl=" + Uri.EscapeDataString(Endpoint)));
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            return;
        }
        Assert.That(response.Headers.Location, Is.Null);
        if (variant == "agedPost")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET" }));
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            return;
        }
        if (variant == "agedNegativePage")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
            using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            using var expected = JsonDocument.Parse("{\"Data\":null,\"Succeeded\":false,\"errors\":\"2201X: OFFSET must not be negative\"}");
            Assert.That(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), Is.True);
            return;
        }
        if (variant == "agedBadPage")
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            var actual = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(actual["traceId"]!.GetValue<string>(), Is.Not.Empty);
            actual.Remove("traceId");
            Assert.That(JsonNode.DeepEquals(actual, JsonNode.Parse("{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.1\",\"title\":\"One or more validation errors occurred.\",\"status\":400,\"errors\":{\"page\":[\"The value 'abc' is not valid.\"]}}")), Is.True);
            return;
        }
        if (variant != "agedNonAdmin") { await AssertPage(response, 0); return; }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(x => x.Name), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
        Assert.That(body.RootElement.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.2"));
        Assert.That(body.RootElement.GetProperty("title").GetString(), Is.EqualTo("Unauthorized"));
        Assert.That(body.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(401));
        Assert.That(body.RootElement.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
    }
}
