// Supplemental actual Startup observation; not HTTP parity or full startup success.
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("WebStartupCacheDiagnostic")]
public sealed class WebStartupCacheRegistrationTests
{
    [Test]
    public void ObserveActualStartupDistributedCacheRegistration()
    {
        // The dedicated runner must clear inherited plain AppSetting overrides.
        // ConfigureServices registers descriptors only; do not instantiate trace,
        // database, hosted services or HTTP clients in this diagnostic.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["AppSetting:projectId"] = "passi-isolated-registration-probe",
            ["IdentityUrlBase"] = "https://127.0.0.1:49191",
            ["PublicUrlBase"] = "https://127.0.0.1:49192",
            ["openIdcUrl"] = "https://127.0.0.1:49191/openidc",
            ["NewsMcpClientIds"] = "isolated-registration-probe"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        new WebApp.Startup(config).ConfigureServices(services);
        var registrations = services.Where(x => x.ServiceType == typeof(IDistributedCache)).ToArray();
        TestContext.Out.WriteLine($"Actual Startup IDistributedCache registrations: {registrations.Length}");
        foreach (var registration in registrations)
            TestContext.Out.WriteLine(registration.ImplementationType?.AssemblyQualifiedName
                ?? registration.ImplementationInstance?.GetType().AssemblyQualifiedName
                ?? "implementation factory");
        // Observed in retained diagnostic 4939f03a5a514db78020646a55a59288.
        // Startup registers the framework's real in-memory provider.
        Assert.That(registrations, Has.Length.EqualTo(1));
        Assert.That(registrations[0].Lifetime, Is.EqualTo(ServiceLifetime.Singleton));
        Assert.That(registrations[0].ImplementationType, Is.EqualTo(typeof(MemoryDistributedCache)));
        using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<IDistributedCache>();
        Assert.That(cache, Is.TypeOf<MemoryDistributedCache>());
        Assert.That(provider.GetRequiredService<IDistributedCache>(), Is.SameAs(cache));
        TestContext.Out.WriteLine("Resolved actual Startup cache: " + cache.GetType().AssemblyQualifiedName);
    }
}
