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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Services;

namespace BackendContractTests;

// Selected production controller + actual JwtBearer defaults from OpenIDC Startup.
// No fabricated principal, production certificate, remote authority or store access.
[TestFixture, NonParallelizable, Category("OidcUserLoggedInHttp")]
public sealed partial class OidcUserLoggedInHttpContractTests
{
    private IWebHost? host;
    private HttpClient client = null!;
    private RSA rsa = null!;
    private string issuer = null!, kid = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        var path = Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG");
        if (string.IsNullOrEmpty(path)) Assert.Ignore("Explicit local synthetic OIDC fixture required.");
        using var config = JsonDocument.Parse(File.ReadAllText(path!));
        issuer = config.RootElement.GetProperty("issuer").GetString()!;
        var authority = new Uri(issuer);
        Assert.That(authority.Scheme, Is.EqualTo("http"));
        Assert.That(authority.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(authority.Port, Is.GreaterThan(1024));
        Assert.That(Environment.GetEnvironmentVariable("PASSI_OIDC_ISSUER"), Is.EqualTo(issuer));
        using var jwks = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_OIDC_JWKS_PATH")!));
        kid = config.RootElement.GetProperty("keyId").GetString()!;
        rsa = RSA.Create(); rsa.ImportFromPem(config.RootElement.GetProperty("privateKeyPem").GetString());
        Assert.That(jwks.RootElement.GetProperty("keys")[0].GetProperty("n").GetString(), Is.EqualTo(Base64UrlEncoder.Encode(rsa.ExportParameters(false).Modulus)));
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var key = new RsaSecurityKey(rsa) { KeyId = kid };
            var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AppSetting:IdentityUrlBase"] = issuer[..^8] }).Build()) { PrefferAppsettingFile = true };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(ApiController).Assembly)); parts.FeatureProviders.Add(new OnlyApiController()); }).AddControllersAsServices();
                services.AddScoped(provider => new ApiController(new RandomGenerator(), null!, settings, provider.GetRequiredService<ILogger<ApiController>>(), null!, null!, new ContractLoginRateLimiter(), new ContractLoginStartTokens()));
                services.AddScoped(_ => new OpenIDC.Controllers.AuthorizationController(null!, null!, null!, null!, settings));
                services.AddAuthentication("Bearer").AddJwtBearer("Bearer", options =>
                {
                    options.Authority = issuer;
                    options.RequireHttpsMetadata = false;
                    options.TokenValidationParameters = new TokenValidationParameters { ValidateAudience = false, ValidateIssuer = true, ValidIssuer = issuer, IssuerSigningKey = key, ValidateIssuerSigningKey = true };
                });
                services.AddAuthorization();
            }).Configure(app => app.Map("/openidc", branch =>
            {
                branch.UseMiddleware<CorrelationIdMiddleware>(); branch.UseRouting(); branch.UseAuthentication(); branch.UseAuthorization(); branch.UseEndpoints(endpoints => endpoints.MapControllers());
            })).Build();
            await host.StartAsync();
            address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
    }

    [OneTimeTearDown]
    public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } rsa?.Dispose(); }

    private sealed class OnlyApiController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var controller in feature.Controllers.Where(c => c != typeof(ApiController).GetTypeInfo() && c != typeof(OpenIDC.Controllers.AuthorizationController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(controller); }
    }

    private string Token(string claims = "", string algorithm = "RS256", string? tokenIssuer = null, int? expires = 3600, int? notBefore = -60, string? keyId = "default", bool wrongKey = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = "{\"iss\":" + JsonSerializer.Serialize(tokenIssuer ?? issuer)
            + (expires.HasValue ? ",\"exp\":" + (now + expires.Value) : "")
            + (notBefore.HasValue ? ",\"nbf\":" + (now + notBefore.Value) : "") + claims + "}";
        return Sign(payload, algorithm, keyId, wrongKey);
    }

    private string Sign(string payload, string algorithm = "RS256", string? keyId = "default", bool wrongKey = false, string? rawHeader = null)
    {
        var header = rawHeader ?? "{\"alg\":" + JsonSerializer.Serialize(algorithm) + ",\"typ\":\"JWT\"" + (keyId == null ? "" : ",\"kid\":" + JsonSerializer.Serialize(keyId == "default" ? kid : keyId)) + "}";
        var input = Base64UrlEncoder.Encode(header) + "." + Base64UrlEncoder.Encode(payload);
        if (algorithm == "none") return input + ".";
        if (algorithm == "HS256") return input + "." + Base64UrlEncoder.Encode(HMACSHA256.HashData(rsa.ExportSubjectPublicKeyInfo(), Encoding.ASCII.GetBytes(input)));
        using var other = wrongKey ? RSA.Create(2048) : null;
        var hash = algorithm.EndsWith("512") || algorithm == SecurityAlgorithms.RsaSsaPssSha512Signature ? HashAlgorithmName.SHA512
            : algorithm.EndsWith("384") || algorithm == SecurityAlgorithms.RsaSsaPssSha384Signature ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var pss = algorithm.StartsWith("PS") || algorithm == SecurityAlgorithms.RsaSsaPssSha256Signature || algorithm == SecurityAlgorithms.RsaSsaPssSha384Signature || algorithm == SecurityAlgorithms.RsaSsaPssSha512Signature;
        return input + "." + Base64UrlEncoder.Encode((other ?? rsa).SignData(Encoding.ASCII.GetBytes(input), hash, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1));
    }

    private async Task AssertUser(string? token, bool authenticated, string? name, string? accept = null, string scheme = "Bearer", string path = "/openidc/api/userloggedin", string? charset = null, string? secondHeader = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", scheme + " " + token);
        if (secondHeader != null) request.Headers.TryAddWithoutValidation("Authorization", secondHeader);
        request.Headers.Add("X-Correlation-Id", "oidc-contract");
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (charset != null) request.Headers.TryAddWithoutValidation("Accept-Charset", charset);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Headers.WwwAuthenticate, Is.Empty);
        PublicHttpContractTests.AssertCorrelation(response, "echo", "oidc-contract");
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo((accept == "text/json" ? "text/json" : "application/json") + "; charset=" + (charset ?? "utf-8")));
        var text = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(text);
        Assert.That(document.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "isLoggedIn", "name" }));
        Assert.That(document.RootElement.GetProperty("isLoggedIn").GetBoolean(), Is.EqualTo(authenticated));
        Assert.That(document.RootElement.GetProperty("name").GetString(), Is.EqualTo(name));
        await PublicHttpContractTests.AssertBodyEncoding(response, text, charset ?? "utf-8");
    }

    [TestCase("RS256")][TestCase("RS384")][TestCase("RS512")][TestCase("PS256")][TestCase("PS384")][TestCase("PS512")]
    public Task SupportedRsaAlgorithms(string algorithm) => AssertUser(Token(",\"unique_name\":\"É😀 account\"", algorithm), true, "É😀 account");

    [TestCase("", null)]
    [TestCase(",\"name\":\"display\"", null)]
    [TestCase(",\"unique_name\":\"login\"", "login")]
    [TestCase(",\"sub\":\"subject\"", null)]
    [TestCase(",\"email\":\"a@b\"", null)]
    [TestCase(",\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name\":\"uri\"", "uri")]
    [TestCase(",\"unique_name\":[\"first\",\"second\"]", "first")]
    [TestCase(",\"unique_name\":42", "42")]
    [TestCase(",\"unique_name\":null", "")]
    [TestCase(",\"unique_name\":\"\"", "")]
    [TestCase(",\"unique_name\":\"first\",\"unique_name\":\"last\"", "last")]
    public Task ClaimMapping(string claims, string? name) => AssertUser(Token(claims), true, name);

    [TestCase(",\"unique_name\":[],\"name\":\"display\"", null)]
    [TestCase(",\"unique_name\":[null,\"second\"]", "")]
    [TestCase(",\"unique_name\":true", "true")]
    [TestCase(",\"unique_name\":{\"a\":1}", "{\"a\":1}")]
    [TestCase(",\"unique_name\":\"first\",\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name\":\"second\"", "first")]
    [TestCase(",\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name\":\"first\",\"unique_name\":\"second\"", "first")]
    public Task ComplexNameClaims(string claims, string? name) => AssertUser(Token(claims), true, name);

    [TestCase("bad-exp-first", false)]
    [TestCase("valid-exp-last", true)]
    [TestCase("numeric-string-exp", true)]
    [TestCase("floating-exp", true)]
    [TestCase("bad-iat", false)]
    [TestCase("future-iat", true)]
    [TestCase("bad-aud", false)]
    [TestCase("null-aud", true)]
    [TestCase("numeric-sub", true)]
    [TestCase("object-sub", false)]
    [TestCase("numeric-issuer", false)]
    [TestCase("nbf-after-exp", false)]
    public Task RegisteredClaimParsing(string variant, bool authenticated)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiry = now + 3600;
        var extra = variant switch
        {
            "bad-exp-first" => "\"exp\":false,\"exp\":" + expiry,
            "valid-exp-last" => "\"exp\":1,\"exp\":" + expiry,
            "numeric-string-exp" => "\"exp\":\"" + expiry + "\"",
            "floating-exp" => "\"exp\":" + expiry + ".5",
            "bad-iat" => "\"exp\":" + expiry + ",\"iat\":false",
            "future-iat" => "\"exp\":" + expiry + ",\"iat\":" + (now + 7200),
            "bad-aud" => "\"exp\":" + expiry + ",\"aud\":12",
            "null-aud" => "\"exp\":" + expiry + ",\"aud\":null",
            "numeric-sub" => "\"exp\":" + expiry + ",\"sub\":12",
            "object-sub" => "\"exp\":" + expiry + ",\"sub\":{}",
            "numeric-issuer" => "\"exp\":" + expiry + ",\"iss\":12",
            _ => "\"exp\":" + expiry + ",\"nbf\":" + (expiry + 60)
        };
        return AssertUser(Sign("{\"iss\":" + JsonSerializer.Serialize(issuer) + "," + extra + "}"), authenticated, null);
    }

    [TestCase(false)] [TestCase(true)]
    public Task ProductionTokenServiceTokens(bool idToken)
    {
        var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AppSetting:IdentityUrlBase"] = issuer[..^8] }).Build()) { PrefferAppsettingFile = true };
        var service = new OpenIDC.Services.TokenService(settings, new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = kid }, SecurityAlgorithms.RsaSha256));
        var claims = new Dictionary<string, string> { ["unique_name"] = "synthetic-account", ["name"] = "display", ["email"] = "synthetic@contract.example" };
        var scopes = new List<string> { "openid", "profile", "email" };
        var token = idToken ? service.GenerateIdToken("subject", "contract-client", scopes, claims, "synthetic-nonce") : service.GenerateAccessToken("subject", "contract-client", scopes, claims);
        return AssertUser(token, true, "synthetic-account");
    }

    [Test] public Task QueryTokenIgnored() => AssertUser(null, false, null, path: "/openidc/api/userloggedin?access_token=" + Token());
    [TestCase(false)] [TestCase(true)]
    public Task DuplicateAuthorization(bool validFirst)
    {
        var valid = Token(",\"unique_name\":\"account\"");
        return AssertUser(validFirst ? valid : "invalid", false, null, secondHeader: "Bearer " + (validFirst ? "invalid" : valid));
    }

    [TestCase(null, true)][TestCase("unknown-key", true)]
    public Task SigningKeyFallback(string? keyId, bool authenticated) => AssertUser(Token(keyId: keyId), authenticated, null);

    [TestCase(-240, -600, true)][TestCase(-360, -600, false)]
    [TestCase(3600, 240, true)][TestCase(3600, 360, false)]
    [TestCase(null, -60, false)]
    public Task LifetimeDefaults(int? expires, int? notBefore, bool authenticated) => AssertUser(Token(expires: expires, notBefore: notBefore), authenticated, null);

    [TestCase("wrong-issuer")][TestCase("wrong-key")][TestCase("unsigned")][TestCase("hmac")]
    public Task InvalidCredentialsAreAnonymous(string variant) => AssertUser(Token(algorithm: variant == "unsigned" ? "none" : variant == "hmac" ? "HS256" : "RS256", tokenIssuer: variant == "wrong-issuer" ? issuer + "/wrong" : null, wrongKey: variant == "wrong-key"), false, null);

    [TestCase(null)][TestCase("")][TestCase("not-a-jwt")][TestCase("a.b.c")][TestCase("a.b.c.d")]
    public Task MissingOrMalformedToken(string? token) => AssertUser(token, false, null);

    [TestCase("bearer", true)][TestCase("BEARER", true)][TestCase("Basic", false)][TestCase("Bearer  ", true)]
    public Task AuthenticationScheme(string scheme, bool expected) => AssertUser(Token(",\"unique_name\":\"account\""), expected, expected ? "account" : null, scheme: scheme);

    [TestCase("application/json")][TestCase("text/json")][TestCase("text/plain")][TestCase("application/xml")]
    public Task Negotiation(string accept) => AssertUser(Token(), true, null, accept);
    [Test] public Task Utf16Negotiation() => AssertUser(Token(",\"unique_name\":\"É😀\""), true, "É😀", charset: "utf-16");
    [Test] public Task AudienceIgnored() => AssertUser(Token(",\"aud\":\"unrelated-client\""), true, null);
    [TestCase("/openidc/API/USERLOGGEDIN/")][TestCase("/openidc/api/%75serloggedin?ignored=yes")]
    public Task RouteBinding(string path) => AssertUser(null, false, null, path: path);

    [TestCase("POST")][TestCase("PUT")][TestCase("HEAD")][TestCase("DELETE")][TestCase("OPTIONS")]
    public async Task OnlyGet(string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/openidc/api/userloggedin");
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
        Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "GET" }));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty);
    }

    [TestCase(63, false, true)]
    [TestCase(64, false, true)]
    [TestCase(65, false, false)]
    [TestCase(65, true, false)]
    [Category("OidcParserBoundary")]
    public Task UnknownClaimDepthCountsEveryWireOccurrence(int totalDepth, bool duplicate, bool authenticated)
    {
        // Root counts as one; the duplicate must not erase the earlier overdeep value
        // before parsing enforces its depth limit.
        var value = new string('[', totalDepth - 1) + "0" + new string(']', totalDepth - 1);
        var claims = ",\"unknown\":" + value + (duplicate ? ",\"unknown\":0" : "");
        return AssertUser(Token(claims), authenticated, null);
    }

    [Test, Category("OidcParserBoundary")]
    public Task NestedDuplicateCannotHideEarlierOverdeepValue()
    {
        // Root + unknown object + 63 arrays = 65, even though its final nested
        // value is shallow. Parsing to a dictionary first would lose this evidence.
        var deep = new string('[', 63) + "0" + new string(']', 63);
        return AssertUser(Token(",\"unknown\":{\"nested\":" + deep + ",\"nested\":0}"), false, null);
    }

    [TestCase("grouped", true)]
    [TestCase("fraction", true)]
    [TestCase("exponent", true)]
    [Category("OidcParserBoundary")]
    public Task NumericStringDateParsing(string format, bool authenticated)
    {
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        var value = format switch
        {
            "grouped" => expiry.ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
            "fraction" => expiry.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".5",
            _ => expiry.ToString(System.Globalization.CultureInfo.InvariantCulture) + "e0"
        };
        TestContext.Progress.WriteLine("Numeric date reference culture: " + System.Globalization.CultureInfo.CurrentCulture.Name);
        return AssertUser(Sign("{\"iss\":" + JsonSerializer.Serialize(issuer) + ",\"exp\":" + JsonSerializer.Serialize(value) + "}"), authenticated, null);
    }

    [TestCase("missing-issuer")]
    [TestCase("null-issuer")]
    [TestCase("empty-issuer")]
    [TestCase("null-nbf")]
    [TestCase("bool-nbf")]
    [TestCase("null-iat")]
    [TestCase("bool-iat")]
    [Category("OidcParserBoundary")]
    public Task MissingIssuerAndInvalidDateTypes(string variant)
    {
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        var claims = variant switch
        {
            "missing-issuer" => "",
            "null-issuer" => ",\"iss\":null",
            "empty-issuer" => ",\"iss\":\"\"",
            _ => ",\"iss\":" + JsonSerializer.Serialize(issuer) + ",\"" + (variant.EndsWith("nbf") ? "nbf" : "iat") + "\":" + (variant.StartsWith("null") ? "null" : "true")
        };
        return AssertUser(Sign("{\"exp\":" + expiry + claims + "}"), false, null);
    }

    [TestCase("{\"alg\":null}", false)]
    [TestCase("{\"alg\":12}", false)]
    [TestCase("{\"alg\":\"\"}", false)]
    [TestCase("{\"alg\":false,\"alg\":\"RS256\"}", false)]
    [TestCase("{\"alg\":\"wrong\",\"alg\":\"RS256\"}", true)]
    [TestCase("{\"alg\":\"RS256\",\"kid\":null}", true)]
    [TestCase("{\"alg\":\"RS256\",\"kid\":12}", false)]
    [TestCase("{\"alg\":\"RS256\",\"kid\":false,\"kid\":\"unknown-key\"}", false)]
    [Category("OidcParserBoundary")]
    public Task HeaderParsingKeepsWireOrder(string header, bool authenticated)
    {
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        return AssertUser(Sign("{\"iss\":" + JsonSerializer.Serialize(issuer) + ",\"exp\":" + expiry + "}", rawHeader: header), authenticated, null);
    }

    [TestCase(SecurityAlgorithms.RsaSha256Signature)]
    [TestCase(SecurityAlgorithms.RsaSha384Signature)]
    [TestCase(SecurityAlgorithms.RsaSha512Signature)]
    [TestCase(SecurityAlgorithms.RsaSsaPssSha256Signature)]
    [TestCase(SecurityAlgorithms.RsaSsaPssSha384Signature)]
    [TestCase(SecurityAlgorithms.RsaSsaPssSha512Signature)]
    [Category("OidcParserBoundary")]
    public Task SignatureAlgorithmUriAliases(string algorithm) => AssertUser(Token(algorithm: algorithm), true, null);

    [TestCase(512, true)]
    [TestCase(2048, true)]
    [Category("OidcKeyBoundary")]
    public Task MetadataProvidedSigningKeySize(int size, bool authenticated)
    {
        // Neither key is the direct IssuerSigningKey: success proves real
        // discovery/JWKS trust. The installed reference also accepts RSA512 here;
        // this characterizes its behavior, not a recommended key-generation policy.
        using var config = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG")!));
        var fixture = config.RootElement.GetProperty("extraKeys").GetProperty("rsa" + size);
        using var key = RSA.Create(); key.ImportFromPem(fixture.GetProperty("privateKeyPem").GetString());
        Assert.That(key.KeySize, Is.EqualTo(size));
        using var jwks = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_OIDC_JWKS_PATH")!));
        var published = jwks.RootElement.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("kid").GetString() == fixture.GetProperty("keyId").GetString());
        var modulus = Base64UrlEncoder.DecodeBytes(published.GetProperty("n").GetString());
        Assert.That(modulus.Length * 8, Is.EqualTo(size));
        Assert.That(modulus[0] & 0x80, Is.Not.Zero, "Published modulus must have the claimed bit length.");
        Assert.That(modulus, Is.EqualTo(key.ExportParameters(false).Modulus));
        TestContext.Progress.WriteLine("Actual IdentityModel assembly: " + typeof(TokenValidationParameters).Assembly.FullName + "; RSA bits=" + key.KeySize);
        var header = JsonSerializer.Serialize(new { alg = "RS256", kid = fixture.GetProperty("keyId").GetString() });
        var payload = JsonSerializer.Serialize(new { iss = issuer, exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600, unique_name = "metadata-account" });
        var input = Base64UrlEncoder.Encode(header) + "." + Base64UrlEncoder.Encode(payload);
        var token = input + "." + Base64UrlEncoder.Encode(key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return AssertUser(token, authenticated, authenticated ? "metadata-account" : null);
    }
}
