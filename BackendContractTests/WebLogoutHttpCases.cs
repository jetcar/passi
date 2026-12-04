// Frozen .NET/Rust24 evidence: webapp-logout-parity-9ba6a2848ac64486ba8e5f1a9188ac77.
using System.Net;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class WebLogoutHttpContractTests
{
    [TestCase(null,"/")][TestCase("/news?sort=recent","/news?sort=recent")]
    [TestCase("https://outside.example.test/","/")][TestCase("//outside.example.test/","/")]
    [TestCase("\\outside.example.test","/")][TestCase("~/news","/news")]
    public async Task LogoutSanitizesReturnUrlAndOnlyClearsBrowserCookie(string? returnUrl,string location)
    {
        await Logged("admin",true);var pair=await Pair("admin");
        var path="/logout"+(returnUrl==null?"":"?returnUrl="+Uri.EscapeDataString(returnUrl));
        using(var response=await Post(path,"admin",pair))await SignedOut(response,location);
        // Simulate applying cookie deletion by omitting it in a fresh manual request.
        await Logged(null,false);
        // Server-side ticket revocation is absent: retained old protected cookie works.
        await Logged("admin",true);
    }
    [TestCase(null)][TestCase("member")][TestCase("expired")][TestCase("malformed")]
    public async Task AnonymousOrNonAdminLogoutRequiresOnlyMatchingCsrf(string? identity)
    {var pair=await Pair(identity);using(var response=await Post("/logout",identity,pair))await SignedOut(response,"/");await Logged(null,false);}

    [TestCase("missingHeader")][TestCase("missingCookie")][TestCase("tampered")][TestCase("identityMismatch")]
    public async Task RejectedCsrfKeepsOriginalCookieUsable(string mode)
    {
        var pair=await Pair(mode=="identityMismatch"?null:"admin");
        using var response=await Post("/logout","admin",pair,mode);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(await response.Content.ReadAsByteArrayAsync(),Is.Empty);
        Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);
        await Logged("admin",true);await State();
    }
    [Test]public async Task RepeatedLogoutAndFormTokenRemainLocal()
    {
        var pair=await Pair("admin");using(var first=await Post("/logout","admin",pair))await SignedOut(first,"/");
        using(var repeat=await Post("/logout","admin",pair))await SignedOut(repeat,"/");
        var anonymous=await Pair(null);
        using var request=new HttpRequestMessage(HttpMethod.Post,"/logout"){Content=new FormUrlEncodedContent(new Dictionary<string,string>{{"__RequestVerificationToken",anonymous.Token},{"returnUrl","/news"}})};
        request.Headers.TryAddWithoutValidation("Cookie",anonymous.Cookie);using var response=await client.SendAsync(request);await SignedOut(response,"/news");
    }
    [TestCase("GET")][TestCase("PUT")]
    public async Task WrongLogoutMethodDoesNotSignOut(string method)
    {
        using var request=new HttpRequestMessage(new HttpMethod(method),"/logout");request.Headers.TryAddWithoutValidation("Cookie",authName+"="+Auth("admin"));
        using var response=await client.SendAsync(request);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NotFound));Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);await Logged("admin",true);await State();
    }
    private async Task<HttpResponseMessage> Post(string path,string? identity,(string Token,string Cookie) pair,string mode="valid")
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,path);var cookies=new List<string>();if(Auth(identity) is {} auth)cookies.Add(authName+"="+auth);if(mode!="missingCookie")cookies.Add(pair.Cookie);
        if(cookies.Count>0)request.Headers.TryAddWithoutValidation("Cookie",string.Join("; ",cookies));if(mode!="missingHeader")request.Headers.TryAddWithoutValidation("RequestVerificationToken",mode=="tampered"?"invalid":pair.Token);
        return await client.SendAsync(request);
    }
    private async Task SignedOut(HttpResponseMessage response,string location)
    {
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));Assert.That(response.Headers.Location?.OriginalString,Is.EqualTo(location));Assert.That(await response.Content.ReadAsByteArrayAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);
        Assert.That(response.Headers.GetValues("Set-Cookie").ToArray(),Is.EqualTo(new[]{authName+"=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly"}));
        Assert.That(response.Headers.CacheControl?.ToString(),Is.EqualTo("no-store, no-cache"));Assert.That(response.Headers.Pragma.ToString(),Is.EqualTo("no-cache"));Assert.That(response.Content.Headers.Expires,Is.EqualTo(DateTimeOffset.UnixEpoch));await State();
    }
}

