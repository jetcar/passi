using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConfigurationManager;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using OpenIDC.Controllers;
using OpenIDC.Data;
using OpenIDC.Models;
using OpenIDC.Services;
using RedisClient;
using Services;

namespace BackendContractTests;

// Requires explicit permission to consume only this fixture's synthetic records.
// The real controller atomically deletes a code during exchange, even on many
// failures. Never include this category in an automatic regression run.
[TestFixture, NonParallelizable, Category("OidcTokenExchangeHttp")]
public sealed partial class OidcTokenExchangeHttpContractTests
{
    private IHost? host;
    private HttpClient http = null!;
    private RSA rsa = null!;
    private ServiceStack.Redis.RedisClient redis = null!;
    private RedisService storage = null!;
    private ClientStore clients = null!;
    private AuthorizationCodeStore codes = null!;
    private RefreshTokenStore refreshStore = null!;
    private string issuer = null!, kid = null!, publicId = null!, privateId = null!;
    private const string Secret = "synthetic-client-secret";
    private const string Verifier = "synthetic-verifier-with-at-least-forty-three-characters";
    private const string Redirect = "https://client.example/token-callback";
    private const string Subject = "synthetic-token-owner";
    private readonly Dictionary<string, string> ownedCodes = new();
    private readonly HashSet<string> expectedConsumed = new(), verifiedRefresh = new();
    private Dictionary<string, string> baseline = new();
    private bool initialized;
    internal bool RegisteredClients { get; set; }
    internal bool DeferSigningKeyDisposal { get; set; }
    internal void DisposeSigningKey() => rsa?.Dispose();
    private ServiceProvider? repositoryServices;
    private AppSetting? databaseSettings;
    private string? sqlBaseline;
    private static Dictionary<string, string> Claims() => new()
    { ["email"] = "synthetic@example.invalid", ["name"] = "Synthetic Owner", ["preferred_username"] = "synthetic", ["Thumbprint"] = "synthetic-thumb", ["sessionId"] = "synthetic-session" };

