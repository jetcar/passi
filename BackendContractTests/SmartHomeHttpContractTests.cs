using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Models;
using Npgsql;
using NUnit.Framework;
using passi_webapi.SmartHome;
using Repos;
using Services;
using WebApiDto.SmartHome;

namespace BackendContractTests;

internal sealed class SmartHomeContractEnvironment
{
    internal readonly string Path, Directory, Run, Connection;
    internal readonly JsonObject Config;
    internal readonly AppSetting Settings;
    internal Guid Id(string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(Run + ":" + label)).AsSpan(0, 16));
    internal string Subject(string label) => Run + "." + label + "@example.test";
    internal string Thumb(string label) => Run + ":" + label;
    internal SmartHomeContractEnvironment()
    {
        Path = Environment.GetEnvironmentVariable("PASSI_CONTRACT_SMARTHOME_CONFIG")!;
        if (string.IsNullOrEmpty(Path)) Assert.Ignore("Explicit isolated SmartHome HTTP runner required.");
        Path = System.IO.Path.GetFullPath(Path);
        Directory = System.IO.Path.GetDirectoryName(Path)!;
        Config = JsonNode.Parse(File.ReadAllText(Path))!.AsObject();
        Run = Config["run"]!.GetValue<string>(); Assert.That(Run, Does.Match("\\A[a-f0-9]{32}\\z"));
        var pg = new Uri(Config["postgresUrl"]!.GetValue<string>());
        Assert.That(pg.Scheme, Is.EqualTo("postgresql")); Assert.That(pg.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
        Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_smarthome_contract_" + Run));
        Assert.That(pg.UserInfo, Does.Match("\\Apassi_contract:[a-f0-9]{32}\\z")); Assert.That(pg.Query + pg.Fragment, Is.Empty);
        var issuer = new Uri(Config["issuerBaseUrl"]!.GetValue<string>());
        Assert.That(issuer.Scheme, Is.EqualTo("https")); Assert.That(issuer.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(issuer.Port, Is.GreaterThan(1024)); Assert.That(issuer.AbsolutePath, Is.EqualTo("/"));
        Assert.That(issuer.UserInfo + issuer.Query + issuer.Fragment, Is.Empty);
        Assert.That(Config["audience"]!.GetValue<string>(), Is.EqualTo("PassiSmartHomeContract"));
        Connection = new NpgsqlConnectionStringBuilder { Host = pg.Host, Port = pg.Port, Database = pg.AbsolutePath[1..],
            Username = "passi_contract", Password = pg.UserInfo.Split(':')[1], SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 30 }.ConnectionString;
        Settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["IdentityUrlBase"] = issuer.GetLeftPart(UriPartial.Authority), ["ClientId"] = Config["audience"]!.GetValue<string>(),
            ["SmartHomeTrustedProxyAddresses"] = "invalid-fixture-proxy-address" }).Build()) { PrefferAppsettingFile = true };
    }
    internal PassiDbContext Db() => new(Settings, new CurrentContext()) { _connectionString = Connection };
    internal string Artifact(string field)
    {
        var path = System.IO.Path.GetFullPath(Config[field]!.GetValue<string>());
        Assert.That(System.IO.Path.GetDirectoryName(path), Is.EqualTo(Directory), "Synthetic key files must stay in the run directory.");
        Assert.That(new FileInfo(path).Length, Is.InRange(1, 32768)); return path;
    }
    internal async Task<string> Snapshot(bool includeCommands = true, bool includeHomes = true)
    {
        await using var db = new NpgsqlConnection(Connection); await db.OpenAsync();
        await using var command = db.CreateCommand();
        var tables = new[] { "Users", "Devices", "Certificates", "Invitations", "Sessions", "Admins", "SmartHomeOwners", "SmartHomes" }
            .Where(table => includeHomes || table != "SmartHomes")
            .Concat(includeCommands ? new[] { "SmartHomeCommands" } : Array.Empty<string>());
        command.CommandText = "SELECT jsonb_build_object(" + string.Join(",", tables.Select(table => "'" + table + "',(SELECT coalesce(jsonb_agg(row_data ORDER BY row_data::text),'[]'::jsonb) FROM (SELECT to_jsonb(t) row_data FROM \"" + table + "\" t) snapshot_rows)")) + ")::text";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((string)(await command.ExecuteScalarAsync())!)));
    }
}

[TestFixture, NonParallelizable, Category("SmartHomePrepare")]
public sealed class SmartHomeHttpPreparation
{
    [Test] public async Task PrepareIsolatedDatabaseAndCryptographicMaterial()
    {
        var env = new SmartHomeContractEnvironment();
        Assert.That(env.Config["baselineSnapshot"], Is.Null, "Preparation requires a fresh run.");
        using (var db = env.Db())
        {
            await db.Database.MigrateAsync(); Assert.That(await db.Users.CountAsync(), Is.Zero);
            foreach (var label in new[] { "owner", "other", "unconfirmed", "empty-guid", "missing-cert" })
            {
                var user = new UserDb { Guid = label == "empty-guid" ? Guid.Empty : env.Id(label), EmailHash = env.Subject(label) };
                user.Invitations.Add(new UserInvitationDb { Code = "synthetic", IsConfirmed = label != "unconfirmed" });
                if (label != "missing-cert") user.Certificates.Add(new CertificateDb { Thumbprint = env.Thumb(label) });
                db.Users.Add(user);
            }
            db.SmartHomeOwners.Add(new SmartHomeOwnerDb { Id = 1, OwnerId = env.Id("owner") });
            await db.SaveChangesAsync();
        }
        using var tlsRsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", tlsRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        var password = Guid.NewGuid().ToString("N"); env.Config["tlsPassword"] = password;
        Write("tlsCertificatePath", "synthetic-tls.pfx", cert.Export(X509ContentType.Pfx, password));
        Write("tlsCertificatePemPath", "synthetic-tls.pem", Encoding.ASCII.GetBytes(cert.ExportCertificatePem()));
        Write("tlsCertificateDerPath", "synthetic-tls.der", cert.Export(X509ContentType.Cert));
        Write("tlsPrivateKeyPath", "synthetic-tls-key.der", tlsRsa.ExportPkcs8PrivateKey());
        using var signing = RSA.Create(2048);
        Write("signingKeyPath", "synthetic-jwt-key.pem", Encoding.ASCII.GetBytes(signing.ExportPkcs8PrivateKeyPem()));
        env.Config["tlsSha256"] = cert.GetCertHashString(HashAlgorithmName.SHA256);
        env.Config["baselineSnapshot"] = await env.Snapshot();
        File.WriteAllText(env.Path, env.Config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        void Write(string field, string name, byte[] bytes)
        {
            var path = System.IO.Path.Combine(env.Directory, name);
            Assert.That(File.Exists(path), Is.False); File.WriteAllBytes(path, bytes); env.Config[field] = path;
        }
    }
}

[TestFixture, NonParallelizable]
public sealed class SmartHomeHttpContractTests
{
    private const string Api = "/passiapi/api/smarthome";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private SmartHomeContractEnvironment env = null!;
    private IWebHost? metadata, api;
    private RSA rsa = null!;
    private X509Certificate2 certificate = null!;
    private HttpClient client = null!;
    private string snapshot = null!, issuer = null!, audience = null!;
    private int metadataReads, jwksReads;
    private DateTimeOffset sentAt, receivedAt;

