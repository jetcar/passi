using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication.JwtBearer;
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
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using OpenIDC.Controllers;
using OpenIDC.Services;
using Services;

namespace BackendContractTests;

// Production metadata actions and signing service. Unused controller store
// dependencies fail closed; this fixture never invokes login/logout or a store.
[TestFixture, NonParallelizable, Category("OidcMetadataHttp")]
public sealed class OidcMetadataHttpContractTests
{
    private IHost? host;
    private HttpClient client = null!;
    private RSA rsa = null!;
    private string issuer = null!, kid = null!;
    private TokenService tokens = null!;
    private const string Discovery = "/openidc/.well-known/openid-configuration";
    private const string Jwks = "/openidc/.well-known/jwks";

    [OneTimeSetUp]
    public async Task Start()
    {
        var path = Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG");
        if (string.IsNullOrEmpty(path)) Assert.Ignore("Explicit synthetic OIDC fixture required.");
        using var config = JsonDocument.Parse(File.ReadAllText(path!));
        issuer = config.RootElement.GetProperty("issuer").GetString()!;
        var authority = new Uri(issuer);
        Assert.That(authority.Scheme, Is.EqualTo("http")); Assert.That(authority.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(authority.Port, Is.GreaterThan(1024)); Assert.That(authority.AbsolutePath, Is.EqualTo("/openidc"));
        Assert.That(authority.UserInfo + authority.Query + authority.Fragment, Is.Empty);
        Assert.That(Environment.GetEnvironmentVariable("PASSI_OIDC_ISSUER"), Is.EqualTo(issuer));
        kid = config.RootElement.GetProperty("keyId").GetString()!;
        rsa = RSA.Create(); rsa.ImportFromPem(config.RootElement.GetProperty("privateKeyPem").GetString());
        using var trust = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_OIDC_JWKS_PATH")!));
        Assert.That(trust.RootElement.GetProperty("keys")[0].GetProperty("n").GetString(), Is.EqualTo(Base64UrlEncoder.Encode(rsa.ExportParameters(false).Modulus)));
        var signingKey = new RsaSecurityKey(rsa) { KeyId = kid };
        var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["AppSetting:IdentityUrlBase"] = issuer[..^8] }).Build()) { PrefferAppsettingFile = true };
        tokens = new TokenService(settings, new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256));
        Uri target;
        var external = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if (string.IsNullOrEmpty(external))
        {
            host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                    .ConfigureApplicationPartManager(parts =>
                    {
                        parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(AuthorizationController).Assembly));
                        parts.FeatureProviders.Add(new OnlyAuthorization());
                    }).AddControllersAsServices();
                services.AddScoped(_ => new AuthorizationController(null!, null!, tokens, null!, settings));
                services.AddAuthentication("Bearer").AddJwtBearer("Bearer", options =>
                {
                    options.Authority = issuer; options.RequireHttpsMetadata = false;
                    options.TokenValidationParameters = new TokenValidationParameters
                    { ValidateAudience = false, ValidateIssuer = true, ValidIssuer = issuer, IssuerSigningKey = signingKey, ValidateIssuerSigningKey = true };
                });
                services.AddAuthorization();
            }).Configure(app => app.Map("/openidc", branch =>
            {
                branch.UseMiddleware<CorrelationIdMiddleware>(); branch.UseRouting(); branch.UseAuthentication(); branch.UseAuthorization();
                branch.UseEndpoints(endpoints => endpoints.MapControllers());
            }))).Build();
            await host.StartAsync();
            target = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else target = PublicHttpContractTests.ValidateBaseUrl(external);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = target, Timeout = TimeSpan.FromSeconds(15) };
    }

    [OneTimeTearDown]
    public async Task Stop()
    { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } rsa?.Dispose(); }

    private sealed class OnlyAuthorization : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var controller in feature.Controllers.Where(c => c != typeof(AuthorizationController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(controller); }
    }

    private async Task<HttpResponseMessage> Request(string path, string method = "GET", string? accept = null, string? charset = null, string? variant = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("X-Correlation-Id", "metadata-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        if (variant == "untrusted-headers")
        {
            request.Headers.Host = "untrusted.example";
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "untrusted-forwarded.example");
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer deliberately-invalid");
        }
        if (variant == "body") request.Content = new StringContent("not-json", Encoding.UTF8, "text/plain");
        var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "metadata-contract");
        Assert.That(response.Headers.Contains("WWW-Authenticate"), Is.False);
        return response;
    }

    private async Task AssertMetadata(HttpResponseMessage response, bool jwks, string media = "application/json", string charset = "utf-8")
    {
        var body = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(media + "; charset=" + charset));
        using var document = JsonDocument.Parse(body); var value = document.RootElement;
        if (!jwks)
        {
            var expected = new Dictionary<string, object>
            {
                ["issuer"] = issuer, ["authorization_endpoint"] = issuer + "/login", ["token_endpoint"] = issuer + "/connect/token",
                ["userinfo_endpoint"] = issuer + "/connect/userinfo", ["jwks_uri"] = issuer + "/.well-known/jwks", ["end_session_endpoint"] = issuer + "/connect/logout",
                ["scopes_supported"] = new[] { "openid", "profile", "email", "roles" }, ["response_types_supported"] = new[] { "code" },
                ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" }, ["subject_types_supported"] = new[] { "public" },
                ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_post", "client_secret_basic", "none" },
                ["code_challenge_methods_supported"] = new[] { "S256", "plain" }
            };
            Assert.That(value.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(expected.Keys));
            foreach (var item in expected)
            {
                if (item.Value is string text) Assert.That(value.GetProperty(item.Key).GetString(), Is.EqualTo(text));
                else Assert.That(value.GetProperty(item.Key).EnumerateArray().Select(v => v.GetString()), Is.EqualTo((string[])item.Value));
            }
        }
        else
        {
            Assert.That(value.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "keys" }));
            var keys = value.GetProperty("keys"); Assert.That(keys.GetArrayLength(), Is.EqualTo(1)); var key = keys[0];
            Assert.That(key.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "kty", "use", "kid", "alg", "n", "e" }));
            Assert.That(key.GetProperty("kty").GetString(), Is.EqualTo("RSA")); Assert.That(key.GetProperty("use").GetString(), Is.EqualTo("sig"));
            Assert.That(key.GetProperty("kid").GetString(), Is.EqualTo(kid)); Assert.That(key.GetProperty("alg").GetString(), Is.EqualTo("RS256"));
            var parameters = rsa.ExportParameters(false);
            Assert.That(key.GetProperty("n").GetString(), Is.EqualTo(Base64UrlEncoder.Encode(parameters.Modulus)));
            Assert.That(key.GetProperty("e").GetString(), Is.EqualTo(Base64UrlEncoder.Encode(parameters.Exponent)));
            using var published = RSA.Create(); published.ImportParameters(new RSAParameters
            { Modulus = Base64UrlEncoder.DecodeBytes(key.GetProperty("n").GetString()), Exponent = Base64UrlEncoder.DecodeBytes(key.GetProperty("e").GetString()) });
            var token = tokens.GenerateAccessToken("synthetic-subject", "synthetic-client", ["openid"], new Dictionary<string, string>());
            var parts = token.Split('.');
            Assert.That(published.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64UrlEncoder.DecodeBytes(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
            Assert.That(published.VerifyData(Encoding.ASCII.GetBytes("tampered"), Base64UrlEncoder.DecodeBytes(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.False);
        }
        await PublicHttpContractTests.AssertBodyEncoding(response, body, charset);
    }

    [TestCase(false)][TestCase(true)]
    public async Task ProductionMetadataIsExactAndPublic(bool jwks)
    { using var response = await Request(jwks ? Jwks : Discovery); await AssertMetadata(response, jwks); }

    [TestCase(false, "case")][TestCase(true, "case")][TestCase(false, "slash")][TestCase(true, "slash")]
    [TestCase(false, "encoded")][TestCase(true, "encoded")]
    public async Task RouteLiteralsUseMvcMatching(bool jwks, string variant)
    {
        var path = jwks ? Jwks : Discovery;
        path = variant switch { "case" => path.ToUpperInvariant(), "slash" => path + "/", _ => path.Replace(".well-known", "%2ewell-known") };
        using var response = await Request(path); await AssertMetadata(response, jwks);
    }

    [TestCase(false, "text/json", "utf-8")][TestCase(true, "text/json", "utf-8")]
    [TestCase(false, "application/xml", "utf-8")][TestCase(true, "application/xml", "utf-8")]
    [TestCase(false, "application/json", "utf-16")][TestCase(true, "application/json", "utf-16")]
    public async Task MetadataNegotiation(bool jwks, string accept, string charset)
    { using var response = await Request(jwks ? Jwks : Discovery, accept: accept, charset: charset); await AssertMetadata(response, jwks, accept == "text/json" ? "text/json" : "application/json", charset); }

    [TestCase(false, "HEAD")][TestCase(true, "HEAD")][TestCase(false, "POST")][TestCase(true, "POST")]
    [TestCase(false, "PUT")][TestCase(true, "PUT")][TestCase(false, "OPTIONS")][TestCase(true, "OPTIONS")]
    public async Task UnsupportedMethodsAdvertiseGetOnly(bool jwks, string method)
    {
        using var response = await Request(jwks ? Jwks : Discovery, method);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "GET" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty); Assert.That(response.Content.Headers.ContentType, Is.Null);
    }

    [TestCase(false, "untrusted-headers")][TestCase(true, "untrusted-headers")][TestCase(false, "body")][TestCase(true, "body")]
    public async Task QueryBodyAndHeadersCannotChangePublishedConfiguration(bool jwks, string variant)
    { using var response = await Request((jwks ? Jwks : Discovery) + "?issuer=https%3A%2F%2Funtrusted.example&kid=other", variant: variant); await AssertMetadata(response, jwks); }

    [Test]
    public async Task ConcurrentReadsRemainIdentical()
    {
        var results = await Task.WhenAll(Request(Discovery), Request(Jwks), Request(Discovery), Request(Jwks));
        try { for (var i = 0; i < results.Length; i++) await AssertMetadata(results[i], i % 2 == 1); }
        finally { foreach (var response in results) response.Dispose(); }
    }
}