    [OneTimeSetUp]
    public async Task Start()
    {
        // This MUST remain the first operation: missing permission skips before
        // files, sockets, keys, hosts, Redis connections, or synthetic data writes.
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION") != "fixture-owned-only")
            Assert.Ignore("Explicit user permission to consume only newly fixture-owned synthetic codes is required.");
        var run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_TOKEN_RUN_ID")!;
        Assert.That(run, Does.Match("^[a-f0-9]{32}$"));
        var endpoint = new Uri(Environment.GetEnvironmentVariable("PASSI_CONTRACT_TOKEN_REDIS_URL")!);
        Assert.That(endpoint.Scheme, Is.EqualTo("redis")); Assert.That(endpoint.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(endpoint.Port, Is.GreaterThan(1024).And.Not.EqualTo(6379)); Assert.That(endpoint.AbsolutePath, Is.EqualTo("/0"));
        Assert.That(endpoint.UserInfo, Does.Match("^[a-f0-9]{32}$")); Assert.That(endpoint.Query + endpoint.Fragment, Is.Empty);
        using var config = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG")!));
        issuer = config.RootElement.GetProperty("issuer").GetString()!; var authority = new Uri(issuer);
        Assert.That(authority.Scheme, Is.EqualTo("http")); Assert.That(authority.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(authority.Port, Is.GreaterThan(1024)); Assert.That(authority.AbsolutePath, Is.EqualTo("/openidc"));
        Assert.That(authority.UserInfo + authority.Query + authority.Fragment, Is.Empty);
        kid = config.RootElement.GetProperty("keyId").GetString()!;
        rsa = RSA.Create(); rsa.ImportFromPem(config.RootElement.GetProperty("privateKeyPem").GetString());
        var values = new Dictionary<string, string?>
        { ["AppSetting:redis"] = endpoint.Host, ["AppSetting:redisPort"] = endpoint.Port.ToString(), ["AppSetting:redisPassword"] = endpoint.UserInfo,
          ["AppSetting:IdentityUrlBase"] = issuer[..^8] };
        if (RegisteredClients)
        {
            var identityRun = Environment.GetEnvironmentVariable("PASSI_CONTRACT_IDENTITY_RUN_ID");
            Assert.That(identityRun, Does.Match("^[a-f0-9]{32}$"));
            var pg = new Uri(Environment.GetEnvironmentVariable("PASSI_OIDC_POSTGRES_URL")!);
            Assert.That(pg.Scheme, Is.EqualTo("postgresql")); Assert.That(pg.Host, Is.EqualTo("127.0.0.1"));
            Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
            Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_identity_contract_" + identityRun)); Assert.That(pg.Query + pg.Fragment, Is.Empty);
            var credentials = pg.UserInfo.Split(':'); Assert.That(credentials, Has.Length.EqualTo(2));
            Assert.That(credentials[0], Is.EqualTo("passi_contract")); Assert.That(credentials[1], Does.Match("^[a-f0-9]{32}$"));
            values["AppSetting:DbHost"] = pg.Host; values["AppSetting:DbPort"] = pg.Port.ToString(); values["AppSetting:IdentityDbName"] = pg.AbsolutePath[1..];
            values["AppSetting:DbUser"] = credentials[0]; values["AppSetting:DbPassword"] = credentials[1]; values["AppSetting:DbSslMode"] = "Disable";
        }
        var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(values).Build()) { PrefferAppsettingFile = true };
        storage = new RedisService(settings);
        if (RegisteredClients)
        {
            databaseSettings = settings;
            using var db = new OpenIdcDbContext(settings);
            await db.Database.MigrateAsync(); Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
            Assert.That((await db.Database.GetAppliedMigrationsAsync()).Any(m => m.EndsWith("AddRegisteredClients")), Is.True);
            repositoryServices = new ServiceCollection().AddScoped(_ => new OpenIdcDbContext(settings))
                .AddSingleton<IRegisteredClientRepository, RegisteredClientRepository>().BuildServiceProvider();
        }
        clients = new ClientStore(storage, repositoryServices?.GetRequiredService<IRegisteredClientRepository>());
        codes = new AuthorizationCodeStore(storage);
        var refresh = refreshStore = new RefreshTokenStore(storage);
        var tokens = new TokenService(settings, new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = kid }, SecurityAlgorithms.RsaSha256));
        redis = new ServiceStack.Redis.RedisClient(endpoint.Host, endpoint.Port, endpoint.UserInfo);
        // Both targets share retained Redis; each fixture invocation owns fresh
        // clients while the per-case snapshots preserve prior invocation rows.
        var fixtureId = run[..8] + "-" + Guid.NewGuid().ToString("N");
        publicId = fixtureId + "-public"; privateId = fixtureId + "-private";
        // Check both before either write; a reused run must never overwrite data.
        Assert.That(redis.GetValue("OpenIDC.Models.OidcClient.oidc:client:" + publicId), Is.Null);
        Assert.That(redis.GetValue("OpenIDC.Models.OidcClient.oidc:client:" + privateId), Is.Null);
        if (RegisteredClients)
        {
            using var db = new OpenIdcDbContext(settings);
            Assert.That(await db.RegisteredClients.AnyAsync(c => c.ClientId == publicId || c.ClientId == privateId), Is.False);
            foreach (var web in new[] { false, true }) db.RegisteredClients.Add(new RegisteredClient
            { Id = Guid.NewGuid(), ClientId = web ? privateId : publicId, ClientType = web ? "web" : "app", ClientSecretHash = web ? ClientSecretHasher.Hash(Secret) : null,
                DisplayName = "Synthetic registered client", OwnerSubject = fixtureId, RedirectUris = [Redirect], CreatedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }
        else
        {
            await clients.CreateClientAsync(new OidcClient { ClientId = publicId, IsPublicClient = true, RedirectUris = [Redirect] });
            await clients.CreateClientAsync(new OidcClient { ClientId = privateId, RequireClientSecret = true, ClientSecretHash = ClientSecretHasher.Hash(Secret), RedirectUris = [Redirect] });
        }
        Uri target;
        var external = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if (string.IsNullOrEmpty(external))
        {
            host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(TokenController).Assembly)); parts.FeatureProviders.Add(new OnlyToken()); }).AddControllersAsServices();
                services.AddScoped(provider => new TokenController(clients, codes, tokens, refresh, provider.GetRequiredService<ILogger<TokenController>>()));
            }).Configure(app => app.Map("/openidc", branch =>
            { branch.UseMiddleware<CorrelationIdMiddleware>(); branch.UseRouting(); branch.UseEndpoints(endpoints => endpoints.MapControllers()); }))).Build();
            await host.StartAsync(); target = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else target = PublicHttpContractTests.ValidateBaseUrl(external);
        http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = target, Timeout = TimeSpan.FromSeconds(15) };
        initialized = true;
    }

    private sealed class OnlyToken : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var controller in feature.Controllers.Where(c => c != typeof(TokenController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(controller); }
    }

    [OneTimeTearDown]
    public async Task Stop()
    { http?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } redis?.Dispose(); if (!DeferSigningKeyDisposal) rsa?.Dispose(); repositoryServices?.Dispose(); }

    [SetUp]
    public void BeginCase()
    { ownedCodes.Clear(); expectedConsumed.Clear(); verifiedRefresh.Clear(); baseline = Snapshot(); sqlBaseline = RegisteredClients ? SqlSnapshot() : null; }

    private string SqlSnapshot()
    {
        using var db = new OpenIdcDbContext(databaseSettings!);
        return JsonSerializer.Serialize(db.RegisteredClients.AsNoTracking().OrderBy(c => c.Id).ToArray());
    }

    private Dictionary<string, string> Snapshot()
    {
        var keys = redis.GetAllKeys().OrderBy(k => k).ToArray();
        if (keys.Length == 0) return new();
        // Raw MGET preserves the same stored bytes as GetValue, without one
        // command per retained key. Do not use typed Get<string> (JSON decoding)
        // or GetValues (which omits nulls and can lose positional alignment).
        var values = redis.MGet(keys);
        Assert.That(values, Has.Length.EqualTo(keys.Length));
        return keys.Select((key, index) => new KeyValuePair<string, string>(key,
            values[index] == null ? null! : Encoding.UTF8.GetString(values[index]))).ToDictionary();
    }
    private static string CodeKey(string code) => "OpenIDC.Models.AuthorizationCode.oidc:authcode:" + code;

    [TearDown]
    public void AssertOnlyAuthorizedOwnedChanges()
    {
        if (!initialized) return;
        var expected = baseline.Concat(ownedCodes.Where(pair => !expectedConsumed.Contains(pair.Key))).ToDictionary(p => p.Key, p => p.Value);
        Assert.That(Snapshot().Where(pair => !verifiedRefresh.Contains(pair.Key)).ToDictionary(p => p.Key, p => p.Value), Is.EqualTo(expected));
        if (RegisteredClients) Assert.That(SqlSnapshot(), Is.EqualTo(sqlBaseline), "Client lookup must preserve every persisted column and audit timestamp.");
    }

    private async Task<string> SeedCode(bool confidential = false, string? method = "S256", string[]? scopes = null, bool expired = false, string verifier = Verifier)
    {
        var value = new AuthorizationCode { ClientId = confidential ? privateId : publicId, Subject = Subject, RedirectUri = Redirect,
            Scopes = scopes?.ToList() ?? ["openid", "profile", "email"], Claims = Claims(), Nonce = "synthetic-nonce", CodeChallengeMethod = method,
            CodeChallenge = method == null ? null : method == "plain" ? verifier : Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) };
        var code = await codes.CreateAuthorizationCodeAsync(value);
        if (expired) { value.ExpiresAt = DateTime.UtcNow.AddMinutes(-1); storage.Add("oidc:authcode:" + code, value, TimeSpan.FromMinutes(5)); }
        var key = CodeKey(code); Assert.That(baseline.ContainsKey(key), Is.False);
        ownedCodes.Add(key, redis.GetValue(key)); return code;
    }

    private Dictionary<string, string> Form(string code, bool confidential = false) => new()
    { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = confidential ? privateId : publicId,
      ["redirect_uri"] = Redirect, ["code_verifier"] = Verifier };

    private async Task<HttpResponseMessage> Exchange(Dictionary<string, string> form, string? authorization = null)
    {
        // The helper refuses arbitrary/preexisting code identifiers. Even negative
        // cases can target only codes minted and tracked by this exact test.
        var isRefresh = form.GetValueOrDefault("grant_type")?.Trim() == "refresh_token";
        Assert.That(form.TryGetValue(isRefresh ? "refresh_token" : "code", out var code) && ownedCodes.ContainsKey(isRefresh ? RefreshKey(code!) : CodeKey(code!)), Is.True);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openidc/connect/token") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Correlation-Id", "token-contract");
        if (authorization != null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        var response = await http.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "token-contract"); return response;
    }

    private void AssertConsumed(string code)
    { var key = CodeKey(code); Assert.That(ownedCodes.ContainsKey(key), Is.True); Assert.That(redis.GetValue(key), Is.Null); expectedConsumed.Add(key); }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string error, string? description = null)
    {
        Assert.That(response.StatusCode, Is.EqualTo(status)); Assert.That(response.Headers.Contains("WWW-Authenticate"), Is.False);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(description == null ? new[] { "error" } : new[] { "error", "error_description" }));
        Assert.That(body.RootElement.GetProperty("error").GetString(), Is.EqualTo(error));
        if (description != null) Assert.That(body.RootElement.GetProperty("error_description").GetString(), Is.EqualTo(description));
    }

    private JsonDocument VerifyJwt(string token, string clientId, DateTimeOffset before, DateTimeOffset after, bool id, string[] scopes, bool refreshed = false)
    {
        var pieces = token.Split('.'); Assert.That(pieces, Has.Length.EqualTo(3));
        using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(pieces[0]));
        Assert.That(header.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "alg", "typ", "kid" }));
        Assert.That(header.RootElement.GetProperty("alg").GetString(), Is.EqualTo("RS256"));
        Assert.That(header.RootElement.GetProperty("typ").GetString(), Is.EqualTo("JWT")); Assert.That(header.RootElement.GetProperty("kid").GetString(), Is.EqualTo(kid));
        Assert.That(rsa.VerifyData(Encoding.ASCII.GetBytes(pieces[0] + "." + pieces[1]), Base64UrlEncoder.DecodeBytes(pieces[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(pieces[1])); var value = payload.RootElement;
        var expected = new List<string> { "sub", "jti", "nbf", "exp", "iat", "iss", "aud", "Thumbprint", "sessionId" };
        expected.AddRange(id ? refreshed ? ["azp"] : ["azp", "nonce"] : ["client_id", "scope"]);
        if (!id || scopes.Contains("email")) expected.Add("email");
        if (!id || scopes.Contains("profile")) expected.AddRange(["name", "preferred_username"]);
        Assert.That(value.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(expected));
        Assert.That(value.GetProperty("sub").GetString(), Is.EqualTo(Subject)); Assert.That(value.GetProperty("iss").GetString(), Is.EqualTo(issuer));
        // TokenService supplies aud both as an explicit ID claim and descriptor
        // audience; the real handler preserves both entries in the ID token.
        if (id) Assert.That(value.GetProperty("aud").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { clientId, clientId }));
        else Assert.That(value.GetProperty("aud").GetString(), Is.EqualTo(clientId));
        Assert.That(Guid.TryParseExact(value.GetProperty("jti").GetString(), "D", out _), Is.True);
        foreach (var name in new[] { "iat", "nbf" }) Assert.That(value.GetProperty(name).GetInt64(), Is.InRange(before.ToUnixTimeSeconds(), after.ToUnixTimeSeconds()));
        Assert.That(value.GetProperty("exp").GetInt64(), Is.InRange(before.AddHours(1).ToUnixTimeSeconds(), after.AddHours(1).ToUnixTimeSeconds()));
        foreach (var claim in Claims()) if (expected.Contains(claim.Key)) Assert.That(value.GetProperty(claim.Key).GetString(), Is.EqualTo(claim.Value));
        if (id) { Assert.That(value.GetProperty("azp").GetString(), Is.EqualTo(clientId)); if (!refreshed) Assert.That(value.GetProperty("nonce").GetString(), Is.EqualTo("synthetic-nonce")); }
        else { Assert.That(value.GetProperty("client_id").GetString(), Is.EqualTo(clientId)); Assert.That(value.GetProperty("scope").GetString(), Is.EqualTo(string.Join(" ", scopes))); }
        return payload;
    }

    private async Task AssertSuccess(HttpResponseMessage response, string code, DateTimeOffset before, DateTimeOffset after, bool confidential = false, string[]? scopes = null, bool refreshed = false)
    {
        scopes ??= ["openid", "profile", "email"];
        var clientId = confidential ? privateId : publicId;
        var text = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        using var body = JsonDocument.Parse(text); var dto = body.RootElement;
        Assert.That(dto.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "access_token", "token_type", "expires_in", "id_token", "refresh_token" }));
        Assert.That(dto.GetProperty("token_type").GetString(), Is.EqualTo("Bearer")); Assert.That(dto.GetProperty("expires_in").GetInt32(), Is.EqualTo(3600));
        using var access = VerifyJwt(dto.GetProperty("access_token").GetString()!, clientId, before, after, false, scopes, refreshed);
        using var id = VerifyJwt(dto.GetProperty("id_token").GetString()!, clientId, before, after, true, scopes, refreshed);
        Assert.That(access.RootElement.GetProperty("jti").GetString(), Is.Not.EqualTo(id.RootElement.GetProperty("jti").GetString()));
        var refresh = dto.GetProperty("refresh_token").GetString()!; Assert.That(refresh, Does.Match("^[a-f0-9]{32}$"));
        var key = "OpenIDC.Models.RefreshToken.oidc:refresh:" + refresh; Assert.That(baseline.ContainsKey(key), Is.False);
        using var outer = JsonDocument.Parse(redis.GetValue(key)); Assert.That(outer.RootElement.ValueKind, Is.EqualTo(JsonValueKind.String));
        using var stored = JsonDocument.Parse(outer.RootElement.GetString()!); var record = stored.RootElement;
        Assert.That(record.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Token", "ClientId", "Subject", "Scopes", "ExpiresAt", "Claims" }));
        Assert.That(record.GetProperty("Token").GetString(), Is.EqualTo(refresh)); Assert.That(record.GetProperty("ClientId").GetString(), Is.EqualTo(clientId));
        Assert.That(record.GetProperty("Subject").GetString(), Is.EqualTo(Subject));
        Assert.That(record.GetProperty("Scopes").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(scopes));
        Assert.That(record.GetProperty("Claims").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()), Is.EqualTo(Claims()));
        Assert.That(record.GetProperty("ExpiresAt").GetDateTimeOffset(), Is.InRange(before.AddDays(30), after.AddDays(30)));
        Assert.That(redis.GetTimeToLive(key)?.TotalSeconds, Is.InRange(2_591_940, 2_592_001));
        verifiedRefresh.Add(key);
        if (refreshed) { Assert.That(refresh, Is.Not.EqualTo(code)); AssertRefreshConsumed(code); }
        else AssertConsumed(code);
    }

    [TestCase("S256", false, false)][TestCase("plain", false, false)][TestCase(null, true, false)][TestCase("S256", true, true)]
    public async Task CodeExchangeUsesRealSigningAndCreatesRefreshRecord(string? method, bool confidential, bool minimalScopes)
    {
        var scopes = minimalScopes ? new[] { "openid" } : new[] { "openid", "profile", "email" };
        var code = await SeedCode(confidential, method, scopes); var form = Form(code, confidential);
        if (confidential) form["client_secret"] = Secret;
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form); var after = DateTimeOffset.UtcNow;
        await AssertSuccess(response, code, before, after, confidential, scopes);
    }

    [TestCase("unknown-client")][TestCase("unsupported-grant")]
    public async Task EarlyValidationPreservesOwnedCode(string variant)
    {
        var code = await SeedCode(); var form = Form(code);
        if (variant == "unknown-client") form["client_id"] = publicId + "-unknown"; else form["grant_type"] = "other";
        using var response = await Exchange(form);
        await AssertError(response, variant == "unknown-client" ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest,
            variant == "unknown-client" ? "invalid_client" : "unsupported_grant_type");
        Assert.That(redis.GetValue(CodeKey(code)), Is.EqualTo(ownedCodes[CodeKey(code)]));
    }

    [TestCase("bad-secret")][TestCase("missing-secret")][TestCase("redirect")][TestCase("client-mismatch")]
    [TestCase("missing-verifier")][TestCase("wrong-verifier")][TestCase("unknown-method")][TestCase("no-auth-method")][TestCase("expired")]
    public async Task FailureAfterConsumeCannotReuseCode(string variant)
    {
        var confidential = variant is "bad-secret" or "missing-secret";
        var code = await SeedCode(confidential, variant == "no-auth-method" ? null : variant == "unknown-method" ? "unsupported" : "S256", expired: variant == "expired");
        var form = Form(code, confidential);
        if (variant == "bad-secret") form["client_secret"] = "wrong";
        if (variant == "redirect") form["redirect_uri"] = Redirect + "/different";
        if (variant == "client-mismatch") { form["client_id"] = privateId; form["client_secret"] = Secret; }
        if (variant == "missing-verifier") form.Remove("code_verifier");
        if (variant == "wrong-verifier") form["code_verifier"] = "wrong";
        using var response = await Exchange(form);
        var description = variant switch
        {
            "redirect" => "Redirect URI mismatch", "client-mismatch" => "Client ID mismatch",
            "missing-verifier" => "Code verifier required for PKCE", "wrong-verifier" or "unknown-method" => "Invalid code verifier",
            "no-auth-method" => "Authentication required: provide either PKCE or client secret", "expired" => "Invalid or expired authorization code", _ => null
        };
        await AssertError(response, confidential ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest,
            confidential ? "invalid_client" : variant is "missing-verifier" or "no-auth-method" ? "invalid_request" : "invalid_grant", description);
        AssertConsumed(code);
        using var replay = await Exchange(form);
        await AssertError(replay, HttpStatusCode.BadRequest, "invalid_grant", "Invalid or expired authorization code");
    }

    [TestCase(true)][TestCase(false)]
    public async Task BasicCredentialsFillMissingFormValuesOnly(bool missingForm)
    {
        var code = await SeedCode(true); var form = Form(code, true);
        if (missingForm) form.Remove("client_id"); else form["client_secret"] = Secret;
        var credentials = missingForm ? privateId + ":" + Secret : "unrelated:wrong";
        var before = DateTimeOffset.UtcNow; using var response = await Exchange(form, "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials))); var after = DateTimeOffset.UtcNow;
        await AssertSuccess(response, code, before, after, true);
    }

    [TestCase(false)][TestCase(true)]
    public async Task ReplayedOrConcurrentCodeHasExactlyOneWinner(bool concurrent)
    {
        var code = await SeedCode(); var before = DateTimeOffset.UtcNow;
        var responses = concurrent ? await Task.WhenAll(Exchange(Form(code)), Exchange(Form(code))) : new[] { await Exchange(Form(code)), await Exchange(Form(code)) };
        var after = DateTimeOffset.UtcNow;
        try
        {
            Assert.That(responses.Count(r => r.StatusCode == HttpStatusCode.OK), Is.EqualTo(1));
            await AssertSuccess(responses.Single(r => r.StatusCode == HttpStatusCode.OK), code, before, after);
            await AssertError(responses.Single(r => r.StatusCode != HttpStatusCode.OK), HttpStatusCode.BadRequest, "invalid_grant", "Invalid or expired authorization code");
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }
}
