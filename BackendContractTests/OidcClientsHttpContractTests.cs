using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using OpenIDC.Controllers;
using OpenIDC.Data;
using OpenIDC.Models;
using OpenIDC.Services;
using Services;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("OidcClientsHttp")]
public sealed partial class OidcClientsHttpContractTests
{
    private IWebHost? host;
    private HttpClient client = null!;
    private RSA rsa = null!;
    private AppSetting settings = null!;
    private string issuer = null!, kid = null!;
    private string[] allowed = [];
    private string Caller => allowed.FirstOrDefault() ?? "SampleApp";
    private bool CallerAllowed => allowed.Contains(Caller, StringComparer.Ordinal);
    private OpenIdcDbContext Database() => new(settings);

    [OneTimeSetUp]
    public async Task Start()
    {
        var fixturePath = Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG");
        var run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_IDENTITY_RUN_ID");
        if (string.IsNullOrEmpty(fixturePath) || string.IsNullOrEmpty(run)) Assert.Ignore("Explicit isolated Identity contract required.");
        Assert.That(run, Does.Match("^[a-f0-9]{32}$"));
        var pg = new Uri(Environment.GetEnvironmentVariable("PASSI_OIDC_POSTGRES_URL")!);
        Assert.That(pg.Scheme, Is.EqualTo("postgresql")); Assert.That(pg.Host, Is.EqualTo("127.0.0.1")); Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
        Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_identity_contract_" + run)); Assert.That(pg.Query + pg.Fragment, Is.Empty);
        var credentials = pg.UserInfo.Split(':'); Assert.That(credentials, Has.Length.EqualTo(2));
        using var fixture = JsonDocument.Parse(File.ReadAllText(fixturePath!));
        issuer = fixture.RootElement.GetProperty("issuer").GetString()!; kid = fixture.RootElement.GetProperty("keyId").GetString()!;
        Assert.That(new Uri(issuer).Host, Is.EqualTo("127.0.0.1"));
        rsa = RSA.Create(); rsa.ImportFromPem(fixture.RootElement.GetProperty("privateKeyPem").GetString());
        var policy = Environment.GetEnvironmentVariable("PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS");
        allowed = (string.IsNullOrWhiteSpace(policy) ? "SampleApp" : policy).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppSetting:IdentityUrlBase"] = issuer[..^8], ["AppSetting:ClientManagementClientIds"] = policy,
            ["AppSetting:DbHost"] = pg.Host, ["AppSetting:DbPort"] = pg.Port.ToString(), ["AppSetting:IdentityDbName"] = pg.AbsolutePath[1..],
            ["AppSetting:DbUser"] = Uri.UnescapeDataString(credentials[0]), ["AppSetting:DbPassword"] = Uri.UnescapeDataString(credentials[1]), ["AppSetting:DbSslMode"] = "Disable"
        }).Build()) { PrefferAppsettingFile = true };
        using (var db = Database())
        {
            // Dedicated Identity database only; never share Passi's migration history.
            await db.Database.MigrateAsync();
            Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
            Assert.That((await db.Database.GetAppliedMigrationsAsync()).Any(m => m.EndsWith("AddRegisteredClients")), Is.True);
        }
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var key = new RsaSecurityKey(rsa) { KeyId = kid };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute())).ConfigureApplicationPartManager(parts =>
                { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(ClientsController).Assembly)); parts.FeatureProviders.Add(new OnlyClients()); }).AddControllersAsServices();
                services.AddScoped(_ => Database());
                services.AddScoped<IRegisteredClientRepository, RegisteredClientRepository>();
                services.AddScoped<IRegisteredClientService, RegisteredClientService>();
                services.AddScoped(provider => new ClientsController(provider.GetRequiredService<IRegisteredClientService>(), settings));
                services.AddAuthentication("Bearer").AddJwtBearer("Bearer", options =>
                {
                    options.Authority = issuer; options.RequireHttpsMetadata = false;
                    options.TokenValidationParameters = new TokenValidationParameters { ValidateAudience = false, ValidateIssuer = true, ValidIssuer = issuer, IssuerSigningKey = key, ValidateIssuerSigningKey = true };
                }); services.AddAuthorization();
            }).Configure(app => app.Map("/openidc", branch =>
            { branch.UseMiddleware<CorrelationIdMiddleware>(); branch.UseRouting(); branch.UseAuthentication(); branch.UseAuthorization(); branch.UseEndpoints(endpoints => endpoints.MapControllers()); })).Build();
            await host.StartAsync(); address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
    }

    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } rsa?.Dispose(); }
    private sealed class OnlyClients : IApplicationFeatureProvider<ControllerFeature>
    { public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) { foreach (var c in feature.Controllers.Where(c => c != typeof(ClientsController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(c); } }

    private string Token(string claims, bool wrongKey = false)
    {
        var input = Base64UrlEncoder.Encode(JsonSerializer.Serialize(new { alg = "RS256", kid })) + "." + Base64UrlEncoder.Encode("{\"iss\":" + JsonSerializer.Serialize(issuer) + ",\"exp\":" + (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600) + claims + "}");
        using var other = wrongKey ? RSA.Create(2048) : null;
        return input + "." + Base64UrlEncoder.Encode((other ?? rsa).SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
    private string Claims(string? owner, string? caller) => ",\"sub\":" + JsonSerializer.Serialize(owner) + ",\"client_id\":" + JsonSerializer.Serialize(caller);
    private async Task<HttpResponseMessage> Request(string? token, string method = "GET", string path = "/openidc/api/clients", string? accept = null, string? charset = null, string? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("X-Correlation-Id", "clients-contract");
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request); PublicHttpContractTests.AssertCorrelation(response, "echo", "clients-contract"); return response;
    }
    private RegisteredClient[] Seed(string owner, int count = 2)
    {
        using var db = Database();
        var rows = Enumerable.Range(0, count).Select(i => new RegisteredClient
        {
            Id = Guid.NewGuid(), ClientId = "contract_" + Guid.NewGuid().ToString("N"), DisplayName = i == 0 ? "É😀 \"quoted\"" : "plain",
            ClientType = i == 0 ? "web" : "app", ClientSecretHash = i == 0 ? new string('A', 64) : null!, OwnerSubject = owner,
            RedirectUris = i == 0 ? ["https://client.example/a?x=1&y=2", "custom:callback", "https://例子.example/é"] : [],
            CreatedAt = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddDays(count - i).AddTicks(1234560),
            UpdatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }).ToArray();
        db.RegisteredClients.AddRange(rows); db.SaveChanges(); return rows.OrderBy(r => r.CreatedAt).ToArray();
    }
    private string Snapshot() { using var db = Database(); return JsonSerializer.Serialize(db.RegisteredClients.AsNoTracking().OrderBy(c => c.ClientId).ToArray()); }
    private static async Task AssertProblem(HttpResponseMessage response, int status)
    {
        Assert.That((int)response.StatusCode, Is.EqualTo(status)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(doc.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
        Assert.That(doc.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(status));
        Assert.That(doc.RootElement.GetProperty("title").GetString(), Is.EqualTo(status == 401 ? "Unauthorized" : "Forbidden"));
        Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5." + (status == 401 ? "2" : "4")));
        Assert.That(doc.RootElement.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
    }
    private static async Task AssertForbidden(HttpResponseMessage response)
    { Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden)); Assert.That(response.Headers.WwwAuthenticate, Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); }
    private async Task AssertRows(HttpResponseMessage response, RegisteredClient[] rows, string media = "application/json", string charset = "utf-8")
    {
        if (!CallerAllowed) { await AssertForbidden(response); return; }
        var text = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        using var doc = JsonDocument.Parse(text); Assert.That(doc.RootElement.GetArrayLength(), Is.EqualTo(rows.Length));
        for (var i = 0; i < rows.Length; i++)
        {
            var actual = doc.RootElement[i]; var row = rows[i];
            Assert.That(actual.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "clientId", "displayName", "clientType", "redirectUris", "createdAt", "clientSecret" }));
            Assert.That(actual.GetProperty("clientId").GetString(), Is.EqualTo(row.ClientId)); Assert.That(actual.GetProperty("displayName").GetString(), Is.EqualTo(row.DisplayName)); Assert.That(actual.GetProperty("clientType").GetString(), Is.EqualTo(row.ClientType));
            Assert.That(actual.GetProperty("redirectUris").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(row.RedirectUris));
            Assert.That(actual.GetProperty("createdAt").GetString(), Is.EqualTo(JsonSerializer.Serialize(row.CreatedAt).Trim('"'))); Assert.That(actual.GetProperty("clientSecret").ValueKind, Is.EqualTo(JsonValueKind.Null));
        }
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset);
    }

    [TestCase("normal")][TestCase("padded")][TestCase("unicode")][TestCase("no-owned")][TestCase("case-owner")][TestCase("many")]
    public async Task OwnedRowsAreOrderedAndNeverLeak(string variant)
    {
        var owner = "owner-" + Guid.NewGuid().ToString("N"); if (variant == "padded") owner = " " + owner + " "; if (variant == "unicode") owner = "É😀" + owner;
        var rows = Seed(owner, variant == "many" ? 21 : 2); Seed("foreign-" + Guid.NewGuid());
        var before = Snapshot();
        var requested = variant == "no-owned" ? "missing-" + owner : variant == "case-owner" ? owner.ToUpperInvariant() : owner;
        using var response = await Request(Token(Claims(requested, Caller)));
        await AssertRows(response, variant is "no-owned" or "case-owner" ? [] : rows); Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase(null)][TestCase("")][TestCase(" ")][TestCase("ThirdParty")][TestCase("sampleapp")][TestCase("SampleApp")][TestCase("ContractMobile")][TestCase("ContractWeb")][TestCase(" SampleApp ")]
    public async Task CallerAllowlistIsExact(string? caller)
    {
        var owner = Guid.NewGuid().ToString("N"); Seed(owner); var before = Snapshot();
        using var response = await Request(Token(Claims(owner, caller)));
        if (caller != null && allowed.Contains(caller, StringComparer.Ordinal)) Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); else await AssertForbidden(response);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase(null)][TestCase("")][TestCase(" ")][TestCase("\t\r\n")][TestCase("\u0085")]
    public async Task TrustedCallerRequiresNonblankOwner(string? owner)
    {
        var before = Snapshot(); using var response = await Request(Token(Claims(owner, Caller)));
        if (CallerAllowed) await AssertProblem(response, 401); else await AssertForbidden(response);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase("missing")][TestCase("malformed")][TestCase("signature")]
    public async Task RealBearerRejectsInvalidCredentials(string variant)
    {
        var before = Snapshot(); using var response = await Request(variant == "missing" ? null : variant == "malformed" ? "bad" : Token(Claims("owner", Caller), true));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized)); Assert.That(response.Content.Headers.ContentType, Is.Null); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
        var challenge = response.Headers.WwwAuthenticate.Single(); Assert.That(challenge.Scheme, Is.EqualTo("Bearer"));
        Assert.That(challenge.Parameter, Is.EqualTo(variant == "missing" ? null : variant == "malformed" ? "error=\"invalid_token\"" : "error=\"invalid_token\", error_description=\"The signature is invalid\"")); Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase("application/json", "utf-8")][TestCase("text/json", "utf-8")][TestCase("application/xml", "utf-8")][TestCase("application/json", "utf-16")]
    public async Task Negotiation(string accept, string charset)
    { var owner = Guid.NewGuid().ToString("N"); var rows = Seed(owner); var before = Snapshot(); using var response = await Request(Token(Claims(owner, Caller)), accept: accept, charset: charset); await AssertRows(response, rows, accept == "text/json" ? "text/json" : "application/json", charset); Assert.That(Snapshot(), Is.EqualTo(before)); }

    [TestCase("HEAD")][TestCase("PATCH")][TestCase("OPTIONS")]
    public async Task UnsupportedMethodsDoNotInvokeWrites(string method)
    { var before = Snapshot(); using var response = await Request(null, method); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed)); Assert.That(response.Content.Headers.Allow, Is.EquivalentTo(new[] { "GET", "POST" })); Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(Snapshot(), Is.EqualTo(before)); }

    [TestCase(0)][TestCase(1)][TestCase(10)][TestCase(100)][TestCase(1000)][TestCase(100000)]
    public async Task TimestampSerializationUsesDotnetFractionTrimming(int microseconds)
    {
        var owner = Guid.NewGuid().ToString("N"); var rows = Seed(owner, 1);
        rows[0].CreatedAt = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(microseconds * 10);
        using (var db = Database()) { db.RegisteredClients.Single(c => c.Id == rows[0].Id).CreatedAt = rows[0].CreatedAt; db.SaveChanges(); }
        var before = Snapshot(); using var response = await Request(Token(Claims(owner, Caller)));
        await AssertRows(response, rows); Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase("historical-values")][TestCase("duplicates")]
    public async Task StoredValuesAreNotNormalizedOnRead(string variant)
    {
        var owner = Guid.NewGuid().ToString("N"); var rows = Seed(owner, 1);
        rows[0].RedirectUris = variant == "historical-values" ? [null!, "", "  ", "not-a-url"] : ["custom:one", "custom:one", "custom:two"];
        rows[0].DisplayName = "  "; rows[0].ClientType = "legacy";
        using (var db = Database()) { db.RegisteredClients.Update(rows[0]); db.SaveChanges(); }
        var before = Snapshot(); using var response = await Request(Token(Claims(owner, Caller)));
        await AssertRows(response, rows); Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase("nameid")][TestCase("uri")][TestCase("first-owner")][TestCase("empty-first")][TestCase("uppercase")]
    public async Task OwnerClaimMappingAndPrecedence(string variant)
    {
        var owner = Guid.NewGuid().ToString("N"); var rows = Seed(owner); var before = Snapshot();
        var property = variant == "nameid" || variant == "first-owner" || variant == "empty-first" ? "nameid" : variant == "uri" ? "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier" : "SUB";
        var claims = ",\"" + property + "\":" + JsonSerializer.Serialize(variant == "empty-first" ? "" : owner)
            + (variant is "first-owner" or "empty-first" ? ",\"sub\":\"foreign\"" : "") + ",\"client_id\":" + JsonSerializer.Serialize(Caller);
        using var response = await Request(Token(claims));
        if (!CallerAllowed) await AssertForbidden(response);
        else if (variant is "empty-first" or "uppercase") await AssertProblem(response, 401);
        else await AssertRows(response, rows);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase("trusted-first")][TestCase("foreign-first")][TestCase("uppercase")][TestCase("missing-owner-untrusted")]
    public async Task CallerClaimOrderAndPolicyPrecedence(string variant)
    {
        var owner = Guid.NewGuid().ToString("N"); var rows = Seed(owner); var before = Snapshot();
        var claims = variant == "missing-owner-untrusted" ? "" : ",\"sub\":" + JsonSerializer.Serialize(owner);
        claims += variant switch
        {
            "trusted-first" => ",\"client_id\":[" + JsonSerializer.Serialize(Caller) + ",\"foreign\"]",
            "foreign-first" => ",\"client_id\":[\"foreign\"," + JsonSerializer.Serialize(Caller) + "]",
            "uppercase" => ",\"CLIENT_ID\":" + JsonSerializer.Serialize(Caller),
            _ => ",\"client_id\":\"foreign\""
        };
        using var response = await Request(Token(claims));
        if (variant == "trusted-first") await AssertRows(response, rows); else await AssertForbidden(response);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [TestCase("/openidc/API/CLIENTS/")][TestCase("/openidc/api/%63lients?owner=foreign&limit=1")]
    public async Task GetIgnoresUnboundQueryAndBody(string path)
    {
        var owner = Guid.NewGuid().ToString("N"); var rows = Seed(owner); var before = Snapshot();
        using var response = await Request(Token(Claims(owner, Caller)), path: path, body: "{not-json");
        await AssertRows(response, rows); Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task ConcurrentOwnersRemainIsolatedWithoutWrites()
    {
        var first = "concurrent-first-" + Guid.NewGuid().ToString("N");
        var second = "concurrent-second-" + Guid.NewGuid().ToString("N");
        var missing = "concurrent-missing-" + Guid.NewGuid().ToString("N");
        var firstRows = Seed(first, 3); var secondRows = Seed(second, 2);
        Seed("concurrent-foreign-" + Guid.NewGuid().ToString("N"));
        var before = Snapshot();
        var callers = new[] { (first, firstRows), (second, secondRows), (missing, Array.Empty<RegisteredClient>()) };
        await Task.WhenAll(Enumerable.Range(0, 3).SelectMany(_ => callers).Select(async caller =>
        {
            using var response = await Request(Token(Claims(caller.Item1, Caller)));
            await AssertRows(response, caller.Item2);
        }));
        Assert.That(Snapshot(), Is.EqualTo(before));
    }
}
