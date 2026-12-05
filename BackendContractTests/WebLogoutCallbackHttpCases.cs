// Separate partial, same real selected host and unchanged store oracle.
using System.Net;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class WebLogoutHttpContractTests
{
    [TestCase(null,"local")][TestCase("admin","local")][TestCase("member","anything")]
    [TestCase("expired","local")][TestCase("malformed","local")]
    public async Task CallbackLogoutOnlyRedirectsWithoutClearingCookie(string? identity,string provider)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"/callback/logout/"+provider+"?returnUrl=https%3A%2F%2Foutside.example.test%2F&state=unused");
        if(Auth(identity) is {} auth)request.Headers.TryAddWithoutValidation("Cookie",authName+"="+auth);
        using var response=await client.SendAsync(request);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));Assert.That(response.Headers.Location?.OriginalString,Is.EqualTo("/"));
        Assert.That(await response.Content.ReadAsByteArrayAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);Assert.That(response.Headers.CacheControl,Is.Null);
        await Logged(identity,identity is "admin" or "member");await State();
    }
    [Test]public async Task CallbackLogoutIgnoresAntiforgeryAndPreservesSavedTicket()
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"/CALLBACK/LOGOUT/other/");request.Headers.TryAddWithoutValidation("Cookie",authName+"="+Auth("admin"));request.Headers.TryAddWithoutValidation("RequestVerificationToken","invalid");
        using var response=await client.SendAsync(request);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));Assert.That(response.Headers.Location?.OriginalString,Is.EqualTo("/"));Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);await Logged("admin",true);await State();
    }
    [Test]public async Task CallbackLogoutPostIsNotAnAlternateSignout()
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"/callback/logout/local");request.Headers.TryAddWithoutValidation("Cookie",authName+"="+Auth("admin"));
        using var response=await client.SendAsync(request);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NotFound));Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);await Logged("admin",true);await State();
    }
}
