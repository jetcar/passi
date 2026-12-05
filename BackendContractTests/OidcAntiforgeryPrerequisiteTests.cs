using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Razor.Compilation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using OpenIDC.Controllers;

namespace BackendContractTests;

// .NET-only prerequisite research, deliberately outside every shared API category.
// GET renders the real view; logout POST and token fabrication are never performed.
[TestFixture, NonParallelizable, Category("OidcAntiforgeryPrerequisite")]
public sealed class OidcAntiforgeryPrerequisiteTests
{
    [Test]
    public async Task RealLogoutViewCannotIssueTokenWithoutIdentityRegistration()
    {
        var fixturePath = Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG");
        if (string.IsNullOrEmpty(fixturePath)) Assert.Ignore("Explicit synthetic OIDC fixture required.");
        Assert.That(Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL"), Is.Null.Or.Empty, "This is .NET-only prerequisite research.");
        using var fixture = JsonDocument.Parse(File.ReadAllText(fixturePath!));
        var issuer = fixture.RootElement.GetProperty("issuer").GetString()!;
        var authority = new Uri(issuer);
        Assert.That(authority.Scheme, Is.EqualTo("http"));
        Assert.That(authority.Host, Is.EqualTo("127.0.0.1"));
        using var rsa = RSA.Create(); rsa.ImportFromPem(fixture.RootElement.GetProperty("privateKeyPem").GetString());
        var key = new RsaSecurityKey(rsa) { KeyId = fixture.RootElement.GetProperty("keyId").GetString() };
        var evidence = Path.Combine(Path.GetDirectoryName(fixturePath!)!, "antiforgery-prerequisite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        var keys = Directory.CreateDirectory(Path.Combine(evidence, "data-protection-keys"));
        var logs = new CaptureLogs();
        var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AppSetting:IdentityUrlBase"] = issuer[..^8] }).Build()) { PrefferAppsettingFile = true };
        using var host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureLogging(logging => logging.AddProvider(logs)).ConfigureServices(services =>
        {
            services.AddDataProtection().PersistKeysToFileSystem(keys);
            services.AddAntiforgery();
            services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                .ConfigureApplicationPartManager(parts =>
                {
                    parts.ApplicationParts.Clear();
                    var assembly = typeof(AuthorizationController).Assembly;
                    foreach (var part in ApplicationPartFactory.GetApplicationPartFactory(assembly).GetApplicationParts(assembly)) parts.ApplicationParts.Add(part);
                    parts.FeatureProviders.Add(new OnlyAuthorizationController());
                }).AddControllersAsServices();
            services.AddRazorPages();
            // UserInfo/logout GET do not use these repository/transport dependencies.
            services.AddScoped(_ => new AuthorizationController(null!, null!, null!, null!, settings));
            services.AddAuthentication("Bearer").AddJwtBearer("Bearer", options =>
            {
                options.Authority = issuer; options.RequireHttpsMetadata = false;
                options.TokenValidationParameters = new TokenValidationParameters { ValidateAudience = false, ValidateIssuer = true, ValidIssuer = issuer, IssuerSigningKey = key, ValidateIssuerSigningKey = true };
            });
            services.AddAuthorization();
        }).Configure(app => app.Map("/openidc", branch =>
        {
            branch.UseRouting(); branch.UseAuthentication(); branch.UseAuthorization(); branch.UseEndpoints(endpoints => endpoints.MapControllers());
        })).Build();
        await host.StartAsync();
        try
        {
            var views = new ViewsFeature();
            host.Services.GetRequiredService<ApplicationPartManager>().PopulateFeature(views);
            var compiled = views.ViewDescriptors.Select(view => view.RelativePath).ToArray();
            File.WriteAllText(Path.Combine(evidence, "compiled-views.json"), JsonSerializer.Serialize(compiled));
            foreach (var required in new[] { "/Views/Authorization/Logout.cshtml", "/Views/Shared/_Layout.cshtml", "/Views/Shared/_LoginPartial.cshtml", "/Views/_ViewStart.cshtml" })
                Assert.That(compiled, Does.Contain(required), "Prerequisite must exercise compiled production Razor dependencies.");
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            var address = host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var response = await client.GetAsync(address + "/openidc/connect/logout");
            var body = await response.Content.ReadAsStringAsync();
            File.WriteAllText(Path.Combine(evidence, "response-body.txt"), body);
            File.WriteAllText(Path.Combine(evidence, "observation.json"), JsonSerializer.Serialize(new { status = (int)response.StatusCode, contentType = response.Content.Headers.ContentType?.ToString(), headers = response.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray()), hasFormToken = body.Contains("__RequestVerificationToken"), compiledViews = compiled.Length }));
            TestContext.Progress.WriteLine("Logout GET prerequisite observed status=" + (int)response.StatusCode + "; evidence=" + evidence);
            // Frozen only after actual HTTP observation with all required compiled views.
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(response.Content.Headers.ContentType, Is.Null);
            Assert.That(body, Is.Empty);
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(logs.Messages.Any(message => message.Contains("System.InvalidOperationException")
                && message.Contains("No service for type 'Microsoft.AspNetCore.Identity.UserManager`1[Microsoft.AspNetCore.Identity.IdentityUser]' has been registered.")), Is.True,
                "A missing-view error or an unrelated server failure does not establish this prerequisite blocker.");
        }
        finally
        {
            await host.StopAsync();
            File.WriteAllLines(Path.Combine(evidence, "server.log"), logs.Messages);
        }
    }

    private sealed class OnlyAuthorizationController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var controller in feature.Controllers.Where(c => c != typeof(AuthorizationController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(controller); }
    }

    private sealed class CaptureLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Messages);
        public void Dispose() { }
        private sealed class CaptureLogger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => messages.Enqueue(category + ": " + formatter(state, exception) + (exception == null ? "" : Environment.NewLine + exception));
        }
    }
}
