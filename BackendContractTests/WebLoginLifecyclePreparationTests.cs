// Preparation follows retained actual Startup cache-provider evidence.
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
namespace BackendContractTests;
[TestFixture,NonParallelizable,Category("WebLoginLifecyclePreparation")]
public sealed class WebLoginLifecyclePreparationTests
{
    [Test] public async Task PrepareOwnedProviderAndProofCertificates()
    {
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_WEB_LOGIN_CONFIG");if(string.IsNullOrEmpty(path))Assert.Ignore("Explicit isolated login preparation required");
        var config=JsonNode.Parse(File.ReadAllText(path!))!.AsObject();
        Assert.That(config["adapter"]!.GetValue<string>(),Is.EqualTo("startup-observed-memory"));
        Assert.That(config["scope"]!.GetValue<string>(),Is.EqualTo("fresh-owned-login-state-only"));
        Assert.That(config["cachePrerequisiteResolved"]!.GetValue<bool>(),Is.True);
        var env=new NewsContractEnvironment();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));
        Assert.That(env.Config["context"],Is.Not.Null,"Actual NewsContext preparation must persist its key before coverage");
        var baseline=await env.Snapshot();Assert.That(baseline,Is.EqualTo(env.Config["baselineSnapshot"]!.GetValue<string>()));
        Assert.That(config["tlsPfxPath"],Is.Null,"Do not overwrite existing preparation");
        var directory=Path.GetFullPath(Path.GetDirectoryName(path!)!);
        string Write(string name,byte[] content){var file=Path.Combine(directory,name);using var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);stream.Write(content);return file;}
        var diagnostic=Path.GetFullPath(config["cacheDiagnosticPath"]!.GetValue<string>());Assert.That(Path.GetDirectoryName(diagnostic),Is.EqualTo(directory));
        Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(diagnostic))),Is.EqualTo(config["cacheDiagnosticSha256"]!.GetValue<string>()));
        using var tlsKey=RSA.Create(2048);var request=new CertificateRequest("CN=owned-web-login",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(san.Build());request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyEncipherment,true));request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new("1.3.6.1.5.5.7.3.1")},true));
        using var tls=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(2));var password=Guid.NewGuid().ToString("N");
        config["tlsPfxPath"]=Write("web-login-tls.pfx",tls.Export(X509ContentType.Pfx,password));config["tlsDerPath"]=Write("web-login-tls.der",tls.RawData);config["tlsKeyPath"]=Write("web-login-tls-key.der",tlsKey.ExportPkcs8PrivateKey());config["tlsPassword"]=password;config["tlsSha256"]=tls.GetCertHashString(HashAlgorithmName.SHA256);
        using var proof=RSA.Create(2048);var proofRequest=new CertificateRequest("CN=owned-certificate-proof",proof,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);using var certificate=proofRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(5));
        config["proofKeyPath"]=Write("web-login-proof.pem",Encoding.ASCII.GetBytes(proof.ExportPkcs8PrivateKeyPem()));config["proofCertPath"]=Write("web-login-proof.der",certificate.RawData);
        var socket=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);socket.Start();int port;try{port=((IPEndPoint)socket.LocalEndpoint).Port;}finally{socket.Stop();}Assert.That(port,Is.GreaterThan(1024));config["providerUrl"]=$"https://127.0.0.1:{port}/";
        Assert.That(await env.Snapshot(),Is.EqualTo(baseline));File.WriteAllText(path!,config.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
    }
}


