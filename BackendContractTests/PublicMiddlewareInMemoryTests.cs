using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using NUnit.Framework;
using Services;

namespace BackendContractTests;

// Supplemental UTF-16 middleware characterization, NOT black-box wire compatibility.
// Arbitrary Unicode header strings bypass HTTP/1.1 wire encoding in TestServer.
[TestFixture, Category("PublicMiddlewareInMemory")]
public sealed class PublicMiddlewareInMemoryTests
{
    public static IEnumerable<TestCaseData> UnicodeCases() => PublicHttpContractTests.ReadFixture().CorrelationCases
        .Where(c => c.InputValues != null && c.InputValues.Any(v => v.Any(ch => ch > 127)))
        .Select(c => new TestCaseData(c).SetName("InMemory-" + c.Id));

    [TestCaseSource(nameof(UnicodeCases))]
    public async Task UnicodeValidationWithoutHttpTransport(PublicHttpContractTests.CorrelationCase c)
    {
        using var server = new TestServer(new WebHostBuilder().Configure(app =>
        {
            app.UseMiddleware<CorrelationIdMiddleware>();
            app.Run(context => { context.Response.StatusCode = 200; return Task.CompletedTask; });
        }));
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", c.InputValues!);
        using var response = await client.SendAsync(request);
        PublicHttpContractTests.AssertCorrelation(response, c.Expected, c.InputValues![0]);
    }

    [TestCase("http://example.test:5088/")]
    [TestCase("http://127.0.0.1/")]
    [TestCase("https://127.0.0.1:5088/")]
    [TestCase("http://127.0.0.1:5088/passiapi/")]
    [TestCase("http://user:password@127.0.0.1:5088/")]
    [TestCase("http://127.0.0.1:5088/?redirect=example.test")]
    public void ExternalTargetGuardRejectsUnsafeOrAmbiguousBases(string address) =>
        Assert.Throws<InvalidOperationException>(() => PublicHttpContractTests.ValidateBaseUrl(address));
}