    [OneTimeSetUp] public async Task Start()
    {
        env = new(); snapshot = env.Config["baselineSnapshot"]!.GetValue<string>();
        Assert.That(snapshot, Does.Match("\\A[A-F0-9]{64}\\z")); Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        using (var db = env.Db()) Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
        rsa = RSA.Create(); rsa.ImportFromPem(File.ReadAllText(env.Artifact("signingKeyPath")));
        certificate = X509CertificateLoader.LoadPkcs12FromFile(env.Artifact("tlsCertificatePath"), env.Config["tlsPassword"]!.GetValue<string>());
        Assert.That(certificate.GetCertHashString(HashAlgorithmName.SHA256), Is.EqualTo(env.Config["tlsSha256"]!.GetValue<string>()));
        issuer = env.Config["issuerBaseUrl"]!.GetValue<string>().TrimEnd('/') + "/openidc";
        audience = env.Config["audience"]!.GetValue<string>();
        var authority = new Uri(issuer);
        metadata = new WebHostBuilder().UseKestrel(options => options.Listen(IPAddress.Loopback, authority.Port, listen => listen.UseHttps(certificate)))
            .Configure(app => app.Run(async context =>
            {
                context.Response.ContentType = "application/json";
                if (context.Request.Path == "/openidc/.well-known/openid-configuration")
                {
                    Interlocked.Increment(ref metadataReads);
                    await context.Response.WriteAsJsonAsync(new { issuer, jwks_uri = issuer + "/jwks", id_token_signing_alg_values_supported = new[] { "RS256" } });
                }
                else if (context.Request.Path == "/openidc/jwks")
                {
                    Interlocked.Increment(ref jwksReads); var p = rsa.ExportParameters(false);
                    await context.Response.WriteAsJsonAsync(new { keys = new[] { new { kty = "RSA", kid = "synthetic-smart-home", use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(p.Modulus!), e = Base64UrlEncoder.Encode(p.Exponent!) } } });
                }
                else context.Response.StatusCode = 404;
            })).Build();
        await metadata.StartAsync();
        var external = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(external))
        {
            api = new WebHostBuilder().UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)))
                .ConfigureServices(services =>
                {
                    services.AddSingleton(env.Settings); services.AddScoped(_ => env.Db());
                    services.AddControllers().ConfigureApplicationPartManager(parts => {
                        parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(SmartHomeController).Assembly)); parts.FeatureProviders.Add(new OnlyOwnerController()); });
                    services.AddSmartHome(env.Settings);
                    services.Configure<JwtBearerOptions>(SmartHomeRegistration.OwnerScheme, options => options.BackchannelHttpHandler = TrustedHandler());
                }).Configure(app => app.Map("/passiapi", branch =>
                {
                    branch.UseRouting(); branch.UseMiddleware<CorrelationIdMiddleware>(); branch.UseMiddleware<passi_webapi.ErrorHandlerMiddleware>();
                    branch.UseMiddleware<SmartHomeForwardingMiddleware>(); branch.UseAuthentication(); branch.UseRateLimiter();
                    branch.UseSmartHomeBoundary(); branch.UseAuthorization(); branch.UseEndpoints(endpoints => {
                        endpoints.MapControllers();
                        endpoints.MapHub<HomeAgentHub>("/api/smarthome/agent/hub", options => {
                            options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
                            options.ApplicationMaxBufferSize = 64 * 1024; options.TransportMaxBufferSize = 64 * 1024;
                        });
                    });
                })).Build();
            await api.StartAsync(); address = new Uri(api.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else
        {
            address = new Uri(external); Assert.That(address.Scheme, Is.EqualTo("https")); Assert.That(address.Host, Is.EqualTo("127.0.0.1"));
            Assert.That(address.Port, Is.GreaterThan(1024)); Assert.That(address.UserInfo + address.Query + address.Fragment, Is.Empty);
        }
        client = new HttpClient(TrustedHandler()) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
    }
    private HttpClientHandler TrustedHandler() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ServerCertificateCustomValidationCallback = (request, cert, _, errors) => request.RequestUri?.Host == "127.0.0.1" && cert != null &&
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
            cert.GetCertHashString(HashAlgorithmName.SHA256) == env.Config["tlsSha256"]!.GetValue<string>() &&
            DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() && DateTime.UtcNow <= cert.NotAfter.ToUniversalTime()
    };
    private sealed class OnlyOwnerController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(type => type != typeof(SmartHomeController).GetTypeInfo() && type != typeof(HomeEnrollmentController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    [TearDown] public async Task Unchanged() => Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    [OneTimeTearDown] public async Task Stop()
    {
        client?.Dispose();
        try { if (api != null) { await api.StopAsync(); api.Dispose(); } }
        finally { if (metadata != null) { await metadata.StopAsync(); metadata.Dispose(); } certificate?.Dispose(); rsa?.Dispose(); }
    }
    private string Jwt(string variant = "owner")
    {
        var label = new[] { "other", "unconfirmed", "empty-guid", "missing-cert", "unknown" }.Contains(variant) ? variant : "owner";
        var claims = new List<Claim> { new("sub", env.Subject(label)), new("Thumbprint", env.Thumb(label)),
            new("client_id", audience), new("scope", "openid profile"), new(SmartHomeRegistration.OwnerClaim, env.Id("other").ToString()) };
        if (variant is "missing-sub" or "missing-thumb" or "id-token") claims.RemoveAll(c => variant == "missing-sub" ? c.Type == "sub" : variant == "missing-thumb" ? c.Type == "Thumbprint" : c.Type is "client_id" or "scope");
        if (variant is "wrong-client" or "wrong-scope" or "wrong-thumb")
        {
            var type = variant == "wrong-client" ? "client_id" : variant == "wrong-scope" ? "scope" : "Thumbprint";
            claims.RemoveAll(c => c.Type == type); claims.Add(new(type, "wrong"));
        }
        if (variant is "uppercase-client" or "uppercase-scope" or "uppercase-sub" or "lowercase-thumb")
        {
            var type = variant == "uppercase-client" ? "client_id" : variant == "uppercase-scope" ? "scope" : variant == "uppercase-sub" ? "sub" : "Thumbprint";
            var original = claims.Single(c => c.Type == type); claims.Remove(original);
            claims.Add(new(variant == "lowercase-thumb" ? "thumbprint" : type.ToUpperInvariant(), original.Value));
        }
        using var wrong = RSA.Create(2048);
        var key = new RsaSecurityKey(variant == "wrong-signature" ? wrong : rsa) { KeyId = "synthetic-smart-home" };
        var now = DateTime.UtcNow;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(variant == "wrong-issuer" ? "https://wrong.example.test/openidc" : issuer,
            variant == "wrong-audience" ? "wrong" : variant == "double-slash-audience" ? audience + "//" : audience, claims, variant == "future" ? now.AddMinutes(5) : now.AddHours(-2),
            variant == "expired" ? now.AddMinutes(-5) : now.AddHours(1), new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
    }
    private async Task<HttpResponseMessage> Send(string variant = "owner", string suffix = "/access", string method = "GET", object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), Api + suffix);
        if (variant != "missing") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", variant == "malformed" ? "invalid" : Jwt(variant));
        if (variant == "duplicate-authorization") { request.Headers.Remove("Authorization"); request.Headers.TryAddWithoutValidation("Authorization", new[] { "Bearer " + Jwt(), "Bearer " + Jwt() }); }
        request.Headers.Add("X-Correlation-Id", "smart-home-contract");
        if (body != null) request.Content = JsonContent.Create(body);
        sentAt = DateTimeOffset.UtcNow;
        var response = await client.SendAsync(request);
        receivedAt = DateTimeOffset.UtcNow;
        PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-contract");
        Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
        return response;
    }
    [TestCase("missing")][TestCase("malformed")][TestCase("wrong-signature")][TestCase("wrong-issuer")]
    [TestCase("wrong-audience")][TestCase("expired")][TestCase("future")][TestCase("wrong-client")][TestCase("wrong-scope")][TestCase("id-token")]
    [TestCase("uppercase-client")][TestCase("uppercase-scope")][TestCase("double-slash-audience")][TestCase("duplicate-authorization")]
    [Category("SmartHomeHttp")] public async Task InvalidOwnerAuthenticationIsChallenged(string variant)
    {
        using var response = await Send(variant);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        Assert.That(response.Headers.WwwAuthenticate.Count, Is.EqualTo(1)); Assert.That(response.Headers.WwwAuthenticate.Single().Scheme, Is.EqualTo("Bearer"));
        if (variant == "missing") Assert.That(response.Headers.WwwAuthenticate.Single().Parameter, Is.Null);
        else Assert.That(response.Headers.WwwAuthenticate.Single().Parameter, Does.Contain("error=\"invalid_token\""));
    }
    [TestCase("other")][TestCase("unconfirmed")][TestCase("empty-guid")][TestCase("missing-cert")][TestCase("unknown")]
    [TestCase("missing-sub")][TestCase("missing-thumb")][TestCase("wrong-thumb")]
    [TestCase("uppercase-sub")][TestCase("lowercase-thumb")]
    [Category("SmartHomeHttp")] public async Task ValidTokensStillRequireCurrentPinnedOwner(string variant)
    {
        using var response = await Send(variant);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }
    [Test] [Category("SmartHomeHttp")] public async Task AccessUsesRealMetadataAndOverridesForgedOwnerClaim()
    {
        using var response = await Send(); await Json(response, new { allowed = true });
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(metadataReads, Is.GreaterThan(0)); Assert.That(jwksReads, Is.GreaterThan(0));
    }
    [TestCase("/access?access_token=ignored")][TestCase("?access_token=ignored")]
    [Category("SmartHomeHttp")] public async Task QueryTokenIsRejectedAtHttpsBoundary(string suffix)
    {
        using var response = await Send(suffix: suffix); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }
    [TestCase(" ")][TestCase("bad\nname")]
    [Category("SmartHomeHttp")] public async Task InvalidHomeNameReturnsDomainErrorWithoutCreatingAnything(string name)
    {
        using var response = await Send(suffix: "/homes", method: "POST", body: new { name });
        if (name != " ") { await Json(response, new { error = "invalid_name" }, HttpStatusCode.BadRequest); return; }
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var actual = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(actual["traceId"]!.GetValue<string>(), Is.Not.Empty); actual.Remove("traceId");
        Assert.That(JsonNode.DeepEquals(actual, JsonNode.Parse("{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.1\",\"title\":\"One or more validation errors occurred.\",\"status\":400,\"errors\":{\"Name\":[\"The Name field is required.\"]}}")), Is.True);
    }
    [Test] [Category("SmartHomeHttp")] public async Task DashboardProjectsOnlyOwnerHomesAndPersistsOfflineCommandExpiry()
    {
        using (var empty = await Send(suffix: ""))
        {
            var body = await Dashboard(empty); Assert.That(body.Homes, Is.Empty);
        }
        var time = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var devices = new List<DeviceDto> { new() { Id = "synthetic-plug", Name = "Fixture plug", Model = "synthetic", Online = true,
            Capabilities = new[] { "power.read", "temperature.read" }, Power = true, TemperatureCelsius = 21.5, UpdatedAt = time } };
        var home = new SmartHomeDb { Id = env.Id("home"), OwnerId = env.Id("owner"), Name = "Owned home", Generation = 1,
            LastSeenAt = time, SnapshotAt = time, DevicesJson = JsonSerializer.Serialize(devices) };
        var commands = new[] { "queued", "sent", "succeeded" }.Select((status, index) => new SmartHomeCommandDb {
            Id = env.Id("command" + index), HomeId = home.Id, DeviceId = "synthetic-plug", On = true,
            CreatedAt = time.AddSeconds(index), ExpiresAt = time.AddMinutes(1), Status = status, SentAt = status == "sent" ? time : null }).ToArray();
        using (var db = env.Db())
        {
            db.SmartHomes.AddRange(home, new SmartHomeDb { Id = env.Id("foreign-home"), OwnerId = env.Id("other"), Name = "Foreign home", Generation = 1 });
            db.SmartHomeCommands.AddRange(commands); await db.SaveChangesAsync();
        }
        var nonCommands = await env.Snapshot(false);
        DashboardDto expectedDashboard = null!;
        Dictionary<Guid, DateTimeOffset?> completed = null!;
        using (var response = await Send(suffix: ""))
        {
            var actual = await Dashboard(response);
            var expected = new DashboardDto { ServerTime = actual.ServerTime, Homes = new() { new HomeDto { Id = home.Id, Name = home.Name,
                Online = false, Stale = true, LastSeenAt = time, SnapshotAt = time, Devices = devices,
                Commands = commands.Reverse().Select(command => new CommandDto { Id = command.Id, HomeId = home.Id, DeviceId = command.DeviceId, On = command.On,
                    CreatedAt = command.CreatedAt, ExpiresAt = command.ExpiresAt, SentAt = command.SentAt,
                    Status = command.Status == "queued" ? "expired" : command.Status == "sent" ? "unknown" : command.Status,
                    CompletedAt = command.Status == "succeeded" ? null : actual.ServerTime, ErrorCode = command.Status == "succeeded" ? null : "connection_lost" }).ToList() } } };
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual, WebJson), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
            expectedDashboard = expected;
            using var db = env.Db(); var persisted = await db.SmartHomeCommands.AsNoTracking().ToArrayAsync();
            completed = persisted.ToDictionary(command => command.Id, command => command.CompletedAt);
            Assert.That(persisted.Length, Is.EqualTo(3));
            foreach (var original in commands)
            {
                var row = persisted.Single(row => row.Id == original.Id);
                var dto = expected.Homes.Single().Commands.Single(command => command.Id == row.Id);
                Assert.That((row.HomeId, row.DeviceId, row.On, row.CreatedAt, row.ExpiresAt, row.SentAt, row.ConnectionId),
                    Is.EqualTo((original.HomeId, original.DeviceId, original.On, original.CreatedAt, original.ExpiresAt, original.SentAt, original.ConnectionId)));
                Assert.That((row.Status, row.ErrorCode), Is.EqualTo((dto.Status, dto.ErrorCode)));
                if (dto.CompletedAt.HasValue) Assert.That((row.CompletedAt!.Value - dto.CompletedAt.Value).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
                else Assert.That(row.CompletedAt, Is.Null);
            }
        }
        Assert.That(await env.Snapshot(false), Is.EqualTo(nonCommands)); snapshot = await env.Snapshot();
        using var repeat = await Send(suffix: ""); var again = await Dashboard(repeat); Assert.That(again.Homes.Count, Is.EqualTo(1));
        expectedDashboard.ServerTime = again.ServerTime;
        foreach (var command in expectedDashboard.Homes.Single().Commands) command.CompletedAt = completed[command.Id];
        Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(again, WebJson), JsonSerializer.SerializeToNode(expectedDashboard, WebJson)), Is.True);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        await VerifyOnlineDashboardAndCommandLimit(expectedDashboard);
    }
    private async Task VerifyOnlineDashboardAndCommandLimit(DashboardDto existing)
    {
        var clock = DateTimeOffset.UtcNow;
        var time = new DateTimeOffset(clock.Ticks - clock.Ticks % 10, TimeSpan.Zero);
        var variants = new[] { "fresh", "awaiting", "old-snapshot", "before-connection", "old-heartbeat", "expired-token", "missing-connection", "missing-token", "limit", "missing-heartbeat", "missing-token-expiry", "missing-snapshot", "missing-connected-at" };
        var homes = variants.Select((variant, index) => new SmartHomeDb {
            Id = env.Id("online-" + variant), OwnerId = env.Id("owner"), Name = $"Online {index:D2} {variant}",
            Generation = 17, ConnectionId = "synthetic-connection", TokenHash = "synthetic-token-hash-" + variant,
            TokenExpiresAt = time.AddHours(1), LastSeenAt = time, SnapshotAt = time, ConnectedAt = time.AddMinutes(-1)
        }).ToArray();
        homes[1].AwaitingSnapshot = true;
        homes[2].SnapshotAt = time.AddMinutes(-2); homes[2].ConnectedAt = time.AddMinutes(-3);
        homes[3].SnapshotAt = time.AddSeconds(-5); homes[3].ConnectedAt = time;
        homes[4].LastSeenAt = time.AddMinutes(-2); homes[5].TokenExpiresAt = time.AddMinutes(-2);
        homes[6].ConnectionId = null; homes[7].TokenHash = null;
        homes[9].LastSeenAt = null; homes[10].TokenExpiresAt = null;
        homes[11].SnapshotAt = null; homes[12].ConnectedAt = null;
        var commands = new List<SmartHomeCommandDb>();
        foreach (var (label, status, overdue) in new[] {
            ("overdue-queued", "queued", true), ("overdue-sent", "sent", true),
            ("future-queued", "queued", false), ("future-sent", "sent", false),
            ("terminal-success", "confirmed", true), ("terminal-failed", "failed", true) })
        {
            var terminal = status is "confirmed" or "failed";
            commands.Add(new SmartHomeCommandDb { Id = env.Id(label), HomeId = homes[0].Id, DeviceId = "synthetic-plug", On = true,
                CreatedAt = time.AddMinutes(-10).AddSeconds(commands.Count), ExpiresAt = overdue ? time.AddMinutes(-1) : time.AddHours(1),
                SentAt = status == "sent" || terminal ? time.AddMinutes(-2) : null, Status = status, ConnectionId = "synthetic-command-connection",
                CompletedAt = terminal ? time.AddMinutes(-1) : null, ErrorCode = status == "failed" ? "synthetic_failure" : null });
        }
        for (var index = 0; index < 101; index++)
            commands.Add(new SmartHomeCommandDb { Id = env.Id("limit-command-" + index), HomeId = homes[8].Id, DeviceId = "synthetic-plug",
                On = index % 2 == 0, CreatedAt = time.AddMinutes(-10).AddSeconds(index), ExpiresAt = time.AddMinutes(-1),
                Status = index == 0 ? "queued" : "confirmed", CompletedAt = index == 0 ? null : time.AddSeconds(-30) });
        commands.Add(new SmartHomeCommandDb { Id = env.Id("foreign-pending"), HomeId = env.Id("foreign-home"), DeviceId = "synthetic-plug",
            CreatedAt = time.AddMinutes(-10), ExpiresAt = time.AddMinutes(-1), Status = "queued" });
        commands.Add(new SmartHomeCommandDb { Id = env.Id("foreign-sent"), HomeId = env.Id("foreign-home"), DeviceId = "synthetic-plug",
            CreatedAt = time.AddMinutes(-9), ExpiresAt = time.AddMinutes(-1), SentAt = time.AddMinutes(-8), Status = "sent" });
        foreach (var status in new[] { "queued", "sent" })
            commands.Add(new SmartHomeCommandDb { Id = env.Id("offline-future-" + status), HomeId = homes[4].Id, DeviceId = "synthetic-plug",
                CreatedAt = time.AddMinutes(status == "queued" ? -10 : -9), ExpiresAt = time.AddHours(1),
                SentAt = status == "sent" ? time.AddMinutes(-8) : null, Status = status });
        using (var db = env.Db()) { db.SmartHomes.AddRange(homes); db.SmartHomeCommands.AddRange(commands); await db.SaveChangesAsync(); }
        var nonCommands = await env.Snapshot(false);
        SmartHomeCommandDb[] original;
        using (var db = env.Db()) original = await db.SmartHomeCommands.AsNoTracking().OrderBy(command => command.Id).ToArrayAsync();
        var lost = new HashSet<Guid> { env.Id("offline-future-queued"), env.Id("offline-future-sent") };
        var changed = new HashSet<Guid>(lost) { env.Id("overdue-queued"), env.Id("overdue-sent"), env.Id("limit-command-0") };
        DashboardDto expected;
        using (var response = await Send(suffix: ""))
        {
            var actual = await Dashboard(response);
            Assert.That(receivedAt, Is.LessThan(time.AddSeconds(10)), "Fixture setup and HTTP must finish within the heartbeat/snapshot safety margin.");
            expected = new DashboardDto { ServerTime = actual.ServerTime, Homes = existing.Homes.Concat(homes.Select((home, index) => new HomeDto {
                Id = home.Id, Name = home.Name, Online = index < 4 || index is 8 or 11 or 12, Stale = index != 0 && index != 8,
                LastSeenAt = home.LastSeenAt, SnapshotAt = home.SnapshotAt,
                Commands = original.Where(command => command.HomeId == home.Id).OrderByDescending(command => command.CreatedAt).Take(100).Select(command => new CommandDto {
                    Id = command.Id, HomeId = command.HomeId, DeviceId = command.DeviceId, On = command.On,
                    CreatedAt = command.CreatedAt, ExpiresAt = command.ExpiresAt, SentAt = command.SentAt,
                    Status = changed.Contains(command.Id) ? command.Status == "queued" ? "expired" : "unknown" : command.Status,
                    CompletedAt = changed.Contains(command.Id) ? actual.ServerTime : command.CompletedAt,
                    ErrorCode = changed.Contains(command.Id) ? lost.Contains(command.Id) ? "connection_lost" : "command_timeout" : command.ErrorCode
                }).ToList()
            })).OrderBy(home => home.Name, StringComparer.Ordinal).ToList() };
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual, WebJson), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
            var limited = actual.Homes.Single(home => home.Id == homes[8].Id).Commands;
            Assert.That(limited.Count, Is.EqualTo(100)); Assert.That(limited.Any(command => command.Id == env.Id("limit-command-0")), Is.False);
            using var db = env.Db(); var persisted = await db.SmartHomeCommands.AsNoTracking().OrderBy(command => command.Id).ToArrayAsync();
            Assert.That(persisted.Select(command => command.Id), Is.EqualTo(original.Select(command => command.Id)));
            foreach (var row in persisted)
            {
                var before = original.Single(command => command.Id == row.Id);
                if (changed.Contains(row.Id))
                {
                    Assert.That((row.CompletedAt!.Value - actual.ServerTime).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
                    before.Status = before.Status == "queued" ? "expired" : "unknown";
                    before.CompletedAt = row.CompletedAt; before.ErrorCode = lost.Contains(row.Id) ? "connection_lost" : "command_timeout";
                }
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(row), JsonSerializer.SerializeToNode(before)), Is.True, "Only expected timeout columns may change: " + row.Id);
            }
            foreach (var command in expected.Homes.SelectMany(home => home.Commands))
                command.CompletedAt = persisted.Single(row => row.Id == command.Id).CompletedAt;
        }
        Assert.That(await env.Snapshot(false), Is.EqualTo(nonCommands)); snapshot = await env.Snapshot();
        using var repeat = await Send(suffix: ""); var again = await Dashboard(repeat);
        Assert.That(receivedAt, Is.LessThan(time.AddSeconds(10)), "Repeat must remain inside the fixture safety margin.");
        expected.ServerTime = again.ServerTime;
        Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(again, WebJson), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }
    [Test, Category("SmartHomeCreateHttp")]
    public async Task HomeCreationPersistsOnlyHashedEnrollmentAndSerializesOwnerLimit()
    {
        using (var db = env.Db())
        {
            Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Creation category requires its own untouched baseline.");
            db.SmartHomes.Add(new SmartHomeDb { Id = env.Id("creation-foreign"), OwnerId = env.Id("other"), Name = "Foreign home", Generation = 7 });
            await db.SaveChangesAsync();
        }
        snapshot = await env.Snapshot();
        var nonHomes = await env.Snapshot(includeHomes: false);
        async Task<Dictionary<Guid, SmartHomeDb>> ReadHomes()
        {
            using var db = env.Db(); return await db.SmartHomes.AsNoTracking().ToDictionaryAsync(home => home.Id);
        }
        var preserved = await ReadHomes();
        var secrets = new HashSet<string>();
        var ids = new HashSet<Guid>();
        async Task AssertPreserved()
        {
            var actual = await ReadHomes();
            foreach (var (id, before) in preserved)
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual[id]), JsonSerializer.SerializeToNode(before)), Is.True, "Existing home must stay unchanged: " + id);
            Assert.That(await env.Snapshot(includeHomes: false), Is.EqualTo(nonHomes));
        }
        HttpRequestMessage CreationRequest(string name, string? rawBody = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Api + "/homes");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Jwt());
            request.Headers.Add("X-Correlation-Id", "smart-home-contract");
            request.Content = rawBody == null ? JsonContent.Create(new { name }) : new StringContent(rawBody, Encoding.UTF8, "application/json");
            return request;
        }
        async Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)> SendCreation(HttpRequestMessage request, CancellationToken cancellation = default)
        {
            var before = DateTimeOffset.UtcNow; var response = await client.SendAsync(request, cancellation); var after = DateTimeOffset.UtcNow;
            PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-contract");
            Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            return (response, before, after);
        }
        async Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)> Post(string name, string? rawBody = null)
        {
            using var request = CreationRequest(name, rawBody); return await SendCreation(request);
        }
        async Task VerifyCreated(HttpResponseMessage response, string name, DateTimeOffset before, DateTimeOffset after)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "homeId", "enrollmentSecret", "expiresAt" }));
            var dto = raw.Deserialize<EnrollmentDto>(WebJson)!;
            Assert.That(dto.HomeId, Is.Not.EqualTo(Guid.Empty)); Assert.That(ids.Add(dto.HomeId), Is.True);
            Assert.That(dto.EnrollmentSecret, Does.Match("\\A[A-Za-z0-9_-]{43}\\z")); Assert.That(secrets.Add(dto.EnrollmentSecret), Is.True);
            Assert.That(Base64UrlEncoder.DecodeBytes(dto.EnrollmentSecret).Length, Is.EqualTo(32));
            Assert.That(dto.ExpiresAt, Is.InRange(before.AddMinutes(10), after.AddMinutes(10)));
            var homes = await ReadHomes(); Assert.That(homes.ContainsKey(dto.HomeId), Is.True); var row = homes[dto.HomeId];
            Assert.That((row.EnrollmentExpiresAt!.Value - dto.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
            var expected = new SmartHomeDb { Id = dto.HomeId, OwnerId = env.Id("owner"), Name = name.Trim(), Generation = 1,
                EnrollmentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dto.EnrollmentSecret))), EnrollmentExpiresAt = row.EnrollmentExpiresAt };
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(row), JsonSerializer.SerializeToNode(expected)), Is.True);
            Assert.That(JsonSerializer.Serialize(row), Does.Not.Contain(dto.EnrollmentSecret));
            await AssertPreserved(); preserved.Add(row.Id, row);
        }
        foreach (var variant in new[] { "missing", "malformed", "other" })
        {
            using var response = await Send(variant, "/homes", "POST", new { name = "Unauthorized" });
            Assert.That(response.StatusCode, Is.EqualTo(variant == "other" ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized));
            Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            if (variant == "other") Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            else { Assert.That(response.Headers.WwwAuthenticate.Single().Scheme, Is.EqualTo("Bearer"));
                Assert.That(response.Headers.WwwAuthenticate.Single().Parameter, variant == "missing" ? Is.Null : Does.Contain("error=\"invalid_token\"")); }
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        var unicode80 = string.Concat(Enumerable.Repeat("\U0001F600", 40)); Assert.That(unicode80.Length, Is.EqualTo(80));
        foreach (var body in new object[] { new { name = " " }, new { }, new { name = unicode80 + "x" } })
        {
            using var response = await Send(suffix: "/homes", method: "POST", body: body);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw["traceId"]!.GetValue<string>(), Is.Not.Empty); raw.Remove("traceId");
            var name = JsonSerializer.SerializeToNode(body)!["name"]?.GetValue<string>();
            var message = name?.Length > 80 ? "The field Name must be a string with a minimum length of 1 and a maximum length of 80." : "The Name field is required.";
            Assert.That(JsonNode.DeepEquals(raw, JsonSerializer.SerializeToNode(new { type = "https://tools.ietf.org/html/rfc9110#section-15.5.1", title = "One or more validation errors occurred.", status = 400, errors = new { Name = new[] { message } } })), Is.True);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        using (var invalid = await Send(suffix: "/homes", method: "POST", body: new { name = "bad\nname" }))
            await Json(invalid, new { error = "invalid_name" }, HttpStatusCode.BadRequest);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        foreach (var name in new[] { "  Trimmed home  ", unicode80 }.Concat(Enumerable.Range(2, 7).Select(index => "Created " + index)))
        {
            var selected = JsonSerializer.Serialize(name);
            var rawBody = name switch {
                "Created 2" => "{\"Name\":\"ignored\",\"name\":" + selected + "}",
                "Created 3" => "{\"name\":\"ignored\",\"Name\":" + selected + "}",
                "Created 4" => "{\"name\":\"old\",\"Name\":\"ignored\",\"name\":" + selected + "}",
                _ => null
            };
            var result = await Post(name, rawBody); using var response = result.Response;
            await VerifyCreated(response, name, result.Before, result.After);
            Assert.That((await ReadHomes()).Count, Is.EqualTo(preserved.Count)); snapshot = await env.Snapshot();
        }
        Assert.That(ids.Count, Is.EqualTo(9));
        var raceNames = new[] { "Race A", "Race B" };
        using var requestA = CreationRequest(raceNames[0]); using var requestB = CreationRequest(raceNames[1]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var locker = new NpgsqlConnection(env.Connection); await locker.OpenAsync(deadline.Token);
        await using var observer = new NpgsqlConnection(env.Connection); await observer.OpenAsync(deadline.Token);
        await using var transaction = await locker.BeginTransactionAsync(deadline.Token);
        Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)>[] pending;
        try
        {
            await using (var command = locker.CreateCommand())
            {
                command.Transaction = transaction; command.CommandText = "SELECT pg_advisory_xact_lock(72417022153401)";
                await command.ExecuteNonQueryAsync(deadline.Token);
            }
            pending = new[] { SendCreation(requestA, deadline.Token), SendCreation(requestB, deadline.Token) };
            var observedWait = false;
            for (var attempt = 0; attempt < 160; attempt++)
            {
                await using var command = observer.CreateCommand();
                command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND wait_event='advisory' AND query LIKE '%72417022153401%')";
                observedWait = (bool)(await command.ExecuteScalarAsync(deadline.Token))!;
                if (observedWait) break;
                await Task.Delay(50, deadline.Token);
            }
            Assert.That(observedWait, Is.True, "Observe the HTTP host waiting on the shared SmartHome transaction lock.");
            Assert.That(pending.All(task => !task.IsCompleted), Is.True, "Both prepared requests must overlap before the lock is released.");
        }
        finally { await transaction.RollbackAsync(CancellationToken.None); }
        var race = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.That(race.Count(result => result.Response.StatusCode == HttpStatusCode.OK), Is.EqualTo(1));
            Assert.That(race.Count(result => result.Response.StatusCode == HttpStatusCode.Conflict), Is.EqualTo(1));
            for (var index = 0; index < race.Length; index++)
                if (race[index].Response.StatusCode == HttpStatusCode.OK)
                    await VerifyCreated(race[index].Response, raceNames[index], race[index].Before, race[index].After);
                else await Json(race[index].Response, new { error = "home_limit" }, HttpStatusCode.Conflict);
        }
        finally { foreach (var result in race) result.Response.Dispose(); }
        Assert.That(ids.Count, Is.EqualTo(10)); Assert.That(secrets.Count, Is.EqualTo(10));
        Assert.That((await ReadHomes()).Count, Is.EqualTo(11)); await AssertPreserved(); snapshot = await env.Snapshot();
        var capped = await Post("Still capped"); using (capped.Response) await Json(capped.Response, new { error = "home_limit" }, HttpStatusCode.Conflict);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        using (var response = await Send(suffix: ""))
        {
            var actual = await Dashboard(response);
            using var db = env.Db();
            var orderedIds = await db.SmartHomes.Where(home => home.OwnerId == env.Id("owner")).OrderBy(home => home.Name).Select(home => home.Id).ToArrayAsync();
            Assert.That(actual.Homes.Select(home => home.Id), Is.EqualTo(orderedIds), "Dashboard must use the database name collation.");
            var expected = new DashboardDto { ServerTime = actual.ServerTime, Homes = preserved.Values.Where(home => home.OwnerId == env.Id("owner"))
                .OrderBy(home => home.Id).Select(home => new HomeDto { Id = home.Id, Name = home.Name, Online = false, Stale = true }).ToList() };
            actual.Homes = actual.Homes.OrderBy(home => home.Id).ToList();
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual, WebJson), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
        }
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }
    [Test, Category("SmartHomeEnrollHttp")]
    public async Task AnonymousEnrollmentConsumesSecretsAtomicallyAndEnforcesRateLimit()
    {
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Enrollment category requires a fresh baseline.");
        var invitations = new List<EnrollmentDto>();
        foreach (var name in new[] { "Enroll first", "Enroll race", "Enroll rate capped" })
        {
            using var response = await Send(suffix: "/homes", method: "POST", body: new { name });
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "homeId", "enrollmentSecret", "expiresAt" }));
            var invitation = raw.Deserialize<EnrollmentDto>(WebJson)!;
            Assert.That(invitation.EnrollmentSecret, Does.Match("\\A[A-Za-z0-9_-]{43}\\z"));
            Assert.That(invitation.ExpiresAt, Is.InRange(sentAt.AddMinutes(10), receivedAt.AddMinutes(10)));
            invitations.Add(invitation);
        }
        Assert.That(invitations.Select(invitation => invitation.HomeId).Distinct().Count(), Is.EqualTo(3));
        Assert.That(invitations.Select(invitation => invitation.EnrollmentSecret).Distinct().Count(), Is.EqualTo(3));
        var expiredSecret = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var foreignSecret = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        using (var db = env.Db())
        {
            db.SmartHomes.AddRange(
                new SmartHomeDb { Id = env.Id("enroll-expired"), OwnerId = env.Id("owner"), Name = "Expired enrollment", Generation = 3,
                    EnrollmentHash = Hash(expiredSecret), EnrollmentExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
                new SmartHomeDb { Id = env.Id("enroll-foreign"), OwnerId = env.Id("other"), Name = "Foreign enrollment", Generation = 4,
                    EnrollmentHash = Hash(foreignSecret), EnrollmentExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) });
            await db.SaveChangesAsync();
        }
        snapshot = await env.Snapshot(); var nonHomes = await env.Snapshot(includeHomes: false);
        async Task<Dictionary<Guid, SmartHomeDb>> ReadHomes()
        { using var db = env.Db(); return await db.SmartHomes.AsNoTracking().ToDictionaryAsync(home => home.Id); }
        var expectedHomes = await ReadHomes();
        foreach (var invitation in invitations)
        {
            var home = expectedHomes[invitation.HomeId]; Assert.That(home.EnrollmentHash, Is.EqualTo(Hash(invitation.EnrollmentSecret)));
            Assert.That((home.EnrollmentExpiresAt!.Value - invitation.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
        }
        HttpRequestMessage Request(Guid home, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Api + "/agent/homes/" + home + "/enroll");
            request.Headers.Add("X-Correlation-Id", "smart-home-enrollment"); request.Content = JsonContent.Create(body);
            Assert.That(request.Headers.Authorization, Is.Null); return request;
        }
        async Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)> SendAnonymous(HttpRequestMessage request, CancellationToken cancellation = default)
        {
            var before = DateTimeOffset.UtcNow; var response = await client.SendAsync(request, cancellation); var after = DateTimeOffset.UtcNow;
            PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-enrollment");
            Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            if (response.StatusCode != HttpStatusCode.TooManyRequests) Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            return (response, before, after);
        }
        async Task AssertAllRows()
        {
            var actual = await ReadHomes(); Assert.That(actual.Keys, Is.EquivalentTo(expectedHomes.Keys));
            foreach (var (id, expected) in expectedHomes)
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual[id]), JsonSerializer.SerializeToNode(expected)), Is.True, "Only consumed enrollment and issued token fields may change: " + id);
            Assert.That(await env.Snapshot(includeHomes: false), Is.EqualTo(nonHomes));
        }
        var tokens = new HashSet<string>();
        async Task VerifyToken(HttpResponseMessage response, Guid homeId, DateTimeOffset before, DateTimeOffset after)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "homeId", "token", "expiresAt" }));
            var token = raw.Deserialize<AgentTokenDto>(WebJson)!;
            Assert.That(token.HomeId, Is.EqualTo(homeId)); Assert.That(token.Token, Does.Match("\\A[A-Za-z0-9_-]{43}\\z"));
            Assert.That(Base64UrlEncoder.DecodeBytes(token.Token).Length, Is.EqualTo(32)); Assert.That(tokens.Add(token.Token), Is.True);
            Assert.That(invitations.Select(invitation => invitation.EnrollmentSecret), Does.Not.Contain(token.Token));
            Assert.That(token.ExpiresAt, Is.InRange(before.AddDays(90), after.AddDays(90)));
            var actual = (await ReadHomes())[homeId];
            Assert.That((actual.TokenExpiresAt!.Value - token.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
            var expected = expectedHomes[homeId]; expected.EnrollmentHash = null; expected.EnrollmentExpiresAt = null;
            expected.TokenHash = Hash(token.Token); expected.TokenExpiresAt = actual.TokenExpiresAt;
            Assert.That(JsonSerializer.Serialize(actual), Does.Not.Contain(token.Token));
            await AssertAllRows(); snapshot = await env.Snapshot();
        }
        var firstPermitAt = DateTimeOffset.UtcNow;
        // The real fixed-window limiter allows ten requests per peer, including MVC validation failures.
        foreach (var body in new object[] { new { }, new { enrollmentSecret = new string('a', 31) } })
        {
            using var request = Request(invitations[0].HomeId, body); var result = await SendAnonymous(request); using var response = result.Response;
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw["traceId"]!.GetValue<string>(), Is.Not.Empty); raw.Remove("traceId");
            var provided = JsonSerializer.SerializeToNode(body)!["enrollmentSecret"] != null;
            var message = provided ? "The field EnrollmentSecret must be a string with a minimum length of 32 and a maximum length of 256." : "The EnrollmentSecret field is required.";
            Assert.That(JsonNode.DeepEquals(raw, JsonSerializer.SerializeToNode(new { type = "https://tools.ietf.org/html/rfc9110#section-15.5.1", title = "One or more validation errors occurred.", status = 400, errors = new { EnrollmentSecret = new[] { message } } })), Is.True);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        foreach (var (home, secret, forbidden) in new[] {
            (env.Id("enroll-unknown"), invitations[0].EnrollmentSecret, false),
            (invitations[0].HomeId, Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)), false),
            (env.Id("enroll-expired"), expiredSecret, false), (env.Id("enroll-foreign"), foreignSecret, true) })
        {
            using var request = Request(home, new { enrollmentSecret = secret }); var result = await SendAnonymous(request); using var response = result.Response;
            await Json(response, new { error = forbidden ? "forbidden" : "invalid_enrollment" }, forbidden ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        using (var request = Request(invitations[0].HomeId, new { enrollmentSecret = invitations[0].EnrollmentSecret }))
        {
            var result = await SendAnonymous(request); using var response = result.Response;
            await VerifyToken(response, invitations[0].HomeId, result.Before, result.After);
        }
        using (var request = Request(invitations[0].HomeId, new { enrollmentSecret = invitations[0].EnrollmentSecret }))
        {
            var result = await SendAnonymous(request); using var response = result.Response;
            await Json(response, new { error = "invalid_enrollment" }, HttpStatusCode.Unauthorized);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        using var requestA = Request(invitations[1].HomeId, new { enrollmentSecret = invitations[1].EnrollmentSecret });
        using var requestB = Request(invitations[1].HomeId, new { enrollmentSecret = invitations[1].EnrollmentSecret });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var locker = new NpgsqlConnection(env.Connection); await locker.OpenAsync(deadline.Token);
        await using var observer = new NpgsqlConnection(env.Connection); await observer.OpenAsync(deadline.Token);
        await using var transaction = await locker.BeginTransactionAsync(deadline.Token);
        Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)>[] pending;
        try
        {
            await using (var command = locker.CreateCommand())
            { command.Transaction = transaction; command.CommandText = "SELECT pg_advisory_xact_lock(72417022153401)"; await command.ExecuteNonQueryAsync(deadline.Token); }
            pending = new[] { SendAnonymous(requestA, deadline.Token), SendAnonymous(requestB, deadline.Token) };
            var observedWait = false;
            for (var attempt = 0; attempt < 160; attempt++)
            {
                await using var command = observer.CreateCommand();
                command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND wait_event='advisory' AND query LIKE '%72417022153401%')";
                observedWait = (bool)(await command.ExecuteScalarAsync(deadline.Token))!;
                if (observedWait) break; await Task.Delay(50, deadline.Token);
            }
            Assert.That(observedWait, Is.True); Assert.That(pending.All(task => !task.IsCompleted), Is.True);
        }
        finally { await transaction.RollbackAsync(CancellationToken.None); }
        var race = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.That(race.Count(result => result.Response.StatusCode == HttpStatusCode.OK), Is.EqualTo(1));
            Assert.That(race.Count(result => result.Response.StatusCode == HttpStatusCode.Unauthorized), Is.EqualTo(1));
            foreach (var result in race)
                if (result.Response.StatusCode == HttpStatusCode.OK) await VerifyToken(result.Response, invitations[1].HomeId, result.Before, result.After);
                else await Json(result.Response, new { error = "invalid_enrollment" }, HttpStatusCode.Unauthorized);
        }
        finally { foreach (var result in race) result.Response.Dispose(); }
        Assert.That(tokens.Count, Is.EqualTo(2)); await AssertAllRows(); snapshot = await env.Snapshot();
        using (var request = Request(invitations[2].HomeId, new { enrollmentSecret = invitations[2].EnrollmentSecret }))
        {
            var result = await SendAnonymous(request); using var response = result.Response;
            Assert.That(result.After, Is.LessThan(firstPermitAt.AddSeconds(50)), "All eleven enrollment requests must stay inside the fixed-window safety margin.");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            Assert.That(response.Headers.CacheControl, Is.Null); Assert.That(response.Headers.RetryAfter, Is.Null);
        }
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot)); await AssertAllRows();
    }
    [Test, Category("SmartHomeOwnerLifecycleHttp")]
    public async Task OwnerReenrollmentAndRevocationPreserveRowsAndRotateCredentialsAtomically()
    {
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Lifecycle category requires a fresh baseline.");
        var invitations = new List<EnrollmentDto>();
        foreach (var name in new[] { "Lifecycle A", "Lifecycle B" })
        {
            using var response = await Send(suffix: "/homes", method: "POST", body: new { name });
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            invitations.Add((await response.Content.ReadFromJsonAsync<EnrollmentDto>(WebJson))!);
        }
        var homeA = invitations[0].HomeId; var homeB = invitations[1].HomeId; var foreign = env.Id("lifecycle-foreign");
        var stamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var db = env.Db())
        {
            db.SmartHomes.Add(new SmartHomeDb { Id = foreign, OwnerId = env.Id("other"), Name = "Foreign lifecycle", Generation = 17 });
            foreach (var home in new[] { homeA, homeB, foreign })
                foreach (var (label, status, future) in new[] { ("queued-past", "queued", false), ("queued-future", "queued", true),
                    ("sent-past", "sent", false), ("sent-future", "sent", true), ("confirmed", "confirmed", false), ("failed", "failed", false) })
                    db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id(home + label), HomeId = home, DeviceId = "synthetic-plug", On = true,
                        CreatedAt = stamp, ExpiresAt = future ? new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero) : stamp.AddMinutes(1),
                        SentAt = status == "sent" || status is "confirmed" or "failed" ? stamp.AddSeconds(1) : null,
                        Status = status, ConnectionId = "synthetic-command", CompletedAt = status is "confirmed" or "failed" ? stamp.AddSeconds(2) : null,
                        ErrorCode = status == "failed" ? "synthetic_failure" : null });
            await db.SaveChangesAsync();
        }
        async Task<Dictionary<Guid, SmartHomeDb>> ReadHomes()
        { using var db = env.Db(); return await db.SmartHomes.AsNoTracking().ToDictionaryAsync(home => home.Id); }
        async Task<Dictionary<Guid, SmartHomeCommandDb>> ReadCommands()
        { using var db = env.Db(); return await db.SmartHomeCommands.AsNoTracking().ToDictionaryAsync(command => command.Id); }
        var expectedHomes = await ReadHomes(); var expectedCommands = await ReadCommands();
        var unrelated = await env.Snapshot(includeCommands: false, includeHomes: false); snapshot = await env.Snapshot();
        string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        async Task AssertState()
        {
            var homes = await ReadHomes(); var commands = await ReadCommands();
            Assert.That(homes.Keys, Is.EquivalentTo(expectedHomes.Keys)); Assert.That(commands.Keys, Is.EquivalentTo(expectedCommands.Keys));
            foreach (var (id, expected) in expectedHomes)
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(homes[id]), JsonSerializer.SerializeToNode(expected)), Is.True, "Unexpected home mutation: " + id);
            foreach (var (id, expected) in expectedCommands)
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(commands[id]), JsonSerializer.SerializeToNode(expected)), Is.True, "Unexpected command mutation: " + id);
            Assert.That(await env.Snapshot(includeCommands: false, includeHomes: false), Is.EqualTo(unrelated));
            snapshot = await env.Snapshot();
        }
        HttpRequestMessage OwnerRequest(Guid home, string operation, string variant = "owner")
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Api + "/homes/" + home + "/" + operation);
            if (variant != "missing") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", variant == "malformed" ? "invalid" : Jwt(variant));
            request.Headers.Add("X-Correlation-Id", "smart-home-lifecycle"); return request;
        }
        async Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)> Call(HttpRequestMessage request, CancellationToken cancellation = default)
        {
            var before = DateTimeOffset.UtcNow; var response = await client.SendAsync(request, cancellation); var after = DateTimeOffset.UtcNow;
            PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-lifecycle");
            Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True); return (response, before, after);
        }
        var secrets = new HashSet<string>(invitations.Select(invitation => invitation.EnrollmentSecret));
        async Task<EnrollmentDto> ReadInvitation(HttpResponseMessage response, Guid id, DateTimeOffset before, DateTimeOffset after)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "homeId", "enrollmentSecret", "expiresAt" }));
            var dto = raw.Deserialize<EnrollmentDto>(WebJson)!; Assert.That(dto.HomeId, Is.EqualTo(id));
            Assert.That(dto.EnrollmentSecret, Does.Match("\\A[A-Za-z0-9_-]{43}\\z")); Assert.That(secrets.Add(dto.EnrollmentSecret), Is.True);
            Assert.That(Base64UrlEncoder.DecodeBytes(dto.EnrollmentSecret).Length, Is.EqualTo(32));
            Assert.That(dto.ExpiresAt, Is.InRange(before.AddMinutes(10), after.AddMinutes(10))); return dto;
        }
        async Task InvalidateExpected(Guid home, DateTimeOffset before, DateTimeOffset after, int generations = 1)
        {
            var expected = expectedHomes[home]; expected.Generation += generations; expected.TokenHash = null; expected.TokenExpiresAt = null; expected.ConnectionId = null;
            var actual = await ReadCommands();
            foreach (var command in expectedCommands.Values.Where(command => command.HomeId == home && command.Status is "queued" or "sent"))
            {
                Assert.That(actual[command.Id].CompletedAt, Is.Not.Null);
                Assert.That(actual[command.Id].CompletedAt!.Value, Is.InRange(before.AddTicks(-9), after));
                command.Status = command.Status == "queued" ? "expired" : "unknown"; command.ErrorCode = "connection_lost";
                command.CompletedAt = actual[command.Id].CompletedAt;
            }
        }
        async Task<EnrollmentDto> Reenroll(Guid home)
        {
            using var request = OwnerRequest(home, "enrollment"); var result = await Call(request); using var response = result.Response;
            var dto = await ReadInvitation(response, home, result.Before, result.After);
            await InvalidateExpected(home, result.Before, result.After);
            var row = (await ReadHomes())[home]; Assert.That((row.EnrollmentExpiresAt!.Value - dto.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
            expectedHomes[home].EnrollmentHash = Hash(dto.EnrollmentSecret); expectedHomes[home].EnrollmentExpiresAt = row.EnrollmentExpiresAt;
            await AssertState(); return dto;
        }
        async Task Revoke(Guid home)
        {
            using var request = OwnerRequest(home, "revoke"); var result = await Call(request); using var response = result.Response;
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            await InvalidateExpected(home, result.Before, result.After);
            expectedHomes[home].EnrollmentHash = null; expectedHomes[home].EnrollmentExpiresAt = null; await AssertState();
        }
        var enrollmentCalls = 0; var tokens = new HashSet<string>();
        async Task Enroll(EnrollmentDto invitation, bool success)
        {
            enrollmentCalls++; Assert.That(enrollmentCalls, Is.LessThanOrEqualTo(6));
            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/agent/homes/" + invitation.HomeId + "/enroll");
            request.Headers.Add("X-Correlation-Id", "smart-home-lifecycle"); request.Content = JsonContent.Create(new { enrollmentSecret = invitation.EnrollmentSecret });
            var result = await Call(request); using var response = result.Response; Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            if (!success) { await Json(response, new { error = "invalid_enrollment" }, HttpStatusCode.Unauthorized); await AssertState(); return; }
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "homeId", "token", "expiresAt" }));
            var token = raw.Deserialize<AgentTokenDto>(WebJson)!; Assert.That(token.HomeId, Is.EqualTo(invitation.HomeId));
            Assert.That(token.Token, Does.Match("\\A[A-Za-z0-9_-]{43}\\z")); Assert.That(tokens.Add(token.Token), Is.True); Assert.That(secrets, Does.Not.Contain(token.Token));
            Assert.That(Base64UrlEncoder.DecodeBytes(token.Token).Length, Is.EqualTo(32));
            Assert.That(token.ExpiresAt, Is.InRange(result.Before.AddDays(90), result.After.AddDays(90)));
            var actual = (await ReadHomes())[token.HomeId]; Assert.That((actual.TokenExpiresAt!.Value - token.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
            var expected = expectedHomes[token.HomeId]; expected.EnrollmentHash = null; expected.EnrollmentExpiresAt = null;
            expected.TokenHash = Hash(token.Token); expected.TokenExpiresAt = actual.TokenExpiresAt; await AssertState();
        }
        foreach (var operation in new[] { "enrollment", "revoke" })
        {
            foreach (var variant in new[] { "missing", "malformed", "other" })
            {
                using var request = OwnerRequest(homeA, operation, variant); var result = await Call(request); using var response = result.Response;
                Assert.That(response.StatusCode, Is.EqualTo(variant == "other" ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized));
                Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
                if (variant == "other") Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
                else { Assert.That(response.Headers.WwwAuthenticate.Single().Scheme, Is.EqualTo("Bearer"));
                    Assert.That(response.Headers.WwwAuthenticate.Single().Parameter, variant == "missing" ? Is.Null : Does.Contain("error=\"invalid_token\"")); }
                await AssertState();
            }
            foreach (var id in new[] { foreign, env.Id("lifecycle-missing") })
            {
                using var request = OwnerRequest(id, operation); var result = await Call(request); using var response = result.Response;
                Assert.That(response.Headers.WwwAuthenticate, Is.Empty); await Json(response, new { error = "home_not_found" }, HttpStatusCode.NotFound); await AssertState();
            }
        }
        await Enroll(invitations[0], true);
        using (var db = env.Db())
        {
            var home = await db.SmartHomes.SingleAsync(home => home.Id == homeA);
            home.ConnectionId = "synthetic-connected"; home.ConnectedAt = stamp; home.LastSeenAt = stamp.AddSeconds(1); home.SnapshotAt = stamp.AddSeconds(2);
            home.AwaitingSnapshot = true;
            home.DevicesJson = JsonSerializer.Serialize(new[] { new DeviceDto { Id = "synthetic-plug", Name = "Preserved fixture device", Model = "synthetic",
                Online = false, Capabilities = new[] { "power.read" }, Power = true, UpdatedAt = stamp } });
            await db.SaveChangesAsync();
        }
        expectedHomes[homeA].ConnectionId = "synthetic-connected"; expectedHomes[homeA].ConnectedAt = stamp;
        expectedHomes[homeA].LastSeenAt = stamp.AddSeconds(1); expectedHomes[homeA].SnapshotAt = stamp.AddSeconds(2); expectedHomes[homeA].AwaitingSnapshot = true;
        expectedHomes[homeA].DevicesJson = (await ReadHomes())[homeA].DevicesJson; await AssertState();
        var first = await Reenroll(homeA); var second = await Reenroll(homeA);
        await Enroll(first, false); await Enroll(second, true);
        var third = await Reenroll(homeA);
        using (var db = env.Db())
        {
            foreach (var status in new[] { "queued", "sent" })
                db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id("lifecycle-revoke-" + status), HomeId = homeA, DeviceId = "synthetic-plug",
                    CreatedAt = stamp, ExpiresAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), Status = status, SentAt = status == "sent" ? stamp : null });
            await db.SaveChangesAsync();
        }
        var seededCommands = await ReadCommands();
        foreach (var status in new[] { "queued", "sent" }) expectedCommands.Add(env.Id("lifecycle-revoke-" + status), seededCommands[env.Id("lifecycle-revoke-" + status)]);
        await AssertState(); await Revoke(homeA); await Enroll(third, false); await Revoke(homeA);
        using var requestA = OwnerRequest(homeB, "enrollment"); using var requestB = OwnerRequest(homeB, "enrollment");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var locker = new NpgsqlConnection(env.Connection); await locker.OpenAsync(deadline.Token);
        await using var observer = new NpgsqlConnection(env.Connection); await observer.OpenAsync(deadline.Token);
        await using var transaction = await locker.BeginTransactionAsync(deadline.Token);
        Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)>[] pending;
        try
        {
            await using (var command = locker.CreateCommand())
            { command.Transaction = transaction; command.CommandText = "SELECT pg_advisory_xact_lock(72417022153401)"; await command.ExecuteNonQueryAsync(deadline.Token); }
            pending = new[] { Call(requestA, deadline.Token), Call(requestB, deadline.Token) }; var observedWait = false;
            for (var attempt = 0; attempt < 160; attempt++)
            {
                await using var command = observer.CreateCommand();
                command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND wait_event='advisory' AND query LIKE '%72417022153401%')";
                observedWait = (bool)(await command.ExecuteScalarAsync(deadline.Token))!; if (observedWait) break; await Task.Delay(50, deadline.Token);
            }
            Assert.That(observedWait, Is.True); Assert.That(pending.All(task => !task.IsCompleted), Is.True);
        }
        finally { await transaction.RollbackAsync(CancellationToken.None); }
        var race = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)); var issued = new List<EnrollmentDto>();
        try { foreach (var result in race) issued.Add(await ReadInvitation(result.Response, homeB, result.Before, result.After)); }
        finally { foreach (var result in race) result.Response.Dispose(); }
        await InvalidateExpected(homeB, race.Min(result => result.Before), race.Max(result => result.After), generations: 2);
        var persistedB = (await ReadHomes())[homeB]; var winner = issued.Single(dto => Hash(dto.EnrollmentSecret) == persistedB.EnrollmentHash);
        var loser = issued.Single(dto => dto != winner);
        Assert.That((persistedB.EnrollmentExpiresAt!.Value - winner.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
        expectedHomes[homeB].EnrollmentHash = Hash(winner.EnrollmentSecret); expectedHomes[homeB].EnrollmentExpiresAt = persistedB.EnrollmentExpiresAt;
        await AssertState(); await Enroll(loser, false); await Enroll(winner, true);
        // Revoke an actually issued token and active synthetic connection as well as an invitation.
        Assert.That(expectedHomes[homeB].TokenHash, Is.Not.Null);
        Assert.That(expectedHomes[homeB].TokenExpiresAt, Is.Not.Null);
        using (var db = env.Db())
        {
            var home = await db.SmartHomes.SingleAsync(home => home.Id == homeB);
            home.ConnectionId = "synthetic-revoke-connected";
            await db.SaveChangesAsync();
        }
        expectedHomes[homeB].ConnectionId = "synthetic-revoke-connected";
        await AssertState(); await Revoke(homeB);
        using (var db = env.Db())
        {
            var home = await db.SmartHomes.SingleAsync(home => home.Id == homeB);
            home.Generation = long.MaxValue;
            await db.SaveChangesAsync();
        }
        expectedHomes[homeB].Generation = long.MaxValue;
        await AssertState(); await Revoke(homeB);
        Assert.That(expectedHomes[homeB].Generation, Is.EqualTo(long.MinValue));
        Assert.That(enrollmentCalls, Is.EqualTo(6)); await AssertState();
    }
    [Test, Category("SmartHomePowerHttp")]
    public async Task SyntheticPowerQueueValidatesRollsBackAndSerializesIdempotentCommands()
    {
        const string deviceId = "Plug.Main:01";
        var old = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Power category requires its own untouched baseline.");
        async Task<Dictionary<Guid, SmartHomeCommandDb>> Commands()
        { using var db = env.Db(); return await db.SmartHomeCommands.AsNoTracking().ToDictionaryAsync(command => command.Id); }
        async Task<(SmartHomeDb Home, DateTimeOffset Time, Guid[] Expired)> Seed(string label, string variant = "fresh")
        {
            var clock = DateTimeOffset.UtcNow; var time = new DateTimeOffset(clock.Ticks - clock.Ticks % 10, TimeSpan.Zero);
            var device = new DeviceDto { Id = deviceId, Name = "Synthetic queue target", Model = "synthetic", Online = true,
                Capabilities = new[] { "power.read", "power.set" }, Power = false, UpdatedAt = time };
            var home = new SmartHomeDb { Id = env.Id("power-" + label), OwnerId = variant == "foreign" ? env.Id("other") : env.Id("owner"), Name = label,
                Generation = 23, TokenHash = "synthetic-token-hash-" + label, TokenExpiresAt = time.AddHours(1), ConnectionId = "synthetic-" + label,
                ConnectedAt = time.AddMinutes(-1), LastSeenAt = time, SnapshotAt = time };
            switch (variant)
            {
                case "missing-connection": home.ConnectionId = null; break;
                case "missing-token": home.TokenHash = null; break;
                case "expired-token": home.TokenExpiresAt = time.AddMinutes(-2); break;
                case "missing-token-expiry": home.TokenExpiresAt = null; break;
                case "old-heartbeat": home.LastSeenAt = time.AddMinutes(-2); break;
                case "missing-heartbeat": home.LastSeenAt = null; break;
                case "awaiting": home.AwaitingSnapshot = true; break;
                case "old-snapshot": home.SnapshotAt = time.AddMinutes(-2); home.ConnectedAt = time.AddMinutes(-3); break;
                case "before-connection": home.SnapshotAt = time.AddSeconds(-5); home.ConnectedAt = time; break;
                case "missing-snapshot": home.SnapshotAt = null; break;
                case "missing-connected": home.ConnectedAt = null; break;
                case "missing-read": device.Capabilities = new[] { "power.set" }; break;
                case "missing-set": device.Capabilities = new[] { "power.read" }; break;
                case "device-offline": device.Online = false; break;
                case "device-null-power": device.Power = null; break;
                case "device-old": device.UpdatedAt = time.AddMinutes(-2); break;
            }
            home.DevicesJson = JsonSerializer.Serialize(variant == "missing-device" ? Array.Empty<DeviceDto>() : new[] { device });
            if (variant == "omitted-capabilities")
            {
                var devices = JsonNode.Parse(home.DevicesJson)!.AsArray(); devices[0]!.AsObject().Remove("Capabilities"); home.DevicesJson = devices.ToJsonString();
            }
            var expired = new[] { env.Id(label + "-expired-queued"), env.Id(label + "-expired-sent") };
            using (var db = env.Db())
            {
                db.SmartHomes.Add(home);
                for (var index = 0; index < 2; index++) db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = expired[index], HomeId = home.Id,
                    DeviceId = deviceId, On = false, CreatedAt = old, ExpiresAt = old.AddMinutes(1), Status = index == 0 ? "queued" : "sent",
                    SentAt = index == 0 ? null : old.AddSeconds(1), ConnectionId = "old-synthetic" });
                db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id(label + "-terminal"), HomeId = home.Id, DeviceId = deviceId,
                    CreatedAt = old, ExpiresAt = time.AddHours(1), Status = "confirmed", CompletedAt = old.AddMinutes(1) });
                if (variant is "active-queued" or "active-sent") db.SmartHomeCommands.Add(new SmartHomeCommandDb {
                    Id = env.Id(label + "-active"), HomeId = home.Id, DeviceId = deviceId, CreatedAt = time.AddMinutes(-1), ExpiresAt = time.AddHours(1),
                    Status = variant == "active-queued" ? "queued" : "sent", SentAt = variant == "active-sent" ? time : null });
                await db.SaveChangesAsync();
            }
            snapshot = await env.Snapshot(); return (home, time, expired);
        }
        HttpRequestMessage Request(Guid home, string device, object body, string variant = "owner")
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Api + "/homes/" + home + "/devices/" + Uri.EscapeDataString(device) + "/power");
            if (variant != "missing") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", variant == "malformed" ? "invalid" : Jwt(variant));
            request.Headers.Add("X-Correlation-Id", "smart-home-power"); request.Content = JsonContent.Create(body); return request;
        }
        async Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)> Call(HttpRequestMessage request, CancellationToken cancellation = default)
        {
            var before = DateTimeOffset.UtcNow; var response = await client.SendAsync(request, cancellation); var after = DateTimeOffset.UtcNow;
            PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-power"); Assert.That(response.Headers.Location, Is.Null);
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            return (response, before, after);
        }
        async Task Reject(Guid home, string device, Guid command, string code, HttpStatusCode status)
        {
            var before = await env.Snapshot(); using var request = Request(home, device, new { commandId = command, on = true });
            var result = await Call(request); using var response = result.Response; Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            await Json(response, new { error = code }, status); Assert.That(await env.Snapshot(), Is.EqualTo(before));
        }
        CommandDto Project(SmartHomeCommandDb row) => new() { Id = row.Id, HomeId = row.HomeId, DeviceId = row.DeviceId, On = row.On,
            CreatedAt = row.CreatedAt, ExpiresAt = row.ExpiresAt, SentAt = row.SentAt, Status = row.Status, CompletedAt = row.CompletedAt, ErrorCode = row.ErrorCode };
        async Task<CommandDto> ReadCommand(HttpResponseMessage response)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "id", "homeId", "deviceId", "operation", "on", "createdAt", "expiresAt", "sentAt", "status", "completedAt", "errorCode" }));
            return raw.Deserialize<CommandDto>(WebJson)!;
        }
        async Task VerifyMutation(Dictionary<Guid, SmartHomeCommandDb> before, string nonCommands, Guid[] expired, string reason,
            DateTimeOffset first, DateTimeOffset last, SmartHomeDb home, CommandDto? created = null, bool on = true)
        {
            var actual = await Commands(); Assert.That(await env.Snapshot(false), Is.EqualTo(nonCommands));
            if (created != null)
            {
                Assert.That(created.CreatedAt, Is.InRange(first, last)); Assert.That(created.ExpiresAt, Is.EqualTo(created.CreatedAt.AddSeconds(30)));
                var expectedDto = new CommandDto { Id = created.Id, HomeId = home.Id, DeviceId = deviceId, On = on,
                    CreatedAt = created.CreatedAt, ExpiresAt = created.ExpiresAt, Status = "queued" };
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(created, WebJson), JsonSerializer.SerializeToNode(expectedDto, WebJson)), Is.True);
                var row = actual[created.Id]; Assert.That((row.CreatedAt - created.CreatedAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
                Assert.That((row.ExpiresAt - created.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
                before.Add(created.Id, new SmartHomeCommandDb { Id = created.Id, HomeId = home.Id, DeviceId = deviceId, On = on,
                    CreatedAt = row.CreatedAt, ExpiresAt = row.ExpiresAt, Status = "queued", ConnectionId = home.ConnectionId });
            }
            foreach (var id in expired)
            {
                var expected = before[id]; Assert.That(actual[id].CompletedAt, Is.Not.Null);
                Assert.That(actual[id].CompletedAt!.Value, Is.InRange(first.AddTicks(-9), last));
                expected.Status = expected.Status == "queued" ? "expired" : "unknown"; expected.CompletedAt = actual[id].CompletedAt; expected.ErrorCode = reason;
            }
            Assert.That(actual.Keys, Is.EquivalentTo(before.Keys));
            foreach (var (id, expected) in before)
                Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(actual[id]), JsonSerializer.SerializeToNode(expected)), Is.True, "Only characterized queue/expiry fields may change: " + id);
            snapshot = await env.Snapshot();
        }
        var auth = await Seed("auth");
        foreach (var variant in new[] { "missing", "malformed", "other" })
        {
            using var request = Request(auth.Home.Id, deviceId, new { commandId = env.Id("auth-command"), on = true }, variant);
            var result = await Call(request); using var response = result.Response;
            Assert.That(response.StatusCode, Is.EqualTo(variant == "other" ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized));
            Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            if (variant == "other") Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            else { Assert.That(response.Headers.WwwAuthenticate.Single().Scheme, Is.EqualTo("Bearer"));
                Assert.That(response.Headers.WwwAuthenticate.Single().Parameter, variant == "missing" ? Is.Null : Does.Contain("error=\"invalid_token\"")); }
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        var foreign = await Seed("foreign", "foreign");
        await Reject(foreign.Home.Id, deviceId, env.Id("foreign-new"), "home_not_found", HttpStatusCode.NotFound);
        await Reject(env.Id("unknown-power-home"), deviceId, env.Id("unknown-new"), "home_not_found", HttpStatusCode.NotFound);
        await Reject(auth.Home.Id, deviceId, Guid.Empty, "invalid_command", HttpStatusCode.BadRequest);
        foreach (var device in new[] { "-bad", "bad!", new string('a', 81) })
            await Reject(auth.Home.Id, device, env.Id("invalid-" + device), "invalid_command", HttpStatusCode.BadRequest);
        var newline = await Seed("newline-identifier");
        await Reject(newline.Home.Id, deviceId + "\n", env.Id("single-newline-command"), "unsupported_device_operation", HttpStatusCode.BadRequest);
        await Reject(newline.Home.Id, deviceId + "\n\n", env.Id("double-newline-command"), "invalid_command", HttpStatusCode.BadRequest);
        Assert.That(DateTimeOffset.UtcNow, Is.LessThan(newline.Time.AddSeconds(10)));
        using (var request = Request(auth.Home.Id, deviceId, new { commandId = env.Id("missing-on") }))
        {
            var result = await Call(request); using var response = result.Response;
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject(); Assert.That(raw["traceId"]!.GetValue<string>(), Is.Not.Empty); raw.Remove("traceId");
            var message = "JSON deserialization for type 'WebApiDto.SmartHome.PowerCommandRequest' was missing required properties including: 'on'.";
            Assert.That(JsonNode.DeepEquals(raw, JsonSerializer.SerializeToNode(new { type = "https://tools.ietf.org/html/rfc9110#section-15.5.1", title = "One or more validation errors occurred.", status = 400,
                errors = new Dictionary<string, string[]> { ["$"] = new[] { message } } })), Is.True, raw.ToJsonString());
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        foreach (var variant in new[] { "missing-connection", "missing-token", "expired-token", "missing-token-expiry", "old-heartbeat", "missing-heartbeat",
            "awaiting", "old-snapshot", "before-connection", "missing-snapshot", "missing-connected", "missing-device", "missing-read", "missing-set", "omitted-capabilities",
            "device-offline", "device-null-power", "device-old", "active-queued", "active-sent" })
        {
            var seeded = await Seed(variant, variant);
            var unsupported = variant is "missing-device" or "missing-read" or "missing-set" or "omitted-capabilities";
            var code = unsupported ? "unsupported_device_operation" : variant.StartsWith("device-") ? "device_offline_or_stale" : variant.StartsWith("active-") ? "command_in_progress" : "home_offline_or_stale";
            await Reject(seeded.Home.Id, deviceId, env.Id(variant + "-new"), code, unsupported ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict);
            Assert.That(DateTimeOffset.UtcNow, Is.LessThan(seeded.Time.AddSeconds(10)), "Keep freshness controls away from clock boundaries.");
        }
        var off = await Seed("off"); var offId = env.Id("off-command");
        var offBefore = await Commands(); var offNonCommands = await env.Snapshot(false);
        using (var request = Request(off.Home.Id, deviceId, new { commandId = offId, on = false }))
        {
            var result = await Call(request); using var response = result.Response;
            var dto = await ReadCommand(response); Assert.That(dto.Id, Is.EqualTo(offId));
            await VerifyMutation(offBefore, offNonCommands, off.Expired, "command_timeout", result.Before, result.After, off.Home, dto, on: false);
            Assert.That(DateTimeOffset.UtcNow, Is.LessThan(off.Time.AddSeconds(10)));
        }
        var success = await Seed("success"); var commandId = env.Id("success-command"); var beforeCommands = await Commands(); var nonCommands = await env.Snapshot(false);
        using (var request = Request(success.Home.Id, deviceId, new { commandId, on = true }))
        {
            var result = await Call(request); using var response = result.Response; var dto = await ReadCommand(response); Assert.That(dto.Id, Is.EqualTo(commandId));
            await VerifyMutation(beforeCommands, nonCommands, success.Expired, "command_timeout", result.Before, result.After, success.Home, dto);
        }
        using (var request = Request(success.Home.Id, deviceId, new { commandId, on = true }))
        {
            var result = await Call(request); using var response = result.Response; var dto = await ReadCommand(response);
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(dto, WebJson), JsonSerializer.SerializeToNode(Project((await Commands())[commandId]), WebJson)), Is.True);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        using (var request = Request(success.Home.Id, deviceId, new { commandId, on = false }))
        { var result = await Call(request); using var response = result.Response; await Json(response, new { error = "command_id_conflict" }, HttpStatusCode.Conflict); Assert.That(await env.Snapshot(), Is.EqualTo(snapshot)); }
        await Reject(success.Home.Id, deviceId.ToLowerInvariant(), commandId, "command_id_conflict", HttpStatusCode.Conflict);
        await Reject(success.Home.Id, deviceId.ToLowerInvariant(), env.Id("case-new"), "unsupported_device_operation", HttpStatusCode.BadRequest);
        await Reject(success.Home.Id, deviceId, foreign.Expired[0], "command_id_conflict", HttpStatusCode.Conflict);
        Assert.That(DateTimeOffset.UtcNow, Is.LessThan(success.Time.AddSeconds(10)), "Fresh success and replay phase must stay within the safety margin.");
        var otherOwned = await Seed("other-owned");
        await Reject(otherOwned.Home.Id, deviceId, commandId, "command_id_conflict", HttpStatusCode.Conflict);
        // Existing-command replay runs Expire before returning, even when the home is offline.
        using (var db = env.Db()) { var home = await db.SmartHomes.SingleAsync(home => home.Id == success.Home.Id); home.ConnectionId = null; await db.SaveChangesAsync(); }
        snapshot = await env.Snapshot(); beforeCommands = await Commands(); nonCommands = await env.Snapshot(false);
        using (var request = Request(success.Home.Id, deviceId, new { commandId, on = true }))
        {
            var result = await Call(request); using var response = result.Response; var dto = await ReadCommand(response);
            await VerifyMutation(beforeCommands, nonCommands, new[] { commandId }, "connection_lost", result.Before, result.After, success.Home);
            var expected = Project((await Commands())[commandId]); expected.CompletedAt = dto.CompletedAt;
            Assert.That(dto.CompletedAt, Is.Not.Null); Assert.That(dto.CompletedAt!.Value, Is.InRange(result.Before, result.After));
            Assert.That(((await Commands())[commandId].CompletedAt!.Value - dto.CompletedAt.Value).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(dto, WebJson), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
        }
        var overdueReplay = await Seed("overdue-replay"); beforeCommands = await Commands(); nonCommands = await env.Snapshot(false);
        using (var request = Request(overdueReplay.Home.Id, deviceId, new { commandId = overdueReplay.Expired[1], on = false }))
        {
            var result = await Call(request); using var response = result.Response; var dto = await ReadCommand(response);
            await VerifyMutation(beforeCommands, nonCommands, overdueReplay.Expired, "command_timeout", result.Before, result.After, overdueReplay.Home);
            var expected = Project((await Commands())[dto.Id]); Assert.That(dto.Id, Is.EqualTo(overdueReplay.Expired[1]));
            Assert.That(dto.CompletedAt, Is.Not.Null); Assert.That(dto.CompletedAt!.Value, Is.InRange(result.Before, result.After));
            Assert.That((expected.CompletedAt!.Value - dto.CompletedAt.Value).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
            expected.CompletedAt = dto.CompletedAt;
            Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(dto, WebJson), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
            Assert.That(DateTimeOffset.UtcNow, Is.LessThan(overdueReplay.Time.AddSeconds(10)));
        }
        foreach (var sameId in new[] { true, false })
        {
            var label = sameId ? "race-same" : "race-different"; var seeded = await Seed(label);
            var ids = new[] { env.Id(label + "-a"), env.Id(label + (sameId ? "-a" : "-b")) };
            using var requestA = Request(seeded.Home.Id, deviceId, new { commandId = ids[0], on = true });
            using var requestB = Request(seeded.Home.Id, deviceId, new { commandId = ids[1], on = true });
            beforeCommands = await Commands(); nonCommands = await env.Snapshot(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var locker = new NpgsqlConnection(env.Connection); await locker.OpenAsync(deadline.Token);
            await using var observer = new NpgsqlConnection(env.Connection); await observer.OpenAsync(deadline.Token);
            await using var transaction = await locker.BeginTransactionAsync(deadline.Token);
            Task<(HttpResponseMessage Response, DateTimeOffset Before, DateTimeOffset After)>[] pending;
            try
            {
                await using (var command = locker.CreateCommand()) { command.Transaction = transaction; command.CommandText = "SELECT pg_advisory_xact_lock(72417022153401)"; await command.ExecuteNonQueryAsync(deadline.Token); }
                pending = new[] { Call(requestA, deadline.Token), Call(requestB, deadline.Token) }; var observed = false;
                for (var attempt = 0; attempt < 160; attempt++)
                {
                    await using var command = observer.CreateCommand(); command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND wait_event='advisory' AND query LIKE '%72417022153401%')";
                    observed = (bool)(await command.ExecuteScalarAsync(deadline.Token))!; if (observed) break; await Task.Delay(50, deadline.Token);
                }
                Assert.That(observed, Is.True); Assert.That(pending.All(task => !task.IsCompleted), Is.True);
            }
            finally { await transaction.RollbackAsync(CancellationToken.None); }
            var results = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                Assert.That(results.Count(result => result.Response.StatusCode == HttpStatusCode.OK), Is.EqualTo(sameId ? 2 : 1));
                Assert.That(results.Count(result => result.Response.StatusCode == HttpStatusCode.Conflict), Is.EqualTo(sameId ? 0 : 1));
                var dtos = new List<CommandDto>();
                foreach (var result in results)
                    if (result.Response.StatusCode == HttpStatusCode.OK) dtos.Add(await ReadCommand(result.Response));
                    else await Json(result.Response, new { error = "command_in_progress" }, HttpStatusCode.Conflict);
                var first = dtos[0];
                Assert.That(ids, Does.Contain(first.Id));
                await VerifyMutation(beforeCommands, nonCommands, seeded.Expired, "command_timeout", results.Min(result => result.Before), results.Max(result => result.After), seeded.Home, first);
                foreach (var dto in dtos)
                {
                    var stored = Project((await Commands())[dto.Id]);
                    Assert.That((stored.CreatedAt - dto.CreatedAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
                    Assert.That((stored.ExpiresAt - dto.ExpiresAt).Duration(), Is.LessThan(TimeSpan.FromMicroseconds(1)));
                    stored.CreatedAt = dto.CreatedAt; stored.ExpiresAt = dto.ExpiresAt;
                    Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(dto, WebJson), JsonSerializer.SerializeToNode(stored, WebJson)), Is.True);
                }
                Assert.That(DateTimeOffset.UtcNow, Is.LessThan(seeded.Time.AddSeconds(10)), "Race must remain inside freshness safety margin.");
            }
            finally { foreach (var result in results) result.Response.Dispose(); }
        }
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }
    [Test, Category("SmartHomeAgentHttp")]
    public async Task AgentHeaderAuthenticationAndNegotiationPreservePersistentState()
    {
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Agent category requires a fresh baseline.");
        var tokens = new Dictionary<string, string>();
        var time = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var db = env.Db())
        {
            foreach (var label in new[] { "valid", "expired", "null-expiry", "foreign" })
            {
                var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
                for (var attempt = 0; label == "valid" && (!token.Contains('-') || !token.Contains('_')) && attempt < 256; attempt++)
                    token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
                if (label == "valid") { Assert.That(token, Does.Contain("-")); Assert.That(token, Does.Contain("_")); }
                tokens.Add(label, token);
                var id = env.Id("agent-" + label);
                db.SmartHomes.Add(new SmartHomeDb { Id = id, OwnerId = env.Id(label == "foreign" ? "other" : "owner"), Name = "Agent " + label, Generation = 13,
                    TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                    TokenExpiresAt = label == "expired" ? DateTimeOffset.UtcNow.AddMinutes(-5) : label == "null-expiry" ? null : DateTimeOffset.UtcNow.AddHours(1),
                    ConnectionId = "existing-synthetic-" + label, ConnectedAt = time, LastSeenAt = time, SnapshotAt = time, AwaitingSnapshot = false });
                foreach (var status in new[] { "queued", "sent", "confirmed" })
                    db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id("agent-" + label + status), HomeId = id, DeviceId = "synthetic-plug",
                        CreatedAt = time, ExpiresAt = time.AddSeconds(30), Status = status, SentAt = status == "sent" ? time : null,
                        CompletedAt = status == "confirmed" ? time.AddSeconds(1) : null, ConnectionId = "existing-synthetic-" + label });
            }
            await db.SaveChangesAsync();
        }
        snapshot = await env.Snapshot();
        async Task<HttpResponseMessage> Hub(string method, string suffix, string? authorization, bool duplicate = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), Api + "/agent/hub" + suffix);
            if (authorization != null) request.Headers.TryAddWithoutValidation("Authorization", duplicate ? new[] { authorization, authorization } : new[] { authorization });
            request.Headers.Add("X-Correlation-Id", "smart-home-agent-http");
            var response = await client.SendAsync(request);
            PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-agent-http");
            Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            var body = await response.Content.ReadAsStringAsync();
            foreach (var credential in tokens.Values) Assert.That(body, Does.Not.Contain(credential));
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot), "Negotiation and rejected transport requests must not connect or expire commands.");
            return response;
        }
        var valid = "Bearer " + tokens["valid"];
        var badHeaders = new string?[] { null, "bearer " + tokens["valid"], "Bearer " + new string('!', 43), "Bearer " + new string('a', 42),
            "Bearer " + new string('a', 44), "Bearer " + new string('a', 506), "Bearer " + Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)),
            "Bearer " + tokens["expired"], "Bearer " + tokens["null-expiry"], "Bearer " + tokens["foreign"], "Bearer " + Jwt() };
        foreach (var authorization in badHeaders)
            foreach (var method in new[] { "POST", "GET" })
            {
                using var response = await Hub(method, method == "POST" ? "/negotiate?negotiateVersion=1" : "", authorization);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized)); Assert.That(response.Content.Headers.ContentType, Is.Null);
                Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store"));
            }
        using (var response = await Hub("POST", "/negotiate?negotiateVersion=1", valid, duplicate: true))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized)); Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        }
        foreach (var suffix in new[] { "/negotiate?negotiateVersion=1&access_token=ignored", "?ACCESS_TOKEN=ignored" })
        {
            using var response = await Hub(suffix.StartsWith("/negotiate") ? "POST" : "GET", suffix, valid);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest)); Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store"));
        }
        var generated = new HashSet<string>();
        void RandomIdentifier(string value)
        {
            Assert.That(value, Does.Match("\\A[A-Za-z0-9_-]{22}\\z")); Assert.That(Base64UrlEncoder.DecodeBytes(value).Length, Is.EqualTo(16));
            Assert.That(generated.Add(value), Is.True); Assert.That(tokens.Values, Does.Not.Contain(value));
        }
        async Task TextResponse(string suffix, HttpStatusCode status, string body)
        {
            using var response = await Hub("GET", suffix, valid);
            Assert.That(response.StatusCode, Is.EqualTo(status)); Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain"));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(body));
            Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store, no-cache"));
            Assert.That(response.Headers.Pragma.Select(value => value.ToString()), Is.EqualTo(new[] { "no-cache" }));
            Assert.That(response.Content.Headers.Expires, Is.EqualTo(DateTimeOffset.UnixEpoch));
        }
        foreach (var (query, version) in new[] { ("?negotiateVersion=1", 1), ("?negotiateVersion=1", 1), ("", 0), ("?negotiateVersion=0", 0), ("?NEGOTIATEVERSION=2", 1) })
        {
            using var response = await Hub("POST", "/negotiate" + query, valid);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
            Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store"));
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(version == 1 ? new[] { "negotiateVersion", "connectionId", "connectionToken", "availableTransports" } : new[] { "negotiateVersion", "connectionId", "availableTransports" }));
            var id = raw["connectionId"]!.GetValue<string>(); RandomIdentifier(id);
            var token = version == 1 ? raw["connectionToken"]!.GetValue<string>() : id;
            if (version == 1) { RandomIdentifier(token); Assert.That(token, Is.Not.EqualTo(id)); }
            Assert.That(raw["negotiateVersion"]!.GetValue<int>(), Is.EqualTo(version));
            Assert.That(JsonNode.DeepEquals(raw["availableTransports"], JsonSerializer.SerializeToNode(new[] { new { transport = "WebSockets", transferFormats = new[] { "Text", "Binary" } } })), Is.True);
            await TextResponse("?id=" + Uri.EscapeDataString(token), HttpStatusCode.NotFound, "LongPolling transport not supported by this end point type");
            if (version == 1) await TextResponse("?id=" + Uri.EscapeDataString(id), HttpStatusCode.NotFound, "No Connection with that ID");
        }
        foreach (var (query, error) in new[] { ("?negotiateVersion=not-a-number", "The client requested a non-integer protocol version."),
            ("?negotiateVersion=-1", "The client requested version '-1', but the server does not support this version.") })
        {
            using var response = await Hub("POST", "/negotiate" + query, valid);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), JsonSerializer.SerializeToNode(new { error })), Is.True);
        }
        await TextResponse("", HttpStatusCode.BadRequest, "Connection ID required");
        await TextResponse("?id=unknown-synthetic-id", HttpStatusCode.NotFound, "No Connection with that ID");
        Assert.That(metadataReads, Is.Zero); Assert.That(jwksReads, Is.Zero);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    }
    [Test, Category("SmartHomeAgentWebSocket")]
    public async Task RealAgentWebSocketsHandshakeReplaceAndDisconnectWithoutOtherMutations()
    {
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "WebSocket category requires a fresh baseline.");
        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)); var homeId = env.Id("websocket-home"); var foreignId = env.Id("websocket-foreign");
        var old = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var db = env.Db())
        {
            db.SmartHomes.AddRange(new SmartHomeDb { Id = homeId, OwnerId = env.Id("owner"), Name = "Synthetic WebSocket", Generation = 17,
                TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                ConnectedAt = old, LastSeenAt = old, SnapshotAt = old, AwaitingSnapshot = false,
                DevicesJson = JsonSerializer.Serialize(new[] { new DeviceDto { Id = "synthetic-plug", Name = "Preserved snapshot", Model = "synthetic", Online = false, UpdatedAt = old } }) },
                new SmartHomeDb { Id = foreignId, OwnerId = env.Id("other"), Name = "Foreign socket sentinel", Generation = 29 });
            foreach (var id in new[] { homeId, foreignId })
                foreach (var status in new[] { "queued", "sent", "confirmed" })
                    db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id(id + status), HomeId = id, DeviceId = "synthetic-plug", On = true,
                        CreatedAt = old, ExpiresAt = status == "queued" ? old.AddMinutes(1) : new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
                        Status = status, SentAt = status == "sent" ? old : null, CompletedAt = status == "confirmed" ? old.AddMinutes(1) : null, ConnectionId = "synthetic-old" });
            await db.SaveChangesAsync();
        }
        async Task<Dictionary<Guid, SmartHomeDb>> Homes()
        { using var db = env.Db(); return await db.SmartHomes.AsNoTracking().ToDictionaryAsync(home => home.Id); }
        async Task<Dictionary<Guid, SmartHomeCommandDb>> Commands()
        { using var db = env.Db(); return await db.SmartHomeCommands.AsNoTracking().ToDictionaryAsync(command => command.Id); }
        var expectedHomes = await Homes(); var expectedCommands = await Commands();
        var unrelated = await env.Snapshot(includeCommands: false, includeHomes: false); snapshot = await env.Snapshot();
        async Task AssertState()
        {
            var homes = await Homes(); var commands = await Commands();
            Assert.That(homes.Keys, Is.EquivalentTo(expectedHomes.Keys)); Assert.That(commands.Keys, Is.EquivalentTo(expectedCommands.Keys));
            foreach (var (id, expected) in expectedHomes) Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(homes[id]), JsonSerializer.SerializeToNode(expected)), Is.True, "Unexpected socket home mutation: " + id);
            foreach (var (id, expected) in expectedCommands) Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(commands[id]), JsonSerializer.SerializeToNode(expected)), Is.True, "Unexpected socket command mutation: " + id);
            Assert.That(await env.Snapshot(includeCommands: false, includeHomes: false), Is.EqualTo(unrelated)); snapshot = await env.Snapshot();
        }
        async Task<SmartHomeDb> PollHome(Func<SmartHomeDb, bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true) { timeout.Token.ThrowIfCancellationRequested(); var home = (await Homes())[homeId]; if (condition(home)) return home; await Task.Delay(25, timeout.Token); }
        }
        async Task SettleExpected(DateTimeOffset before, DateTimeOffset after)
        {
            var commands = await Commands();
            foreach (var command in expectedCommands.Values.Where(command => command.HomeId == homeId && command.Status is "queued" or "sent"))
            {
                var completion = commands[command.Id].CompletedAt; Assert.That(completion, Is.Not.Null);
                Assert.That(completion!.Value, Is.InRange(before.AddTicks(-9), after));
                command.Status = command.Status == "queued" ? "expired" : "unknown"; command.CompletedAt = completion; command.ErrorCode = "connection_lost";
            }
        }
        async Task SeedPending(string label)
        {
            using (var db = env.Db())
            {
                foreach (var status in new[] { "queued", "sent" }) db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id(label + status), HomeId = homeId,
                    DeviceId = "synthetic-plug", CreatedAt = old, ExpiresAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), Status = status,
                    SentAt = status == "sent" ? old : null, ConnectionId = "synthetic-" + label });
                await db.SaveChangesAsync();
            }
            var commands = await Commands(); foreach (var status in new[] { "queued", "sent" }) expectedCommands.Add(env.Id(label + status), commands[env.Id(label + status)]);
            await AssertState();
        }
        var identifiers = new HashSet<string>();
        async Task<(string Id, string Token)> Negotiate()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/agent/hub/negotiate?negotiateVersion=1");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); request.Headers.Add("X-Correlation-Id", "smart-home-ws");
            using var response = await client.SendAsync(request); PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-ws");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            var raw = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.That(raw.Select(pair => pair.Key), Is.EquivalentTo(new[] { "negotiateVersion", "connectionId", "connectionToken", "availableTransports" }));
            Assert.That(raw["negotiateVersion"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(JsonNode.DeepEquals(raw["availableTransports"], JsonSerializer.SerializeToNode(new[] { new { transport = "WebSockets", transferFormats = new[] { "Text", "Binary" } } })), Is.True);
            var id = raw["connectionId"]!.GetValue<string>(); var connectionToken = raw["connectionToken"]!.GetValue<string>();
            foreach (var value in new[] { id, connectionToken }) { Assert.That(value, Does.Match("\\A[A-Za-z0-9_-]{22}\\z")); Assert.That(identifiers.Add(value), Is.True); }
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot)); return (id, connectionToken);
        }
        var sockets = new List<ClientWebSocket>();
        ClientWebSocket Socket()
        {
            var socket = new ClientWebSocket(); sockets.Add(socket); socket.Options.Proxy = null;
            socket.Options.HttpVersion = HttpVersion.Version11; socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            socket.Options.CollectHttpResponseDetails = true; socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            socket.Options.SetRequestHeader("X-Correlation-Id", "smart-home-ws");
            socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is X509Certificate2 leaf &&
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                leaf.GetCertHashString(HashAlgorithmName.SHA256) == env.Config["tlsSha256"]!.GetValue<string>() &&
                DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime();
            return socket;
        }
        Uri SocketUri(string connectionToken)
        {
            var https = new Uri(client.BaseAddress!, Api + "/agent/hub?id=" + Uri.EscapeDataString(connectionToken));
            Assert.That(https.Host, Is.EqualTo("127.0.0.1")); return new UriBuilder(https) { Scheme = "wss" }.Uri;
        }
        async Task Upgrade(ClientWebSocket socket, string connectionToken)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await socket.ConnectAsync(SocketUri(connectionToken), timeout.Token);
            Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols)); Assert.That(socket.State, Is.EqualTo(WebSocketState.Open));
            Assert.That(socket.HttpResponseHeaders!["X-Correlation-Id"], Is.EqualTo(new[] { "smart-home-ws" }));
            Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False);
        }
        async Task<string> Handshake(ClientWebSocket socket, string protocol)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { protocol, version = 1 }) + "\u001e");
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token);
            var received = new List<byte>(); var buffer = new byte[4096]; WebSocketReceiveResult result;
            do { result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token); Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
                received.AddRange(buffer.Take(result.Count)); Assert.That(received.Count, Is.LessThanOrEqualTo(4096)); } while (!result.EndOfMessage);
            var text = Encoding.UTF8.GetString(received.ToArray()); Assert.That(text.EndsWith('\u001e'), Is.True); Assert.That(text.Count(c => c == '\u001e'), Is.EqualTo(1));
            Assert.That(text, Does.Not.Contain(token)); return text[..^1];
        }
        async Task Close(ClientWebSocket socket)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (socket.State == WebSocketState.Open) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
            else if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
            if (socket.CloseStatus.HasValue) { Assert.That(socket.CloseStatus, Is.EqualTo(WebSocketCloseStatus.NormalClosure)); Assert.That(socket.CloseStatusDescription, Is.Empty); }
        }
        async Task RejectUpgrade(string connectionToken, HttpStatusCode status)
        {
            var socket = Socket(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var failure = await Assert.ThrowsAsync<WebSocketException>(async () => await socket.ConnectAsync(SocketUri(connectionToken), timeout.Token));
            if (socket.HttpStatusCode != status) throw new InvalidOperationException("WebSocket upgrade did not return expected status", failure); Assert.That(socket.HttpStatusCode, Is.EqualTo(status)); Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
        try
        {
            await RejectUpgrade("unknown-synthetic-connection", HttpStatusCode.NotFound);
            var invalid = await Negotiate(); var bad = Socket(); await Upgrade(bad, invalid.Token);
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await Handshake(bad, "unsupported")), JsonNode.Parse("{\"error\":\"The protocol 'unsupported' is not supported.\"}")), Is.True);
            await Close(bad); await AssertState();
            var first = await Negotiate(); var firstSocket = Socket(); var firstBefore = DateTimeOffset.UtcNow;
            await Upgrade(firstSocket, first.Token); Assert.That(await Handshake(firstSocket, "json"), Is.EqualTo("{}"));
            var connected = await PollHome(home => home.ConnectionId == first.Id); var firstAfter = DateTimeOffset.UtcNow;
            Assert.That(connected.ConnectedAt, Is.Not.Null); Assert.That(connected.ConnectedAt!.Value, Is.InRange(firstBefore.AddTicks(-9), firstAfter));
            Assert.That(connected.LastSeenAt, Is.EqualTo(connected.ConnectedAt));
            expectedHomes[homeId].ConnectionId = first.Id; expectedHomes[homeId].ConnectedAt = connected.ConnectedAt;
            expectedHomes[homeId].LastSeenAt = connected.LastSeenAt; expectedHomes[homeId].AwaitingSnapshot = true;
            await SettleExpected(firstBefore, firstAfter); await AssertState(); await RejectUpgrade(first.Token, HttpStatusCode.Conflict);
            await SeedPending("replacement-pending");
            var second = await Negotiate(); var secondSocket = Socket(); var secondBefore = DateTimeOffset.UtcNow;
            await Upgrade(secondSocket, second.Token); Assert.That(await Handshake(secondSocket, "json"), Is.EqualTo("{}"));
            connected = await PollHome(home => home.ConnectionId == second.Id); var secondAfter = DateTimeOffset.UtcNow;
            Assert.That(connected.ConnectedAt!.Value, Is.InRange(secondBefore.AddTicks(-9), secondAfter)); Assert.That(connected.LastSeenAt, Is.EqualTo(connected.ConnectedAt));
            expectedHomes[homeId].ConnectionId = second.Id; expectedHomes[homeId].ConnectedAt = connected.ConnectedAt; expectedHomes[homeId].LastSeenAt = connected.LastSeenAt;
            await SettleExpected(secondBefore, secondAfter); await AssertState();
            Assert.That(firstSocket.State, Is.EqualTo(WebSocketState.Open)); await SeedPending("disconnect-pending");
            // Observe the obsolete connection's disconnect callback entering the real transaction.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                await using var locker = new NpgsqlConnection(env.Connection); await locker.OpenAsync(timeout.Token);
                await using var observer = new NpgsqlConnection(env.Connection); await observer.OpenAsync(timeout.Token);
                await using var transaction = await locker.BeginTransactionAsync(timeout.Token); Task closing;
                try
                {
                    await using (var command = locker.CreateCommand()) { command.Transaction = transaction; command.CommandText = "SELECT pg_advisory_xact_lock(72417022153401)"; await command.ExecuteNonQueryAsync(timeout.Token); }
                    closing = Close(firstSocket); var observed = false;
                    for (var attempt = 0; attempt < 120; attempt++)
                    {
                        await using var command = observer.CreateCommand(); command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND state='active' AND wait_event_type='Lock' AND wait_event='advisory' AND query LIKE '%72417022153401%')";
                        observed = (bool)(await command.ExecuteScalarAsync(timeout.Token))!; if (observed) break; await Task.Delay(25, timeout.Token);
                    }
                    Assert.That(observed, Is.True, "Observe the old disconnect callback, rather than only the transport close acknowledgement.");
                }
                finally { await transaction.RollbackAsync(CancellationToken.None); }
                await closing;
                await using var barrier = observer.CreateCommand(); barrier.CommandText = "SELECT pg_advisory_xact_lock(72417022153401)"; await barrier.ExecuteNonQueryAsync(timeout.Token);
            }
            await AssertState();
            var closeBefore = DateTimeOffset.UtcNow; await Close(secondSocket);
            await PollHome(home => home.ConnectionId == null); var closeAfter = DateTimeOffset.UtcNow;
            expectedHomes[homeId].ConnectionId = null; await SettleExpected(closeBefore, closeAfter); await AssertState();
        }
        finally
        {
            foreach (var socket in sockets) { try { await Close(socket); } finally { socket.Dispose(); } }
        }
    }
    [Test, Category("SmartHomeAgentExchange")]
    public async Task AgentExchangeSnapshotsValidateAtomicallyWithoutDeliveringCommands()
    {
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Exchange category requires a fresh baseline.");
        var homeId = env.Id("exchange-home"); var foreignId = env.Id("exchange-foreign");
        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var old = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset Now() { var now = DateTimeOffset.UtcNow; return now.AddTicks(-(now.Ticks % 10)); }
        using (var db = env.Db())
        {
            db.SmartHomes.AddRange(new SmartHomeDb { Id = homeId, OwnerId = env.Id("owner"), Name = "Synthetic exchange", Generation = 31,
                TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), TokenExpiresAt = Now().AddHours(1),
                SnapshotAt = old, DevicesJson = "[]" },
                new SmartHomeDb { Id = foreignId, OwnerId = env.Id("other"), Name = "Foreign exchange sentinel", Generation = 43 });
            foreach (var status in new[] { "queued", "sent", "confirmed" })
                db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id("exchange-foreign-" + status), HomeId = foreignId,
                    DeviceId = "Foreign.Plug", On = true, CreatedAt = old, ExpiresAt = old.AddMinutes(1), Status = status,
                    SentAt = status == "sent" ? old : null, CompletedAt = status == "confirmed" ? old : null, ConnectionId = "foreign-preserved" });
            await db.SaveChangesAsync();
        }
        async Task<Dictionary<Guid, SmartHomeDb>> Homes() { using var db = env.Db(); return await db.SmartHomes.AsNoTracking().ToDictionaryAsync(x => x.Id); }
        async Task<Dictionary<Guid, SmartHomeCommandDb>> Commands() { using var db = env.Db(); return await db.SmartHomeCommands.AsNoTracking().ToDictionaryAsync(x => x.Id); }
        var expectedHomes = await Homes(); var expectedCommands = await Commands();
        var unrelated = await env.Snapshot(includeCommands: false, includeHomes: false); snapshot = await env.Snapshot();
        async Task AssertState()
        {
            var homes = await Homes(); var commands = await Commands();
            Assert.That(homes.Keys, Is.EquivalentTo(expectedHomes.Keys)); Assert.That(commands.Keys, Is.EquivalentTo(expectedCommands.Keys));
            foreach (var (id, expected) in expectedHomes)
            {
                var actualJson = JsonSerializer.SerializeToNode(homes[id])!.AsObject(); var expectedJson = JsonSerializer.SerializeToNode(expected)!.AsObject();
                // jsonb normalizes whitespace, escaping and object key order. Compare its entire
                // JSON value, while keeping every other persisted column exact.
                actualJson[nameof(SmartHomeDb.DevicesJson)] = JsonNode.Parse(homes[id].DevicesJson);
                expectedJson[nameof(SmartHomeDb.DevicesJson)] = JsonNode.Parse(expected.DevicesJson);
                var changed = expectedJson.Where(pair => !JsonNode.DeepEquals(actualJson[pair.Key], pair.Value)).Select(pair => pair.Key);
                Assert.That(JsonNode.DeepEquals(actualJson, expectedJson), Is.True, "Exchange home " + id + " differs in: " + string.Join(", ", changed));
            }
            foreach (var (id, expected) in expectedCommands)
            {
                var actualJson = JsonSerializer.SerializeToNode(commands[id])!.AsObject(); var expectedJson = JsonSerializer.SerializeToNode(expected)!.AsObject();
                var changed = expectedJson.Where(pair => !JsonNode.DeepEquals(actualJson[pair.Key], pair.Value)).Select(pair => pair.Key);
                Assert.That(JsonNode.DeepEquals(actualJson, expectedJson), Is.True, "Exchange command " + id + " differs in: " + string.Join(", ", changed));
            }
            Assert.That(await env.Snapshot(includeCommands: false, includeHomes: false), Is.EqualTo(unrelated)); snapshot = await env.Snapshot();
        }
        async Task<SmartHomeDb> Poll(Func<SmartHomeDb, bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true) { timeout.Token.ThrowIfCancellationRequested(); var home = (await Homes())[homeId]; if (condition(home)) return home; await Task.Delay(25, timeout.Token); }
        }
        using var negotiation = new HttpRequestMessage(HttpMethod.Post, Api + "/agent/hub/negotiate?negotiateVersion=1");
        negotiation.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); negotiation.Headers.Add("X-Correlation-Id", "smart-home-exchange");
        using var negotiated = await client.SendAsync(negotiation);
        Assert.That(negotiated.StatusCode, Is.EqualTo(HttpStatusCode.OK)); PublicHttpContractTests.AssertCorrelation(negotiated, "echo", "smart-home-exchange");
        Assert.That(negotiated.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        var negotiationJson = JsonNode.Parse(await negotiated.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(negotiationJson.Select(x => x.Key), Is.EquivalentTo(new[] { "negotiateVersion", "connectionId", "connectionToken", "availableTransports" }));
        Assert.That(negotiationJson["negotiateVersion"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(JsonNode.DeepEquals(negotiationJson["availableTransports"], JsonSerializer.SerializeToNode(new[] { new { transport = "WebSockets", transferFormats = new[] { "Text", "Binary" } } })), Is.True);
        var connectionId = negotiationJson["connectionId"]!.GetValue<string>(); var connectionToken = negotiationJson["connectionToken"]!.GetValue<string>();
        Assert.That(connectionId, Does.Match("\\A[A-Za-z0-9_-]{22}\\z")); Assert.That(connectionToken, Does.Match("\\A[A-Za-z0-9_-]{22}\\z")); Assert.That(connectionId, Is.Not.EqualTo(connectionToken));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        using var socket = new ClientWebSocket(); socket.Options.Proxy = null;
        socket.Options.HttpVersion = HttpVersion.Version11; socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact; socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token); socket.Options.SetRequestHeader("X-Correlation-Id", "smart-home-exchange");
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is X509Certificate2 leaf &&
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None && leaf.GetCertHashString(HashAlgorithmName.SHA256) == env.Config["tlsSha256"]!.GetValue<string>() &&
            DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime();
        var uri = new Uri(client.BaseAddress!, Api + "/agent/hub?id=" + Uri.EscapeDataString(connectionToken)); Assert.That(uri.Host, Is.EqualTo("127.0.0.1"));
        var incoming = new List<byte>();
        async Task Send(JsonNode value, CancellationToken ct)
        { await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(value.ToJsonString() + "\u001e")), WebSocketMessageType.Text, true, ct); }
        async Task<JsonObject> Read(CancellationToken ct)
        {
            var buffer = new byte[8192];
            while (true)
            {
                var separator = incoming.IndexOf(0x1e);
                if (separator >= 0)
                {
                    var raw = Encoding.UTF8.GetString(incoming.Take(separator).ToArray()); incoming.RemoveRange(0, separator + 1);
                    Assert.That(raw, Does.Not.Contain(token)); return JsonNode.Parse(raw)!.AsObject();
                }
                var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct); Assert.That(received.MessageType, Is.EqualTo(WebSocketMessageType.Text));
                incoming.AddRange(buffer.Take(received.Count)); Assert.That(incoming.Count, Is.LessThanOrEqualTo(65536));
            }
        }
        var invocation = 0;
        async Task<(JsonObject Completion, DateTimeOffset Before, DateTimeOffset After)> Invoke(JsonNode? request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var id = (++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var before = DateTimeOffset.UtcNow;
            await Send(new JsonObject { ["type"] = 1, ["invocationId"] = id, ["target"] = "Exchange", ["arguments"] = new JsonArray(request?.DeepClone()) }, timeout.Token);
            while (true)
            {
                var frame = await Read(timeout.Token);
                if (frame["type"]!.GetValue<int>() == 6) { Assert.That(frame.Count, Is.EqualTo(1)); continue; }
                Assert.That(frame["type"]!.GetValue<int>(), Is.EqualTo(3)); Assert.That(frame["invocationId"]!.GetValue<string>(), Is.EqualTo(id));
                return (frame, before, DateTimeOffset.UtcNow);
            }
        }
        JsonObject Request(JsonArray? devices = null) => new() { ["snapshotAt"] = Now(), ["devices"] = devices ?? new JsonArray(), ["results"] = new JsonArray() };
        JsonObject Device(string id = "Plug.Main:01") => new() { ["id"] = id, ["name"] = "Synthetic plug", ["model"] = null, ["online"] = true,
            ["capabilities"] = new JsonArray("power.read", "power.set", "temperature.read"), ["power"] = false, ["temperatureCelsius"] = -100, ["updatedAt"] = old };
        async Task Reject(JsonNode? request, string code)
        {
            var before = await env.Snapshot(); var (completion, _, _) = await Invoke(request);
            Assert.That(completion.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "invocationId", "error" }));
            Assert.That(completion["error"]!.GetValue<string>(), Is.EqualTo("An unexpected error occurred invoking 'Exchange' on the server. HubException: " + code));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open)); Assert.That(await env.Snapshot(), Is.EqualTo(before)); await AssertState();
        }
        async Task Accept(JsonObject request, string? settlement = null)
        {
            var (completion, before, after) = await Invoke(request);
            Assert.That(completion.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "invocationId", "result" })); var result = completion["result"]!.AsObject();
            Assert.That(result.Select(x => x.Key), Is.EquivalentTo(new[] { "serverTime", "commands" })); Assert.That(result["commands"]!.AsArray(), Is.Empty);
            var serverTime = result["serverTime"]!.GetValue<DateTimeOffset>(); Assert.That(serverTime, Is.InRange(before.AddTicks(-9), after));
            var actual = (await Homes())[homeId]; Assert.That((serverTime - actual.LastSeenAt!.Value).Ticks, Is.InRange(0L, 9L));
            expectedHomes[homeId].LastSeenAt = actual.LastSeenAt; expectedHomes[homeId].SnapshotAt = request["snapshotAt"]!.GetValue<DateTimeOffset>().ToUniversalTime(); expectedHomes[homeId].AwaitingSnapshot = false;
            var devices = request["devices"]?.Deserialize<List<DeviceDto>>(WebJson) ?? new List<DeviceDto>();
            expectedHomes[homeId].DevicesJson = JsonSerializer.Serialize(devices);
            if (settlement != null)
            {
                var actualCommands = await Commands();
                foreach (var command in expectedCommands.Values.Where(x => x.HomeId == homeId && x.Status is "queued" or "sent"))
                {
                    var completed = actualCommands[command.Id].CompletedAt; Assert.That(completed, Is.Not.Null); Assert.That((serverTime - completed!.Value).Ticks, Is.InRange(0L, 9L));
                    command.Status = command.Status == "queued" ? "expired" : "unknown"; command.CompletedAt = completed; command.ErrorCode = settlement;
                }
            }
            await AssertState();
        }
        async Task Pending(string label, bool stale)
        {
            using (var db = env.Db())
            {
                var home = await db.SmartHomes.SingleAsync(x => x.Id == homeId); home.LastSeenAt = stale ? Now().AddMinutes(-1) : Now();
                foreach (var status in new[] { "queued", "sent", "confirmed" }) db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id(label + status), HomeId = homeId,
                    DeviceId = "Plug.Main:01", On = true, CreatedAt = old, ExpiresAt = stale ? Now().AddHours(1) : Now().AddMinutes(-1), Status = status,
                    SentAt = status == "sent" ? old : null, CompletedAt = status == "confirmed" ? old : null, ConnectionId = connectionId });
                await db.SaveChangesAsync();
            }
            expectedHomes[homeId].LastSeenAt = (await Homes())[homeId].LastSeenAt; var commands = await Commands();
            foreach (var status in new[] { "queued", "sent", "confirmed" }) expectedCommands.Add(env.Id(label + status), commands[env.Id(label + status)]); await AssertState();
        }
        try
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var before = DateTimeOffset.UtcNow; await socket.ConnectAsync(new UriBuilder(uri) { Scheme = "wss" }.Uri, timeout.Token);
                Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols)); Assert.That(socket.HttpResponseHeaders!["X-Correlation-Id"], Is.EqualTo(new[] { "smart-home-exchange" }));
                Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False); await Send(new JsonObject { ["protocol"] = "json", ["version"] = 1 }, timeout.Token);
                Assert.That(await Read(timeout.Token), Is.Empty); var connected = await Poll(x => x.ConnectionId == connectionId);
                Assert.That(connected.ConnectedAt!.Value, Is.InRange(before.AddTicks(-9), DateTimeOffset.UtcNow)); Assert.That(connected.LastSeenAt, Is.EqualTo(connected.ConnectedAt));
                expectedHomes[homeId].ConnectionId = connectionId; expectedHomes[homeId].ConnectedAt = connected.ConnectedAt; expectedHomes[homeId].LastSeenAt = connected.LastSeenAt; expectedHomes[homeId].AwaitingSnapshot = true; await AssertState();
            }
            await Accept(Request());
            var offsetDevice = Device(); offsetDevice["updatedAt"] = "2025-01-01T02:00:00.0000000+02:00";
            await Accept(Request(new JsonArray(offsetDevice)));
            var rich = Device(); rich["name"] = string.Concat(Enumerable.Repeat("😀", 40)); rich["model"] = new string('M', 80);
            await Accept(Request(new JsonArray(rich.DeepClone())));
            rich["temperatureCelsius"] = 250; await Accept(Request(new JsonArray(rich.DeepClone())));
            var thirtyTwo = new JsonArray(); for (var i = 0; i < 32; i++) thirtyTwo.Add(Device(i == 0 ? new string('A', 80) : "Device." + i));
            await Accept(Request(thirtyTwo));
            var defaults = Request(); defaults.Remove("devices"); defaults.Remove("results"); await Accept(defaults);
            var baseline = Device(); baseline["updatedAt"] = Now().AddSeconds(-1); await Accept(Request(new JsonArray(baseline.DeepClone())));
            await Reject(null, "invalid_or_stale_snapshot");
            foreach (var property in new[] { "devices", "results" }) { var request = Request(); request[property] = null; await Reject(request, "invalid_or_stale_snapshot"); }
            var tooMany = Request(); tooMany["devices"] = new JsonArray(Enumerable.Range(0, 33).Select(i => (JsonNode)Device("Device." + i)).ToArray()); await Reject(tooMany, "invalid_or_stale_snapshot");
            foreach (var time in new[] { Now().AddMinutes(-1), Now().AddMinutes(1), expectedHomes[homeId].ConnectedAt!.Value.AddTicks(-10), expectedHomes[homeId].SnapshotAt!.Value.AddTicks(-10) })
            { var request = Request(); request["snapshotAt"] = time; await Reject(request, "invalid_or_stale_snapshot"); }
            await Reject(Request(new JsonArray((JsonNode?)null)), "invalid_devices"); await Reject(Request(new JsonArray(baseline.DeepClone(), baseline.DeepClone())), "invalid_devices");
            var mutations = new Action<JsonObject>[] {
                d => d["id"] = "bad/id", d => d["id"] = new string('a', 81), d => d["name"] = " ", d => d["name"] = "bad\nname", d => d["name"] = new string('n', 81), d => d["model"] = new string('m', 81),
                d => d["capabilities"] = null, d => d["capabilities"] = new JsonArray("power.read", "power.set", "temperature.read", "unknown"), d => d["capabilities"] = new JsonArray("power.read", "power.read"),
                d => d["capabilities"] = new JsonArray("Power.Read"), d => { d["capabilities"] = new JsonArray("temperature.read"); d["power"] = false; },
                d => d["capabilities"] = new JsonArray("power.read"), d => d["temperatureCelsius"] = -100.01, d => d["temperatureCelsius"] = 250.01,
                d => d["updatedAt"] = Now().AddMinutes(1), d => d["updatedAt"] = DateTimeOffset.UnixEpoch.AddTicks(-10), d => d["updatedAt"] = old
            };
            foreach (var mutate in mutations) { var device = (JsonObject)baseline.DeepClone(); mutate(device); await Reject(Request(new JsonArray(device)), "invalid_device"); }
            JsonObject Result(Guid id) => new() { ["commandId"] = id, ["status"] = "confirmed", ["power"] = false, ["observedAt"] = Now(), ["errorCode"] = null };
            foreach (var bad in new JsonNode?[] { null, Result(Guid.Empty), new JsonObject { ["commandId"] = env.Id("unknown-result"), ["status"] = "Confirmed" }, new JsonObject { ["commandId"] = env.Id("unknown-result"), ["status"] = "failed", ["errorCode"] = "bad/code" } })
            { var request = Request(); request["results"] = new JsonArray(bad); await Reject(request, "invalid_result"); }
            var duplicate = Request(); duplicate["results"] = new JsonArray(Result(env.Id("unknown-result")), Result(env.Id("unknown-result"))); await Reject(duplicate, "duplicate_result");
            var sixtyFive = Request(); sixtyFive["results"] = new JsonArray(Enumerable.Range(0, 65).Select(i => (JsonNode)Result(env.Id("missing-" + i))).ToArray()); await Reject(sixtyFive, "invalid_or_stale_snapshot");
            await Pending("exchange-timeout-", false);
            var sixtyFour = Request(new JsonArray(baseline.DeepClone())); sixtyFour["results"] = new JsonArray(Enumerable.Range(0, 64).Select(i => (JsonNode)Result(env.Id("missing-" + i))).ToArray());
            await Reject(sixtyFour, "unknown_command"); // Expire and home changes must roll back together.
            await Accept(Request(new JsonArray(baseline.DeepClone())), "command_timeout");
            await Pending("exchange-silence-", true); await Accept(Request(new JsonArray(baseline.DeepClone())), "connection_lost");
            var replay = Request(new JsonArray(baseline.DeepClone())); await Accept(replay); await Accept((JsonObject)replay.DeepClone());
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token);
            if (socket.CloseStatus.HasValue) { Assert.That(socket.CloseStatus, Is.EqualTo(WebSocketCloseStatus.NormalClosure)); Assert.That(socket.CloseStatusDescription, Is.Empty); }
            await Poll(x => x.ConnectionId == null); expectedHomes[homeId].ConnectionId = null; await AssertState();
            Assert.That(metadataReads, Is.Zero); Assert.That(jwksReads, Is.Zero);
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (socket.State == WebSocketState.Open) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
            else if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
        }
    }

    [Test, Category("SmartHomeAgentCommands")]
    public async Task AgentCommandsDeliverOnceAndSettleWithAtomicReadback()
    {
        using (var db = env.Db()) Assert.That(await db.SmartHomes.CountAsync(), Is.Zero, "Exchange category requires a fresh baseline.");
        var homeId = env.Id("commands-home"); var foreignId = env.Id("commands-foreign");
        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var old = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset Now() { var now = DateTimeOffset.UtcNow; return now.AddTicks(-(now.Ticks % 10)); }
        using (var db = env.Db())
        {
            db.SmartHomes.AddRange(new SmartHomeDb { Id = homeId, OwnerId = env.Id("owner"), Name = "Synthetic commands", Generation = 31,
                TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), TokenExpiresAt = Now().AddHours(1),
                SnapshotAt = old, DevicesJson = "[]" },
                new SmartHomeDb { Id = foreignId, OwnerId = env.Id("other"), Name = "Foreign command sentinel", Generation = 43 });
            foreach (var status in new[] { "queued", "sent", "confirmed" })
                db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = env.Id("commands-foreign-" + status), HomeId = foreignId,
                    DeviceId = "Foreign.Plug", On = true, CreatedAt = old, ExpiresAt = old.AddMinutes(1), Status = status,
                    SentAt = status == "sent" ? old : null, CompletedAt = status == "confirmed" ? old : null, ConnectionId = "foreign-preserved" });
            await db.SaveChangesAsync();
        }
        async Task<Dictionary<Guid, SmartHomeDb>> Homes() { using var db = env.Db(); return await db.SmartHomes.AsNoTracking().ToDictionaryAsync(x => x.Id); }
        async Task<Dictionary<Guid, SmartHomeCommandDb>> Commands() { using var db = env.Db(); return await db.SmartHomeCommands.AsNoTracking().ToDictionaryAsync(x => x.Id); }
        var expectedHomes = await Homes(); var expectedCommands = await Commands();
        var unrelated = await env.Snapshot(includeCommands: false, includeHomes: false); snapshot = await env.Snapshot();
        async Task AssertState()
        {
            var homes = await Homes(); var commands = await Commands();
            Assert.That(homes.Keys, Is.EquivalentTo(expectedHomes.Keys)); Assert.That(commands.Keys, Is.EquivalentTo(expectedCommands.Keys));
            foreach (var (id, expected) in expectedHomes)
            {
                var actualJson = JsonSerializer.SerializeToNode(homes[id])!.AsObject(); var expectedJson = JsonSerializer.SerializeToNode(expected)!.AsObject();
                // jsonb normalizes whitespace, escaping and object key order. Compare its entire
                // JSON value, while keeping every other persisted column exact.
                actualJson[nameof(SmartHomeDb.DevicesJson)] = JsonNode.Parse(homes[id].DevicesJson);
                expectedJson[nameof(SmartHomeDb.DevicesJson)] = JsonNode.Parse(expected.DevicesJson);
                var changed = expectedJson.Where(pair => !JsonNode.DeepEquals(actualJson[pair.Key], pair.Value)).Select(pair => pair.Key);
                Assert.That(JsonNode.DeepEquals(actualJson, expectedJson), Is.True, "Exchange home " + id + " differs in: " + string.Join(", ", changed));
            }
            foreach (var (id, expected) in expectedCommands)
            {
                var actualJson = JsonSerializer.SerializeToNode(commands[id])!.AsObject(); var expectedJson = JsonSerializer.SerializeToNode(expected)!.AsObject();
                var changed = expectedJson.Where(pair => !JsonNode.DeepEquals(actualJson[pair.Key], pair.Value)).Select(pair => pair.Key);
                Assert.That(JsonNode.DeepEquals(actualJson, expectedJson), Is.True, "Exchange command " + id + " differs in: " + string.Join(", ", changed));
            }
            Assert.That(await env.Snapshot(includeCommands: false, includeHomes: false), Is.EqualTo(unrelated)); snapshot = await env.Snapshot();
        }
        async Task<SmartHomeDb> Poll(Func<SmartHomeDb, bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true) { timeout.Token.ThrowIfCancellationRequested(); var home = (await Homes())[homeId]; if (condition(home)) return home; await Task.Delay(25, timeout.Token); }
        }
        using var negotiation = new HttpRequestMessage(HttpMethod.Post, Api + "/agent/hub/negotiate?negotiateVersion=1");
        negotiation.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); negotiation.Headers.Add("X-Correlation-Id", "smart-home-exchange");
        using var negotiated = await client.SendAsync(negotiation);
        Assert.That(negotiated.StatusCode, Is.EqualTo(HttpStatusCode.OK)); PublicHttpContractTests.AssertCorrelation(negotiated, "echo", "smart-home-exchange");
        Assert.That(negotiated.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        var negotiationJson = JsonNode.Parse(await negotiated.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(negotiationJson.Select(x => x.Key), Is.EquivalentTo(new[] { "negotiateVersion", "connectionId", "connectionToken", "availableTransports" }));
        Assert.That(negotiationJson["negotiateVersion"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(JsonNode.DeepEquals(negotiationJson["availableTransports"], JsonSerializer.SerializeToNode(new[] { new { transport = "WebSockets", transferFormats = new[] { "Text", "Binary" } } })), Is.True);
        var connectionId = negotiationJson["connectionId"]!.GetValue<string>(); var connectionToken = negotiationJson["connectionToken"]!.GetValue<string>();
        Assert.That(connectionId, Does.Match("\\A[A-Za-z0-9_-]{22}\\z")); Assert.That(connectionToken, Does.Match("\\A[A-Za-z0-9_-]{22}\\z")); Assert.That(connectionId, Is.Not.EqualTo(connectionToken));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        using var socket = new ClientWebSocket(); socket.Options.Proxy = null;
        socket.Options.HttpVersion = HttpVersion.Version11; socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact; socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token); socket.Options.SetRequestHeader("X-Correlation-Id", "smart-home-exchange");
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is X509Certificate2 leaf &&
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None && leaf.GetCertHashString(HashAlgorithmName.SHA256) == env.Config["tlsSha256"]!.GetValue<string>() &&
            DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime();
        var uri = new Uri(client.BaseAddress!, Api + "/agent/hub?id=" + Uri.EscapeDataString(connectionToken)); Assert.That(uri.Host, Is.EqualTo("127.0.0.1"));
        var incoming = new List<byte>();
        async Task Send(JsonNode value, CancellationToken ct)
        { await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(value.ToJsonString() + "\u001e")), WebSocketMessageType.Text, true, ct); }
        async Task<JsonObject> Read(CancellationToken ct)
        {
            var buffer = new byte[8192];
            while (true)
            {
                var separator = incoming.IndexOf(0x1e);
                if (separator >= 0)
                {
                    var raw = Encoding.UTF8.GetString(incoming.Take(separator).ToArray()); incoming.RemoveRange(0, separator + 1);
                    Assert.That(raw, Does.Not.Contain(token)); return JsonNode.Parse(raw)!.AsObject();
                }
                var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct); Assert.That(received.MessageType, Is.EqualTo(WebSocketMessageType.Text));
                incoming.AddRange(buffer.Take(received.Count)); Assert.That(incoming.Count, Is.LessThanOrEqualTo(65536));
            }
        }
        var invocation = 0;
        async Task<(JsonObject Completion, DateTimeOffset Before, DateTimeOffset After)> Invoke(JsonNode? request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var id = (++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var before = DateTimeOffset.UtcNow;
            await Send(new JsonObject { ["type"] = 1, ["invocationId"] = id, ["target"] = "Exchange", ["arguments"] = new JsonArray(request?.DeepClone()) }, timeout.Token);
            while (true)
            {
                var frame = await Read(timeout.Token);
                if (frame["type"]!.GetValue<int>() == 6) { Assert.That(frame.Count, Is.EqualTo(1)); continue; }
                Assert.That(frame["type"]!.GetValue<int>(), Is.EqualTo(3)); Assert.That(frame["invocationId"]!.GetValue<string>(), Is.EqualTo(id));
                return (frame, before, DateTimeOffset.UtcNow);
            }
        }
        async Task SendOn(ClientWebSocket other, List<byte> buffer, JsonNode value, CancellationToken ct)
        {
            _ = buffer;
            await other.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(value.ToJsonString() + "\u001e")), WebSocketMessageType.Text, true, ct);
        }
        async Task<JsonObject> ReadOn(ClientWebSocket other, List<byte> buffer, CancellationToken ct)
        {
            var bytes = new byte[8192];
            while (true)
            {
                var separator = buffer.IndexOf(0x1e);
                if (separator >= 0)
                {
                    var raw = Encoding.UTF8.GetString(buffer.Take(separator).ToArray()); buffer.RemoveRange(0, separator + 1);
                    Assert.That(raw, Does.Not.Contain(token)); return JsonNode.Parse(raw)!.AsObject();
                }
                var received = await other.ReceiveAsync(new ArraySegment<byte>(bytes), ct); Assert.That(received.MessageType, Is.EqualTo(WebSocketMessageType.Text));
                buffer.AddRange(bytes.Take(received.Count)); Assert.That(buffer.Count, Is.LessThanOrEqualTo(65536));
            }
        }
        async Task<(JsonObject Completion, DateTimeOffset Before, DateTimeOffset After)> InvokeOn(ClientWebSocket other, List<byte> buffer, JsonNode? request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var id = (++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var before = DateTimeOffset.UtcNow;
            await SendOn(other, buffer, new JsonObject { ["type"] = 1, ["invocationId"] = id, ["target"] = "Exchange", ["arguments"] = new JsonArray(request?.DeepClone()) }, timeout.Token);
            while (true)
            {
                var frame = await ReadOn(other, buffer, timeout.Token);
                if (frame["type"]!.GetValue<int>() == 6) { Assert.That(frame.Count, Is.EqualTo(1)); continue; }
                Assert.That(frame["type"]!.GetValue<int>(), Is.EqualTo(3)); Assert.That(frame["invocationId"]!.GetValue<string>(), Is.EqualTo(id));
                return (frame, before, DateTimeOffset.UtcNow);
            }
        }
        async Task<JsonObject> ReadCompletionOn(ClientWebSocket other, List<byte> buffer, string id, CancellationToken ct)
        {
            while (true)
            {
                var frame = await ReadOn(other, buffer, ct);
                if (frame["type"]!.GetValue<int>() == 6) { Assert.That(frame.Count, Is.EqualTo(1)); continue; }
                Assert.That(frame["type"]!.GetValue<int>(), Is.EqualTo(3)); Assert.That(frame["invocationId"]!.GetValue<string>(), Is.EqualTo(id));
                return frame;
            }
        }
        const string deviceId = "Plug.Main:01";
        JsonObject Device(DateTimeOffset at, bool? power = true) => new() { ["id"] = deviceId, ["name"] = "Synthetic command plug", ["model"] = null,
            ["online"] = true, ["capabilities"] = new JsonArray("power.read", "power.set"), ["power"] = power, ["temperatureCelsius"] = null, ["updatedAt"] = at };
        JsonObject Request(JsonArray? devices = null, JsonArray? results = null)
        { var now = Now(); return new() { ["snapshotAt"] = now, ["devices"] = devices ?? new JsonArray(Device(now)), ["results"] = results ?? new JsonArray() }; }
        JsonObject Ack(Guid id, DateTimeOffset at, string status = "confirmed", bool? power = true, string? error = null) => new()
        { ["commandId"] = id, ["status"] = status, ["power"] = power, ["observedAt"] = at, ["errorCode"] = error };
        void Dto(JsonNode actual, SmartHomeCommandDb row, DateTimeOffset? sent = null, DateTimeOffset? created = null)
        {
            var start = created ?? row.CreatedAt;
            Assert.That(JsonNode.DeepEquals(actual, JsonSerializer.SerializeToNode(new { id = row.Id, homeId = row.HomeId, deviceId = row.DeviceId, operation = "power.set", on = row.On,
                createdAt = start, expiresAt = created.HasValue ? start.AddSeconds(30) : row.ExpiresAt, sentAt = sent ?? row.SentAt, status = row.Status,
                completedAt = row.CompletedAt, errorCode = row.ErrorCode }, WebJson)), Is.True, "Exact command DTO: " + row.Id);
        }
        DateTimeOffset ApplyHome(JsonObject request, JsonObject completion, DateTimeOffset before, DateTimeOffset after)
        {
            Assert.That(completion.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "invocationId", "result" })); var result = completion["result"]!.AsObject();
            Assert.That(result.Select(x => x.Key), Is.EquivalentTo(new[] { "serverTime", "commands" })); var now = result["serverTime"]!.GetValue<DateTimeOffset>();
            Assert.That(now, Is.InRange(before.AddTicks(-9), after));
            expectedHomes[homeId].LastSeenAt = now.AddTicks(-(now.Ticks % 10)); expectedHomes[homeId].SnapshotAt = request["snapshotAt"]!.GetValue<DateTimeOffset>().ToUniversalTime();
            expectedHomes[homeId].AwaitingSnapshot = false; expectedHomes[homeId].DevicesJson = JsonSerializer.Serialize(request["devices"]!.Deserialize<List<DeviceDto>>(WebJson)); return now;
        }
        async Task<DateTimeOffset> Success(JsonObject request, Guid? delivered = null, Guid? settled = null, string? status = null, string? error = null)
        {
            var (completion, before, after) = await Invoke(request); var now = ApplyHome(request, completion, before, after); var commands = completion["result"]!["commands"]!.AsArray();
            Assert.That(commands.Count, Is.EqualTo(delivered.HasValue ? 1 : 0));
            if (delivered.HasValue)
            {
                var row = expectedCommands[delivered.Value]; row.Status = "sent"; row.SentAt = now.AddTicks(-(now.Ticks % 10)); Dto(commands[0]!, row, sent: now);
            }
            if (settled.HasValue)
            {
                var row = expectedCommands[settled.Value]; row.Status = status!; row.ErrorCode = error; row.CompletedAt = now.AddTicks(-(now.Ticks % 10));
            }
            await AssertState(); return now;
        }
        async Task Reject(JsonObject request, string code)
        {
            var before = await env.Snapshot(); var (completion, _, _) = await Invoke(request);
            Assert.That(completion.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "invocationId", "error" }));
            Assert.That(completion["error"]!.GetValue<string>(), Is.EqualTo("An unexpected error occurred invoking 'Exchange' on the server. HubException: " + code));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Open)); Assert.That(await env.Snapshot(), Is.EqualTo(before)); await AssertState();
        }
        async Task<Guid> Queue(string label, bool on = true, string? targetDeviceId = null, bool refresh = true)
        {
            if (refresh) await Success(Request()); var id = env.Id("command-" + label); var target = targetDeviceId ?? deviceId;
            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/homes/" + homeId + "/devices/" + Uri.EscapeDataString(target) + "/power")
                { Content = JsonContent.Create(new { commandId = id, on }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Jwt()); request.Headers.Add("X-Correlation-Id", "smart-home-command");
            var before = DateTimeOffset.UtcNow; using var response = await client.SendAsync(request); var after = DateTimeOffset.UtcNow;
            PublicHttpContractTests.AssertCorrelation(response, "echo", "smart-home-command"); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8")); Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            var dto = JsonNode.Parse(await response.Content.ReadAsStringAsync())!; var created = dto["createdAt"]!.GetValue<DateTimeOffset>(); Assert.That(created, Is.InRange(before.AddTicks(-9), after));
            var row = new SmartHomeCommandDb { Id = id, HomeId = homeId, DeviceId = target, On = on, CreatedAt = created.AddTicks(-(created.Ticks % 10)),
                ExpiresAt = created.AddSeconds(30).AddTicks(-(created.Ticks % 10)), Status = "queued", ConnectionId = connectionId };
            Dto(dto, row, created: created); expectedCommands.Add(id, row); await AssertState(); return id;
        }
        async Task<Guid> Sent(string label)
        { var id = await Queue(label); await Success(Request(), delivered: id); return id; }
        async Task MutateCommand(Guid id, Action<SmartHomeCommandDb> mutate)
        {
            using (var db = env.Db()) { var row = await db.SmartHomeCommands.SingleAsync(x => x.Id == id); mutate(row); await db.SaveChangesAsync(); }
            mutate(expectedCommands[id]); await AssertState();
        }
        try
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var before = DateTimeOffset.UtcNow; await socket.ConnectAsync(new UriBuilder(uri) { Scheme = "wss" }.Uri, timeout.Token);
                Assert.That(socket.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols)); Assert.That(socket.HttpResponseHeaders!["X-Correlation-Id"], Is.EqualTo(new[] { "smart-home-exchange" }));
                Assert.That(socket.HttpResponseHeaders.ContainsKey("Set-Cookie"), Is.False); await Send(new JsonObject { ["protocol"] = "json", ["version"] = 1 }, timeout.Token);
                Assert.That(await Read(timeout.Token), Is.Empty); var connected = await Poll(x => x.ConnectionId == connectionId);
                Assert.That(connected.ConnectedAt!.Value, Is.InRange(before.AddTicks(-9), DateTimeOffset.UtcNow)); Assert.That(connected.LastSeenAt, Is.EqualTo(connected.ConnectedAt));
                expectedHomes[homeId].ConnectionId = connectionId; expectedHomes[homeId].ConnectedAt = connected.ConnectedAt; expectedHomes[homeId].LastSeenAt = connected.LastSeenAt;
                expectedHomes[homeId].AwaitingSnapshot = true; await AssertState();
            }
            var once = await Queue("once");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var request = Request(); var before = DateTimeOffset.UtcNow; var first = (++invocation).ToString(); var second = (++invocation).ToString();
                foreach (var id in new[] { first, second }) await Send(new JsonObject { ["type"] = 1, ["invocationId"] = id, ["target"] = "Exchange", ["arguments"] = new JsonArray(request.DeepClone()) }, timeout.Token);
                var completions = new List<JsonObject>();
                while (completions.Count < 2) { var frame = await Read(timeout.Token); if (frame["type"]!.GetValue<int>() == 6) { Assert.That(frame.Count, Is.EqualTo(1)); continue; } Assert.That(frame["type"]!.GetValue<int>(), Is.EqualTo(3)); completions.Add(frame); }
                Assert.That(completions.Select(c => c["invocationId"]!.GetValue<string>()), Is.EqualTo(new[] { first, second }));
                var after = DateTimeOffset.UtcNow; var firstTime = ApplyHome(request, completions[0], before, after);
                var delivered = completions[0]["result"]!["commands"]!.AsArray(); Assert.That(delivered.Count, Is.EqualTo(1));
                expectedCommands[once].Status = "sent"; expectedCommands[once].SentAt = firstTime.AddTicks(-(firstTime.Ticks % 10)); Dto(delivered[0]!, expectedCommands[once], sent: firstTime);
                ApplyHome(request, completions[1], before, after); Assert.That(completions[1]["result"]!["commands"]!.AsArray(), Is.Empty); await AssertState();
            }
            await Success(Request()); // Sent commands are not redelivered on subsequent exchanges.
            var initial = Request(); initial["results"] = new JsonArray(Ack(once, initial["snapshotAt"]!.GetValue<DateTimeOffset>(), error: "ignored_on_confirmed"));
            await Success(initial, settled: once, status: "confirmed");
            var retry = Request(); retry["results"] = new JsonArray(Ack(once, Now(), "failed", false, "must_not_replace")); await Success(retry);
            var off = await Queue("confirmed-off", on: false); await Success(Request(), delivered: off);
            var offResult = Request(); offResult["devices"]![0]!["power"] = false;
            offResult["results"] = new JsonArray(Ack(off, offResult["snapshotAt"]!.GetValue<DateTimeOffset>(), power: false));
            await Success(offResult, settled: off, status: "confirmed");
            foreach (var variant in new[] { "opposite", "missing-power", "missing-observed", "missing-sent", "before-sent", "future-observed", "missing-device", "offline", "old-device-observation", "mismatching-power", "failed-default", "unknown-default", "failed-custom", "unknown-custom" })
            {
                var id = await Sent(variant);
                if (variant == "missing-sent") await MutateCommand(id, row => row.SentAt = null);
                var request = Request(); var at = request["snapshotAt"]!.GetValue<DateTimeOffset>(); var result = Ack(id, at);
                var device = request["devices"]![0]!.AsObject(); var status = "unknown"; string? error = "unconfirmed_result";
                switch (variant)
                {
                    case "opposite": result["power"] = false; device["power"] = false; status = "failed"; error = "device_rejected"; break;
                    case "missing-power": result["power"] = null; break;
                    case "missing-observed": result["observedAt"] = null; break;
                    case "missing-sent": break;
                    case "before-sent": result["observedAt"] = expectedCommands[id].SentAt!.Value.AddSeconds(-1); break;
                    case "future-observed": result["observedAt"] = at.AddMinutes(1); break;
                    case "missing-device": request["devices"] = new JsonArray(); break;
                    case "offline": device["online"] = false; break;
                    case "old-device-observation": device["updatedAt"] = expectedCommands[id].SentAt!.Value; break;
                    case "mismatching-power": device["power"] = false; break;
                    case "failed-default": result["status"] = "failed"; status = "failed"; error = "device_rejected"; break;
                    case "unknown-default": result["status"] = "unknown"; break;
                    case "failed-custom": result["status"] = "failed"; result["errorCode"] = "custom_failure"; status = "failed"; error = "custom_failure"; break;
                    case "unknown-custom": result["status"] = "unknown"; result["errorCode"] = "custom_unknown"; error = "custom_unknown"; break;
                }
                request["results"] = new JsonArray(result); await Success(request, settled: id, status: status, error: error);
                var terminalRetry = Request(); terminalRetry["results"] = new JsonArray(Ack(id, Now(), "confirmed", true, "ignored_terminal")); await Success(terminalRetry);
            }
            var atomic = await Sent("atomic"); var wrongId = env.Id("wrong-connection-terminal");
            using (var db = env.Db()) { db.SmartHomeCommands.Add(new SmartHomeCommandDb { Id = wrongId, HomeId = homeId, DeviceId = deviceId, On = true, CreatedAt = old, ExpiresAt = old,
                SentAt = old, CompletedAt = old, Status = "confirmed", ConnectionId = "obsolete-synthetic", ErrorCode = null }); await db.SaveChangesAsync(); }
            expectedCommands.Add(wrongId, (await Commands())[wrongId]); await AssertState();
            foreach (var (bad, code) in new[] { (env.Id("never-created-command"), "unknown_command"), (env.Id("commands-foreign-confirmed"), "unknown_command"), (wrongId, "command_connection_mismatch") })
            { var request = Request(); var at = request["snapshotAt"]!.GetValue<DateTimeOffset>(); request["results"] = new JsonArray(Ack(atomic, at), Ack(bad, at)); await Reject(request, code); }
            var duplicates = Request(); duplicates["results"] = new JsonArray(Ack(atomic, Now()), Ack(atomic, Now())); await Reject(duplicates, "duplicate_result");
            var finish = Request(); finish["results"] = new JsonArray(Ack(atomic, finish["snapshotAt"]!.GetValue<DateTimeOffset>())); await Success(finish, settled: atomic, status: "confirmed");
            var ignored = await Queue("queued-result"); var claim = Request(); claim["results"] = new JsonArray(Ack(ignored, Now(), "failed", false, "ignored_queued")); await Success(claim, delivered: ignored);
            var finishIgnored = Request(); finishIgnored["results"] = new JsonArray(Ack(ignored, finishIgnored["snapshotAt"]!.GetValue<DateTimeOffset>())); await Success(finishIgnored, settled: ignored, status: "confirmed");
            var overdue = await Sent("overdue-sent"); await MutateCommand(overdue, row => row.ExpiresAt = old);
            var late = Request(); late["results"] = new JsonArray(Ack(overdue, late["snapshotAt"]!.GetValue<DateTimeOffset>())); await Success(late, settled: overdue, status: "unknown", error: "command_timeout");
            foreach (var variant in new[] { "missing", "offline", "stale", "null-power", "missing-capability", "wrong-connection" })
            {
                var id = await Queue("unavailable-" + variant); var request = Request(); var device = request["devices"]![0]!.AsObject();
                switch (variant)
                {
                    case "missing": request["devices"] = new JsonArray(); break;
                    case "offline": device["online"] = false; break;
                    case "null-power": device["power"] = null; break;
                    case "missing-capability": device["capabilities"] = new JsonArray("power.read"); break;
                    case "wrong-connection": await MutateCommand(id, row => row.ConnectionId = "obsolete-synthetic"); break;
                    case "stale":
                        var previous = new[] { new DeviceDto { Id = deviceId, Name = "Synthetic command plug", Online = true, Power = true, Capabilities = new[] { "power.read", "power.set" }, UpdatedAt = old } };
                        using (var db = env.Db()) { var home = await db.SmartHomes.SingleAsync(x => x.Id == homeId); home.DevicesJson = JsonSerializer.Serialize(previous); await db.SaveChangesAsync(); }
                        expectedHomes[homeId].DevicesJson = JsonSerializer.Serialize(previous); await AssertState(); device["updatedAt"] = Now().AddSeconds(-40); break;
                }
                Assert.That(DateTimeOffset.UtcNow, Is.LessThan(expectedCommands[id].ExpiresAt.AddSeconds(-10)), "Exercise device availability, not command timeout.");
                await Success(request, settled: id, status: "expired", error: "device_unavailable");
            }
            var deviceIds = new[] { "Plug.First:01", "Plug.Second:02", "Plug.Third:03" };
            JsonArray ThreeDevices(DateTimeOffset at) => new(deviceIds.Select(id => { var device = Device(at); device["id"] = id; return (JsonNode)device; }).ToArray());
            var readyAt = Now(); await Success(Request(ThreeDevices(readyAt)));
            var orderedIds = new List<Guid>();
            foreach (var target in deviceIds) orderedIds.Add(await Queue("ordered-" + target, targetDeviceId: target, refresh: false));
            // Deliberately separate insertion order from CreatedAt order using owned fixture rows.
            var orderingAt = Now(); var offsets = new[] { -1, -3, -2 };
            for (var index = 0; index < orderedIds.Count; index++)
            {
                var created = orderingAt.AddSeconds(offsets[index]); await MutateCommand(orderedIds[index], row => row.CreatedAt = created);
            }
            Assert.That(orderedIds.Select(id => expectedCommands[id].CreatedAt).Distinct().Count(), Is.EqualTo(3));
            Assert.That(DateTimeOffset.UtcNow, Is.LessThan(readyAt.AddSeconds(10)), "Keep the three-device snapshot safely fresh through the queue batch.");
            var orderedRequest = Request(ThreeDevices(Now())); var (orderedCompletion, orderedBefore, orderedAfter) = await Invoke(orderedRequest);
            var orderedTime = ApplyHome(orderedRequest, orderedCompletion, orderedBefore, orderedAfter);
            var deliveredBatch = orderedCompletion["result"]!["commands"]!.AsArray(); var expectedOrder = new[] { orderedIds[1], orderedIds[2], orderedIds[0] };
            Assert.That(deliveredBatch.Select(command => command!["id"]!.GetValue<Guid>()), Is.EqualTo(expectedOrder));
            for (var index = 0; index < expectedOrder.Length; index++)
            {
                var row = expectedCommands[expectedOrder[index]]; row.Status = "sent"; row.SentAt = orderedTime.AddTicks(-(orderedTime.Ticks % 10));
                Dto(deliveredBatch[index]!, row, sent: orderedTime);
            }
            await AssertState(); await Success(Request(ThreeDevices(Now())));
            var batchAck = Request(ThreeDevices(Now())); var observed = batchAck["snapshotAt"]!.GetValue<DateTimeOffset>();
            // Device UpdatedAt must cover the same observed instant, not an earlier helper sample.
            batchAck["devices"] = ThreeDevices(observed); batchAck["results"] = new JsonArray(expectedOrder.Select(id => (JsonNode)Ack(id, observed)).ToArray());
            var (batchCompletion, batchBefore, batchAfter) = await Invoke(batchAck); var batchTime = ApplyHome(batchAck, batchCompletion, batchBefore, batchAfter);
            Assert.That(batchCompletion["result"]!["commands"]!.AsArray(), Is.Empty);
            foreach (var id in expectedOrder) { var row = expectedCommands[id]; row.Status = "confirmed"; row.CompletedAt = batchTime.AddTicks(-(batchTime.Ticks % 10)); row.ErrorCode = null; }
            await AssertState();
            // Cross-socket claim: after the second connection replaces the first, a newly queued
            // command must be delivered through the replacement connection exactly once.
            using var secondNegotiation = new HttpRequestMessage(HttpMethod.Post, Api + "/agent/hub/negotiate?negotiateVersion=1");
            secondNegotiation.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            secondNegotiation.Headers.Add("X-Correlation-Id", "smart-home-exchange");
            using var secondNegotiated = await client.SendAsync(secondNegotiation);
            Assert.That(secondNegotiated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            PublicHttpContractTests.AssertCorrelation(secondNegotiated, "echo", "smart-home-exchange");
            var secondNegotiationJson = JsonNode.Parse(await secondNegotiated.Content.ReadAsStringAsync())!.AsObject();
            var secondConnectionId = secondNegotiationJson["connectionId"]!.GetValue<string>();
            var secondConnectionToken = secondNegotiationJson["connectionToken"]!.GetValue<string>();
            using var replacement = new ClientWebSocket(); replacement.Options.Proxy = null;
            replacement.Options.HttpVersion = HttpVersion.Version11; replacement.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact; replacement.Options.CollectHttpResponseDetails = true;
            replacement.Options.SetRequestHeader("Authorization", "Bearer " + token); replacement.Options.SetRequestHeader("X-Correlation-Id", "smart-home-exchange");
            replacement.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is X509Certificate2 leaf &&
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None && leaf.GetCertHashString(HashAlgorithmName.SHA256) == env.Config["tlsSha256"]!.GetValue<string>() &&
                DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime();
            var secondIncoming = new List<byte>();
            using (var secondTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var secondBefore = DateTimeOffset.UtcNow;
                var secondUri = new UriBuilder(new Uri(client.BaseAddress!, Api + "/agent/hub?id=" + Uri.EscapeDataString(secondConnectionToken))) { Scheme = "wss" }.Uri;
                await replacement.ConnectAsync(secondUri, secondTimeout.Token);
                Assert.That(replacement.HttpStatusCode, Is.EqualTo(HttpStatusCode.SwitchingProtocols));
                await SendOn(replacement, secondIncoming, new JsonObject { ["protocol"] = "json", ["version"] = 1 }, secondTimeout.Token);
                Assert.That(await ReadOn(replacement, secondIncoming, secondTimeout.Token), Is.Empty);
                var secondHome = await Poll(x => x.ConnectionId == secondConnectionId);
                Assert.That(secondHome.ConnectedAt!.Value, Is.InRange(secondBefore.AddTicks(-9), DateTimeOffset.UtcNow));
                expectedHomes[homeId].ConnectionId = secondConnectionId;
                expectedHomes[homeId].ConnectedAt = secondHome.ConnectedAt;
                expectedHomes[homeId].LastSeenAt = secondHome.LastSeenAt;
                expectedHomes[homeId].AwaitingSnapshot = true;
                await AssertState();
            }
            connectionId = secondConnectionId;
            var replacementSnapshot = Request();
            var (replacementCompletion, replacementBefore, replacementAfter) = await InvokeOn(replacement, secondIncoming, replacementSnapshot);
            ApplyHome(replacementSnapshot, replacementCompletion, replacementBefore, replacementAfter);
            Assert.That(replacementCompletion["result"]!["commands"]!.AsArray(), Is.Empty);
            await AssertState();
            // The obsolete socket must not be able to heartbeat or claim work after replacement,
            // even when both Exchanges are in flight at the same time.
            var staleRequest = Request();
            var staleExchange = Invoke(staleRequest);
            var liveExchange = InvokeOn(replacement, secondIncoming, staleRequest);
            var (staleCompletion, _, _) = await staleExchange;
            var (liveCompletion, liveBefore, liveAfter) = await liveExchange;
            Assert.That(staleCompletion.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "invocationId", "error" }));
            Assert.That(staleCompletion["error"]!.GetValue<string>(), Is.EqualTo("An unexpected error occurred invoking 'Exchange' on the server. HubException: connection_replaced"));
            ApplyHome(staleRequest, liveCompletion, liveBefore, liveAfter);
            Assert.That(liveCompletion["result"]!["commands"]!.AsArray(), Is.Empty);
            await AssertState();
            var cross = await Queue("cross-socket", refresh: false);
            var crossRequest = Request(); var (crossCompletion, crossBefore, crossAfter) = await InvokeOn(replacement, secondIncoming, crossRequest);
            var crossTime = ApplyHome(crossRequest, crossCompletion, crossBefore, crossAfter);
            var crossCommands = crossCompletion["result"]!["commands"]!.AsArray();
            Assert.That(crossCommands.Count, Is.EqualTo(1));
            var crossRow = expectedCommands[cross]; crossRow.Status = "sent"; crossRow.SentAt = crossTime.AddTicks(-(crossTime.Ticks % 10));
            Dto(crossCommands[0]!, crossRow, sent: crossTime);
            await AssertState();
            var crossAck = Request(); var crossObserved = crossAck["snapshotAt"]!.GetValue<DateTimeOffset>();
            crossAck["results"] = new JsonArray(Ack(cross, crossObserved));
            var (crossAckCompletion, crossAckBefore, crossAckAfter) = await InvokeOn(replacement, secondIncoming, crossAck);
            var crossAckTime = ApplyHome(crossAck, crossAckCompletion, crossAckBefore, crossAckAfter);
            Assert.That(crossAckCompletion["result"]!["commands"]!.AsArray(), Is.Empty);
            crossRow.Status = "confirmed"; crossRow.CompletedAt = crossAckTime.AddTicks(-(crossAckTime.Ticks % 10)); crossRow.ErrorCode = null;
            await AssertState();
            // Two complete SignalR records in one WebSocket message must both execute.
            using (var coalescedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var coalescedRequest = Request();
                var coalescedIds = new[] { (++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture), (++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture) };
                var records = coalescedIds.Select(id => new JsonObject { ["type"] = 1, ["invocationId"] = id, ["target"] = "Exchange", ["arguments"] = new JsonArray(coalescedRequest.DeepClone()) }.ToJsonString()).ToArray();
                var bytes = Encoding.UTF8.GetBytes(string.Join("\u001e", records) + "\u001e");
                var coalescedBefore = DateTimeOffset.UtcNow;
                await replacement.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, coalescedTimeout.Token);
                var firstCompletion = await ReadCompletionOn(replacement, secondIncoming, coalescedIds[0], coalescedTimeout.Token);
                var secondCompletion = await ReadCompletionOn(replacement, secondIncoming, coalescedIds[1], coalescedTimeout.Token);
                var coalescedAfter = DateTimeOffset.UtcNow;
                ApplyHome(coalescedRequest, firstCompletion, coalescedBefore, coalescedAfter);
                ApplyHome(coalescedRequest, secondCompletion, coalescedBefore, coalescedAfter);
                Assert.That(firstCompletion["result"]!["commands"]!.AsArray(), Is.Empty);
                Assert.That(secondCompletion["result"]!["commands"]!.AsArray(), Is.Empty);
                await AssertState();
            }
            // One logical record split across two WebSocket fragments must execute once.
            using (var fragmentedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var fragmentedRequest = Request();
                var fragmentedId = (++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var record = new JsonObject { ["type"] = 1, ["invocationId"] = fragmentedId, ["target"] = "Exchange", ["arguments"] = new JsonArray(fragmentedRequest.DeepClone()) }.ToJsonString() + "\u001e";
                var bytes = Encoding.UTF8.GetBytes(record);
                var split = bytes.Length / 2;
                var fragmentedBefore = DateTimeOffset.UtcNow;
                await replacement.SendAsync(new ArraySegment<byte>(bytes, 0, split), WebSocketMessageType.Text, false, fragmentedTimeout.Token);
                await replacement.SendAsync(new ArraySegment<byte>(bytes, split, bytes.Length - split), WebSocketMessageType.Text, true, fragmentedTimeout.Token);
                var completion = await ReadCompletionOn(replacement, secondIncoming, fragmentedId, fragmentedTimeout.Token);
                var fragmentedAfter = DateTimeOffset.UtcNow;
                ApplyHome(fragmentedRequest, completion, fragmentedBefore, fragmentedAfter);
                Assert.That(completion["result"]!["commands"]!.AsArray(), Is.Empty);
                await AssertState();
            }
            using var secondClose = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await replacement.CloseAsync(WebSocketCloseStatus.NormalClosure, "", secondClose.Token);
            await Poll(x => x.ConnectionId == null); expectedHomes[homeId].ConnectionId = null; await AssertState();
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token);
            if (socket.CloseStatus.HasValue) { Assert.That(socket.CloseStatus, Is.EqualTo(WebSocketCloseStatus.NormalClosure)); Assert.That(socket.CloseStatusDescription, Is.Empty); }
            await Poll(x => x.ConnectionId == null); expectedHomes[homeId].ConnectionId = null; await AssertState();
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (socket.State == WebSocketState.Open) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
            else if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
        }
    }

    private static async Task Json(HttpResponseMessage response, object expected, HttpStatusCode status = HttpStatusCode.OK)
    {
        Assert.That(response.StatusCode, Is.EqualTo(status)); Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), JsonSerializer.SerializeToNode(expected, WebJson)), Is.True);
    }
    private async Task<DashboardDto> Dashboard(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(json.Select(pair => pair.Key), Is.EquivalentTo(new[] { "serverTime", "homes" }));
        foreach (var home in json["homes"]!.AsArray())
        {
            Assert.That(home!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "id", "name", "online", "lastSeenAt", "snapshotAt", "stale", "devices", "commands" }));
            foreach (var device in home["devices"]!.AsArray())
                Assert.That(device!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "id", "name", "model", "online", "capabilities", "power", "temperatureCelsius", "updatedAt" }));
            foreach (var command in home["commands"]!.AsArray())
                Assert.That(command!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "id", "homeId", "deviceId", "operation", "on", "createdAt", "expiresAt", "sentAt", "status", "completedAt", "errorCode" }));
        }
        var dto = json.Deserialize<DashboardDto>(WebJson)!;
        Assert.That(dto.ServerTime, Is.InRange(sentAt, receivedAt)); return dto;
    }
}



