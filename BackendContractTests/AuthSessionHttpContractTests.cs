using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConfigurationManager;
using Microsoft.AspNetCore.Builder;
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
using RedisClient;
using Repos;
using Services;

namespace BackendContractTests;

// Real TCP/Kestrel MVC actions and actual SQL/Redis repositories. This selected-controller
// host is NOT production Startup: auth/proxy/tracing policies and other controllers
// are excluded. Start uses real repositories/unlink issuance and a local recording
// notification adapter; no Firebase transport. Dedicated guarded deletion categories
// consume only explicitly authorized fresh fixture-owned grants and records.
// Every HTTP assertion below is identical for the reference host and explicit Rust URL.
[TestFixture, NonParallelizable, Category("AuthSessionHttp")]
public sealed partial class AuthSessionHttpContractTests
{
    private IWebHost? server;
    private HttpClient client = null!;
    private AppSetting settings = null!;
    private string connection = null!, run = null!;
    private RedisService redis = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE") != "AuthSessionHttp")
            Assert.Ignore("Explicit AuthSessionHttp phase required.");
        run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_RUN_ID") ?? "";
        Uri? pg = null, cache = null;
        if (!Regex.IsMatch(run, "\\A[A-Za-z0-9_-]{8,40}\\z")
            || !SafeUri(Environment.GetEnvironmentVariable("PASSI_CONTRACT_POSTGRES_URL"), "postgresql", 5432, out pg)
            || !SafeUri(Environment.GetEnvironmentVariable("PASSI_CONTRACT_REDIS_URL"), "redis", 6379, out cache)
            || pg!.AbsolutePath != "/passi_contract_" + run.Replace('-', '_')
            || pg.UserInfo.Split(':').Length != 2 || pg.UserInfo.Split(':').Any(string.IsNullOrEmpty)
            || cache!.UserInfo != "" || (cache.AbsolutePath != "/" && cache.AbsolutePath != "/0"))
            Assert.Ignore("Auth HTTP contracts require both dedicated guarded loopback stores and a unique contract database/run ID.");
        var credentials = pg!.UserInfo.Split(':');
        connection = new NpgsqlConnectionStringBuilder
        {
            Host = pg.Host, Port = pg.Port, Database = pg.AbsolutePath[1..],
            Username = Uri.UnescapeDataString(credentials[0]), Password = Uri.UnescapeDataString(credentials[1]),
            SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 30
        }.ConnectionString;
        settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppSetting:redis"] = cache!.Host, ["AppSetting:redisPort"] = cache.Port.ToString(),
            ["AppSetting:redisPassword"] = "", ["AppSetting:Timeout"] = "2",
            ["AppSetting:NotificationApiBaseUrl"] = "https://contract.example/passiapi/",
            ["AppSetting:DoNotSendMail"] = SignupCodeEnabled.ToString()
        }).Build()) { PrefferAppsettingFile = true };
        redis = new RedisService(settings);
        using (var db = Database())
            Assert.That(db.Database.GetPendingMigrations(), Is.Empty, "Runner must migrate this dedicated database first.");

        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            server = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddScoped(_ => Database());
                services.AddScoped<ISessionsRepository>(provider => new SessionsRepository(provider.GetRequiredService<PassiDbContext>(), settings, redis));
                services.AddScoped<IUserRepository>(provider => new UserRepository(provider.GetRequiredService<PassiDbContext>()));
                services.AddScoped<ICertificateRepository>(provider => new CertificateRepository(provider.GetRequiredService<PassiDbContext>()));
                services.AddScoped<ICertificatesService, CertificatesService>();
                services.AddScoped<ICertValidator, CertValidator>();
                services.AddScoped<passi_webapi.DeviceSecurity.IDeviceUnlinkService>(provider => new passi_webapi.DeviceSecurity.DeviceUnlinkService(redis, provider.GetRequiredService<IUserRepository>(), settings));
                services.AddSingleton<NotificationsService.IFirebaseService>(new ContractNotificationRecorder());
                services.AddControllers().ConfigureApplicationPartManager(parts =>
                {
                    parts.ApplicationParts.Clear();
                    parts.ApplicationParts.Add(new AssemblyPart(typeof(AuthController).Assembly));
                    parts.FeatureProviders.Add(new OnlyAuthController());
                }).AddControllersAsServices();
                services.AddScoped(provider => new AuthController(provider.GetRequiredService<ISessionsRepository>(), provider.GetRequiredService<IUserRepository>(), provider.GetRequiredService<NotificationsService.IFirebaseService>(), provider.GetRequiredService<passi_webapi.DeviceSecurity.IDeviceUnlinkService>()));
                services.AddScoped(provider => new CertificateController(provider.GetRequiredService<ICertificateRepository>(), provider.GetRequiredService<ICertificatesService>(), provider.GetRequiredService<ICertValidator>()));
                services.AddScoped(provider => new TokenController(provider.GetRequiredService<IUserRepository>()));
                services.AddScoped<IUserService>(provider => new UserService(provider.GetRequiredService<IUserRepository>(), new RandomGenerator(), DeleteCodeEmailRecorder.Enabled(run) ? new DeleteCodeEmailRecorder(connection, run, Path.Combine(NotificationDirectory(), "delete-emails")) : new ContractEmailRecorder()));
                services.AddScoped(provider => new SignUpController(provider.GetRequiredService<IUserRepository>(), provider.GetRequiredService<IUserService>(), provider.GetRequiredService<ICertValidator>(), settings));
            }).Configure(app => app.Map("/passiapi", branch =>
            {
                branch.UseRouting();
                branch.UseMiddleware<CorrelationIdMiddleware>();
                branch.UseMiddleware<passi_webapi.ErrorHandlerMiddleware>();
                branch.UseEndpoints(endpoints => endpoints.MapControllers());
            })).Build();
            await server.StartAsync();
            address = new Uri(server.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(15), DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        TestContext.Progress.WriteLine("Auth session HTTP contract target: " + address);
    }

    private static bool SafeUri(string? value, string scheme, int defaultPort, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == scheme
        && uri.Port > 0 && uri.Port != defaultPort && uri.Query == "" && uri.Fragment == ""
        && IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)
        && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    private PassiDbContext Database() => new(settings, new CurrentContext()) { _connectionString = connection };

    private SessionTempRecord Seed(SessionStatus? status, bool expired = false, string? error = "synthetic failure")
    {
        using var db = Database();
        var email = run + ":http-session:" + Guid.NewGuid().ToString("N");
        var user = new UserDb { Guid = Guid.NewGuid(), EmailHash = email };
        db.Users.Add(user);
        db.SaveChanges();
        var repository = new SessionsRepository(db, settings, redis);
        var session = repository.BeginSession(email, "contract-client", "synthetic-random", "Blue", "https://client.example", 42);
        session.Status = status;
        session.ErrorMessage = error;
        session.PublicCertThumbprint = email + ":cert";
        if (expired) session.ExpirationTime = DateTime.UtcNow.AddMinutes(-1);
        redis.Add(session.Guid.ToString(), session, TimeSpan.FromMinutes(2));
        var sql = db.Sessions.Single(row => row.Guid == session.Guid);
        sql.Status = status;
        sql.SignedHashNew = "synthetic-preserved-signature";
        sql.ExpirationTime = Instant.FromDateTimeUtc(session.ExpirationTime);
        db.SaveChanges();
        return session;
    }

    private async Task<HttpResponseMessage> Request(string path, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Add("X-Correlation-Id", "auth-session-contract");
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.GetValues("X-Correlation-Id"), Is.EqualTo(new[] { "auth-session-contract" }));
        return response;
    }

    [TestCase(null, false, "Waiting for response")]
    [TestCase(SessionStatus.Canceled, false, "User canceled")]
    [TestCase(SessionStatus.Canceled, true, "User canceled")]
    [TestCase(SessionStatus.Error, false, "synthetic failure")]
    [TestCase(SessionStatus.Error, true, "Request Expired")]
    [TestCase(SessionStatus.Confirmed, true, "Request Expired")]
    [TestCase(null, true, "Request Expired")]
    public async Task CheckStateErrors(SessionStatus? status, bool expired, string message)
    {
        var session = Seed(status, expired);
        using var response = await Request("/passiapi/api/Auth/check?sessionId=" + session.Guid);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain; charset=utf-8"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(message));
        Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(redis.Get<SessionTempRecord>(session.Guid.ToString())),
            Is.EqualTo(Newtonsoft.Json.JsonConvert.SerializeObject(session)), "Check must not mutate cache state.");
        using var db = Database();
        var sql = db.Sessions.AsNoTracking().Single(row => row.Guid == session.Guid);
        Assert.That(sql.Status, Is.EqualTo(status));
        Assert.That(sql.SignedHashNew, Is.EqualTo("synthetic-preserved-signature"));
    }

    [Test]
    public async Task CheckConfirmedReturnsExactDto()
    {
        var session = Seed(SessionStatus.Confirmed);
        using var response = await Request("/passiapi/api/Auth/check?sessionId=" + session.Guid);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "publicCertThumbprint", "username" }));
        Assert.That(body.RootElement.GetProperty("publicCertThumbprint").GetString(), Is.EqualTo(session.PublicCertThumbprint));
        Assert.That(body.RootElement.GetProperty("username").GetString(), Is.EqualTo(session.Email));
    }

    [Test]
    public async Task MissingCacheCheckFailsAndCancelIsEmptySuccess()
    {
        var id = Guid.NewGuid();
        using var check = await Request("/passiapi/api/Auth/check?sessionId=" + id);
        Assert.That(check.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await check.Content.ReadAsStringAsync(), Is.EqualTo("Session not found"));
        using var cancel = await Request("/passiapi/api/Auth/Cancel?sessionId=" + id);
        Assert.That(cancel.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(cancel.Content.Headers.ContentType, Is.Null);
        Assert.That(await cancel.Content.ReadAsStringAsync(), Is.Empty);
        using var db = Database();
        Assert.That(db.Sessions.Any(s => s.Guid == id), Is.False);
        Assert.That(redis.Get<SessionTempRecord>(id.ToString()), Is.Null);
    }

    [TestCase(null)]
    [TestCase(SessionStatus.Confirmed)]
    [TestCase(SessionStatus.Canceled)]
    public async Task CancelPersistsAndRepeatedCancelKeepsSqlAudit(SessionStatus? initial)
    {
        var session = Seed(initial);
        using var raw = new ServiceStack.Redis.RedisClient(settings["redis"], int.Parse(settings["redisPort"]));
        var key = typeof(SessionTempRecord).FullName + "." + session.Guid;
        Instant? previousModified = null;
        Instant creation;
        using (var before = Database())
        {
            creation = before.Sessions.AsNoTracking().Single(row => row.Guid == session.Guid).CreationTime;
            if (initial == SessionStatus.Canceled)
                previousModified = before.Sessions.AsNoTracking().Single(row => row.Guid == session.Guid).ModifiedTime;
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            raw.Custom("PEXPIRE", key, 1000);
            using var response = await Request("/passiapi/api/Auth/Cancel?SessionId=" + session.Guid);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
            using var db = Database();
            var sql = db.Sessions.AsNoTracking().Single(row => row.Guid == session.Guid);
            Assert.That(sql.Status, Is.EqualTo(SessionStatus.Canceled));
            Assert.That(sql.SignedHashNew, Is.EqualTo("synthetic-preserved-signature"));
            Assert.That(sql.UserId, Is.EqualTo(session.UserId));
            Assert.That(sql.CreationTime, Is.EqualTo(creation));
            Assert.That(sql.ModifiedById, Is.Null);
            Assert.That(Math.Abs((sql.ExpirationTime - Instant.FromDateTimeUtc(session.ExpirationTime)).TotalNanoseconds), Is.LessThan(1000));
            if (previousModified.HasValue) Assert.That(sql.ModifiedTime, Is.EqualTo(previousModified.Value));
            previousModified = sql.ModifiedTime;
            var cached = redis.Get<SessionTempRecord>(session.Guid.ToString());
            Assert.That(cached.Status, Is.EqualTo(SessionStatus.Canceled));
            Assert.That(cached.PublicCertThumbprint, Is.EqualTo(session.PublicCertThumbprint));
            Assert.That(cached.ExpirationTime, Is.EqualTo(session.ExpirationTime));
            session.Status = SessionStatus.Canceled;
            Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(cached), Is.EqualTo(Newtonsoft.Json.JsonConvert.SerializeObject(session)));
            Assert.That(long.Parse(raw.Custom("PTTL", key).Text), Is.InRange(110000L, 120000L));
        }
    }

    [TestCase("check")]
    [TestCase("Cancel")]
    public async Task InvalidGuidUsesAutomaticProblemDetails(string action)
    {
        using var response = await Request("/passiapi/api/Auth/" + action + "?sessionId=not-a-guid");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
        Assert.That(body.RootElement.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
        // Kestrel's RequestIdentifier and distributed Activity IDs have different formats.
        // This is a volatile request identifier, not a byte-for-byte response field.
        var trace = body.RootElement.GetProperty("traceId").GetString();
        Assert.That(trace, Is.Not.Null.And.Not.Empty);
        Assert.That(trace, Does.Not.Match("\\s"));
        using var repeat = await Request("/passiapi/api/Auth/" + action + "?sessionId=not-a-guid");
        using var repeatedBody = JsonDocument.Parse(await repeat.Content.ReadAsStringAsync());
        Assert.That(repeatedBody.RootElement.GetProperty("traceId").GetString(), Is.Not.EqualTo(trace));
        Assert.That(body.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(400));
        Assert.That(body.RootElement.GetProperty("title").GetString(), Is.EqualTo("One or more validation errors occurred."));
        var errors = body.RootElement.GetProperty("errors").EnumerateObject().ToArray();
        Assert.That(errors.Length, Is.EqualTo(1));
        Assert.That(errors[0].Name, Is.EqualTo(action == "Cancel" ? "SessionId" : "sessionId"));
        Assert.That(errors[0].Value.GetArrayLength(), Is.EqualTo(1));
        Assert.That(errors[0].Value[0].GetString(), Is.EqualTo("The value 'not-a-guid' is not valid."));
    }

    [Test]
    public async Task ErrorWithNullMessageIsEmptyBadRequest()
    {
        var session = Seed(SessionStatus.Error, error: null);
        using var response = await Request("/passiapi/api/Auth/check?sessionId=" + session.Guid);
        var text = await response.Content.ReadAsStringAsync();
        TestContext.Progress.WriteLine("Null-error observed: " + (int)response.StatusCode + " " + response.Content.Headers.ContentType + " " + text);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(text, Is.Empty);
    }

    [TestCase("check", "", 400, "Session not found")]
    [TestCase("Cancel", "", 200, "")]
    [TestCase("check", "?sessionId=00000000-0000-0000-0000-000000000000", 400, "Session not found")]
    [TestCase("Cancel", "?sessionId=00000000-0000-0000-0000-000000000000", 200, "")]
    public async Task MissingAndZeroGuidBindDefault(string action, string query, int code, string expected)
    {
        using var response = await Request("/passiapi/api/Auth/" + action + query);
        Assert.That((int)response.StatusCode, Is.EqualTo(code));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(expected));
    }

    [TestCase("check")]
    [TestCase("Cancel")]
    public async Task EmptyGuidValueIsBindingError(string action)
    {
        using var response = await Request("/passiapi/api/Auth/" + action + "?sessionId=");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var errors = body.RootElement.GetProperty("errors");
        Assert.That(errors.EnumerateObject().Count(), Is.EqualTo(1));
        Assert.That(errors.GetProperty(action == "Cancel" ? "SessionId" : "sessionId")[0].GetString(), Is.EqualTo("The value '' is invalid."));
    }

    [TestCase("check", "POST")]
    [TestCase("Cancel", "DELETE")]
    [TestCase("check", "HEAD")]
    [TestCase("Cancel", "HEAD")]
    public async Task WrongMethodIs405WithAllowGet(string action, string method)
    {
        using var response = await Request("/passiapi/api/Auth/" + action, new HttpMethod(method));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "GET" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase("/PASSIAPI/API/AUTH/CHECK/")]
    [TestCase("/passiapi/api/Auth/%63heck")]
    public async Task CaseTrailingSlashEncodedSegmentAndQueryBinding(string path)
    {
        var session = Seed(null);
        using var response = await Request(path + "?SESSIONID=" + session.Guid + "&unrelated=ignored");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Waiting for response"));
    }

    [TestCase("N")]
    [TestCase("B")]
    [TestCase("P")]
    [TestCase("X")]
    [TestCase("D")]
    public async Task GuidFormatsAndSurroundingWhitespaceAreAccepted(string format)
    {
        var session = Seed(null);
        var value = Uri.EscapeDataString(" " + session.Guid.ToString(format) + " ");
        using var response = await Request("/passiapi/api/Auth/check?sessionId=" + value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Waiting for response"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DuplicateGuidUsesFirstQueryValue(bool validFirst)
    {
        var session = Seed(null);
        var values = validFirst ? session.Guid + "&sessionId=bad" : "bad&sessionId=" + session.Guid;
        using var response = await Request("/passiapi/api/Auth/check?sessionId=" + values);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        if (validFirst) Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Waiting for response"));
        else
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.That(body.RootElement.GetProperty("errors").GetProperty("sessionId")[0].GetString(), Is.EqualTo("The value 'bad," + session.Guid + "' is not valid."));
        }
    }

    [TestCase("application/json", true)]
    [TestCase("application/json;q=1", true)]
    [TestCase("application/json; charset=utf-8", false)]
    [TestCase("text/plain;q=0.2, application/json;q=0.9", true)]
    [TestCase("application/json;q=0.2, text/plain;q=0.9", false)]
    [TestCase("application/*", true)]
    [TestCase("*/*", false)]
    public async Task ErrorStringHonorsAccept(string accept, bool json)
    {
        var session = Seed(null);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/Auth/check?sessionId=" + session.Guid);
        request.Headers.Add("Accept", accept);
        request.Headers.Add("X-Correlation-Id", "auth-session-contract");
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(json ? "application/json; charset=utf-8" : "text/plain; charset=utf-8"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(json ? "\"Waiting for response\"" : "Waiting for response"));
        Assert.That(response.Headers.GetValues("X-Correlation-Id"), Is.EqualTo(new[] { "auth-session-contract" }));
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task EmptyFirstDuplicateGuidUsesInvalidMessage(string first)
    {
        var session = Seed(null);
        using var response = await Request("/passiapi/api/Auth/check?sessionId=" + Uri.EscapeDataString(first) + "&sessionId=" + session.Guid);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var attempted = first.Length == 0 ? session.Guid.ToString() : first + "," + session.Guid;
        Assert.That(body.RootElement.GetProperty("errors").GetProperty("sessionId")[0].GetString(), Is.EqualTo("The value '" + attempted + "' is invalid."));
    }

    [TestCaseSource(typeof(PublicHttpContractTests), nameof(PublicHttpContractTests.AcceptMatrix))]
    public async Task ConfirmedDtoAcceptMatrix(PublicHttpContractTests.AcceptCase c) => await CheckAcceptMatrix(c, true);

    [TestCaseSource(typeof(PublicHttpContractTests), nameof(PublicHttpContractTests.AcceptMatrix))]
    public async Task ErrorStringAcceptMatrix(PublicHttpContractTests.AcceptCase c) => await CheckAcceptMatrix(c, false);

    [TestCase(true)]
    [TestCase(false)]
    public async Task CheckCharsetUtf16(bool confirmed) => await CheckAcceptMatrix(new PublicHttpContractTests.AcceptCase(
        "accept-charset-utf16", ["*/*"], "application/json; charset=utf-16", "text/plain; charset=utf-16"), confirmed, "utf-16");

    private async Task CheckAcceptMatrix(PublicHttpContractTests.AcceptCase c, bool confirmed, string? charset = null)
    {
        var session = Seed(confirmed ? SessionStatus.Confirmed : null);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/passiapi/api/Auth/check?sessionId=" + session.Guid);
        request.Headers.TryAddWithoutValidation("Accept", c.Values);
        if (charset != null) request.Headers.Add("Accept-Charset", charset);
        request.Headers.Add("X-Correlation-Id", "negotiation-contract");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(confirmed ? HttpStatusCode.OK : HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(confirmed ? c.ObjectType : c.ErrorType), c.Name);
        if (confirmed)
        {
            using var json = JsonDocument.Parse(body);
            Assert.That(json.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "publicCertThumbprint", "username" }));
            Assert.That(json.RootElement.GetProperty("publicCertThumbprint").GetString(), Is.EqualTo(session.PublicCertThumbprint));
            Assert.That(json.RootElement.GetProperty("username").GetString(), Is.EqualTo(session.Email));
        }
        else Assert.That(body, Is.EqualTo(c.ErrorType.StartsWith("text/plain") ? "Waiting for response" : "\"Waiting for response\""));
        PublicHttpContractTests.AssertCorrelation(response, "echo", "negotiation-contract");
        await PublicHttpContractTests.AssertBodyEncoding(response, body, charset ?? "utf-8");
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client?.Dispose();
        if (server != null) { await server.StopAsync(); server.Dispose(); }
    }

    private sealed class OnlyAuthController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(c => c.AsType() != typeof(AuthController) && c.AsType() != typeof(CertificateController) && c.AsType() != typeof(TokenController) && c.AsType() != typeof(SignUpController)).ToArray())
                feature.Controllers.Remove(controller);
        }
    }
}


