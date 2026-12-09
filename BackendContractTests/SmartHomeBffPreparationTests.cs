// Synthetic preparation for the shared, real-HTTP SmartHome BFF contract.
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("SmartHomeBffPreparation")]
public sealed class SmartHomeBffPreparationTests
{
    internal const string AccessToken = "synthetic-smarthome-saved-token.only-owned-https";

    [Test]
    public async Task PrepareOwnedHttpsAndRealSavedCookies()
    {
        var env = new NewsContractEnvironment();
        Assert.That(env.Config["smartHomeBff"], Is.Null, "Never overwrite another preparation.");
        var before = await env.Snapshot();
        Assert.That(before, Is.EqualTo(env.Config["baselineSnapshot"]!.GetValue<string>()));
        Assert.That(env.Config["context"], Is.Not.Null, "Run NewsContextPreparation first.");
        var directory = Path.GetFullPath(Path.GetDirectoryName(env.ConfigPath)!);
        var registrations = new ServiceCollection(); NewsContextServices.Add(registrations, env);
        using var provider = registrations.BuildServiceProvider(); var format = NewsContextServices.Format(provider);
        var cookies = new JsonObject();
        foreach (var variant in new[] { "withToken", "secondToken", "emptyToken", "onlyRefresh", "expiredToken", "unauthenticatedToken" })
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "smart-bff-" + variant)],
                variant == "unauthenticatedToken" ? null : "Cookies"));
            var properties = new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow,
                ExpiresUtc = variant == "expiredToken" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddDays(1), AllowRefresh = false };
            properties.StoreTokens([new AuthenticationToken { Name = variant == "onlyRefresh" ? "refresh_token" : "access_token",
                Value = variant == "emptyToken" ? "" : AccessToken }]);
            cookies[variant] = format.Protect(new AuthenticationTicket(principal, properties, "Cookies"));
        }
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=synthetic-smarthome-bff", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        var password = Guid.NewGuid().ToString("N");
        string Write(string name, byte[] bytes)
        {
            var path = Path.Combine(directory, name);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); stream.Write(bytes); return path;
        }
        var pfx = Write("smarthome-bff-tls.pfx", certificate.Export(X509ContentType.Pfx, password));
        var pem = Write("smarthome-bff-tls.pem", Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()));
        var der = Write("smarthome-bff-tls.der", certificate.Export(X509ContentType.Cert));
        var key = Write("smarthome-bff-tls-key.der", rsa.ExportPkcs8PrivateKey());
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); socket.Start();
        int port; try { port = ((IPEndPoint)socket.LocalEndpoint).Port; } finally { socket.Stop(); }
        Assert.That(port, Is.GreaterThan(1024));
        env.Config["smartHomeBff"] = new JsonObject {
            ["upstreamUrl"] = $"https://127.0.0.1:{port}/passiapi///", ["cookies"] = cookies,
            ["tlsPfxPath"] = pfx, ["tlsPemPath"] = pem, ["tlsDerPath"] = der, ["tlsPrivateKeyPath"] = key,
            ["tlsPassword"] = password, ["tlsSha256"] = certificate.GetCertHashString(HashAlgorithmName.SHA256)
        };
        Assert.That(await env.Snapshot(), Is.EqualTo(before), "Preparation must reuse the already persisted protection key.");
        File.WriteAllText(env.ConfigPath, env.Config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
