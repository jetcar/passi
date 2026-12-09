// HTTP status/header oracles must pass .NET reference before Rust implementation.
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Distributed;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class WebLoginLifecycleHttpContractTests
{
    private async Task<Login> Begin(HttpClient browser,string? returnUrl="/owned-login?x=1")
    {
        using var response=await browser.GetAsync("/login"+(returnUrl==null?"":"?returnUrl="+Uri.EscapeDataString(returnUrl)));
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Found));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
        var location=response.Headers.Location!;Assert.That(location.GetLeftPart(UriPartial.Authority),Is.EqualTo(upstream.GetLeftPart(UriPartial.Authority)));Assert.That(location.AbsolutePath,Is.EqualTo("/openidc/authorize"));
        var q=QueryHelpers.ParseQuery(location.Query);Assert.That(q.Keys,Is.EquivalentTo(new[]{"client_id","redirect_uri","response_type","scope","state","nonce","code_challenge","code_challenge_method"}));
        var state=q["state"].ToString();var nonce=q["nonce"].ToString();var challenge=q["code_challenge"].ToString();
        Assert.That(state,Does.Match("^[A-Za-z0-9_-]{43}$"));Assert.That(nonce,Does.Match("^[A-Za-z0-9_-]{43}$"));Assert.That(challenge,Does.Match("^[A-Za-z0-9_-]{43}$"));
        var expectedReturn=returnUrl is null || returnUrl.StartsWith("http",StringComparison.Ordinal) || returnUrl.StartsWith("//",StringComparison.Ordinal)?"/":returnUrl;
        var redirect=address.GetLeftPart(UriPartial.Authority)+"/callback/login/local";
        var login=new Login(state,nonce,challenge,expectedReturn,redirect);Assert.That(owned.TryAdd(state,login),Is.True);
        Assert.That(q["client_id"].ToString(),Is.EqualTo("web-login-"+env.Run));Assert.That(q["redirect_uri"].ToString(),Is.EqualTo(redirect));Assert.That(q["response_type"].ToString(),Is.EqualTo("code"));Assert.That(q["scope"].ToString(),Is.EqualTo("openid profile email"));Assert.That(q["code_challenge_method"].ToString(),Is.EqualTo("S256"));
        return login;
    }
    private Plan Configure(Login login,string mode="normal")
    {
        var code="code-"+Guid.NewGuid().ToString("N");var session=Guid.NewGuid().ToString();
        var payload=new Dictionary<string,object>{{"sub","owned-sub"},{"sessionId",session},{ClaimTypes.Name,"owned-name"},{ClaimTypes.Email,"owned@example.test"},{"nonce","token-nonce-not-cache"},{"iss","synthetic-untrusted-issuer"},{"exp",mode=="unsigned"?1:4102444800L}};
        if(mode!="missing-thumb")payload.Add("Thumbprint","owned-thumb");
        var input=B64(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{alg=mode=="unsigned"?"none":"RS256",typ="JWT"})))+"."+B64(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        var jwt=input+"."+(mode=="unsigned"?"":B64(proofKey.SignData(Encoding.ASCII.GetBytes(input),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1)));
        var data=mode=="wrong-signature"?"wrong-"+login.Nonce:mode=="token-nonce"?"token-nonce-not-cache":login.Nonce;
        var signature=Convert.ToBase64String(proofKey.SignData(Encoding.ASCII.GetBytes(data),HashAlgorithmName.SHA512,RSASignaturePadding.Pkcs1));
        var cert=mode=="bad-cert"?Convert.ToBase64String(new byte[]{1,2,3}):Convert.ToBase64String(proofCertificate.RawData);
        var plan=new Plan(login,code,session,mode,jwt,cert,signature);plans.Add(code,plan);return plan;
    }
    private Task<HttpResponseMessage> Callback(HttpClient browser,Plan p,string? state=null,string? code=null)=>browser.GetAsync("/callback/login/arbitrary?code="+Uri.EscapeDataString(code??p.Code)+"&state="+Uri.EscapeDataString(state??p.Login.State));
    private static async Task Failure(HttpResponseMessage response)
    {
        // Bare Kestrel unhandled exception response, freeze exact reference first.
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Headers.Location,Is.Null);
        Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);
    }
    private async Task Success(HttpClient browser,Plan p)
    {
        var before=DateTimeOffset.UtcNow;using var response=await Callback(browser,p);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Found));Assert.That(response.Headers.Location!.OriginalString,Is.EqualTo(p.Login.Return));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
        Assert.That(response.Headers.GetValues("Set-Cookie").Any(v=>v.StartsWith(cookieName+"=",StringComparison.Ordinal)),Is.True);

        using var logged=await browser.GetAsync("/api/userloggedin");Assert.That(logged.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await logged.Content.ReadAsStringAsync(),Is.EqualTo("true"));
        using var info=await browser.GetAsync("/api/userinfo");Assert.That(info.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(info.Content.Headers.ContentType!.ToString(),Is.EqualTo("application/json; charset=utf-8"));
        using var actual=JsonDocument.Parse(await info.Content.ReadAsStringAsync());var expected=new List<(string,string)>();
        if(p.Mode!="session400"){expected.Add(("PublicCert",p.PublicCertificate));expected.Add(("ValidFrom",proofCertificate.NotBefore.ToShortDateString()));expected.Add(("ValidTo",proofCertificate.NotAfter.ToShortDateString()));}
        expected.AddRange(new[]{("sub","owned-sub"),("sessionId",p.Session),(ClaimTypes.Name,"owned-name"),(ClaimTypes.Email,"owned@example.test"),("nonce","token-nonce-not-cache"),("iss","synthetic-untrusted-issuer"),("exp",p.Mode=="unsigned"?"1":"4102444800"),("Thumbprint","owned-thumb"),("access_token","access-"+p.Code),("id_token",p.Jwt)});
        if(p.Mode!="no-refresh")expected.Add(("refresh_token","refresh-"+p.Code));expected.Add((ClaimTypes.Email,"owned@example.test"));expected.Add((ClaimTypes.Name,"owned-name"));expected.Add((ClaimTypes.NameIdentifier,"owned-sub"));
        Assert.That(actual.RootElement.EnumerateArray().Select(v=>(v.GetProperty("type").GetString(),v.GetProperty("value").GetString())),Is.EqualTo(expected));
        foreach(var item in actual.RootElement.EnumerateArray())Assert.That(item.EnumerateObject().Select(x=>x.Name),Is.EquivalentTo(new[]{"type","value"}));
        var ticket=NewsContextServices.Format(services).Unprotect(ReadCookie(browser));Assert.That(ticket,Is.Not.Null);Assert.That(ticket!.AuthenticationScheme,Is.EqualTo("Cookies"));Assert.That(ticket.Properties.IsPersistent,Is.True);
        Assert.That(ticket.Properties.ExpiresUtc,Is.InRange(before.AddSeconds(3599),DateTimeOffset.UtcNow.AddSeconds(3601)));
        Assert.That(ticket.Properties.GetTokens().Select(t=>(t.Name,t.Value)),Is.EquivalentTo(new[]{("access_token","access-"+p.Code),("id_token",p.Jwt),("refresh_token",p.Mode=="no-refresh"?"":"refresh-"+p.Code)}));
    }
    private void Calls(int discovery,int token,int session)
    {
        var all=receipts.ToArray();Assert.That(all.Count(r=>r.Path.StartsWith("/openidc/.well-known/",StringComparison.Ordinal)),Is.EqualTo(discovery));Assert.That(all.Count(r=>r.Path=="/openidc/token"),Is.EqualTo(token));Assert.That(all.Count(r=>r.Path.StartsWith("/passiapi/api/Auth/session?",StringComparison.Ordinal)),Is.EqualTo(session));Assert.That(all.Length,Is.EqualTo(discovery+token+session));
        foreach(var r in all){Assert.That(r.Authorization,Is.Empty);Assert.That(r.Trace,Is.Not.Empty);Assert.That(r.ContentType,Is.EqualTo(r.Method=="POST"?"application/x-www-form-urlencoded":""));}
    }
    [Test] public async Task LoginProofCookieThenSequentialReplay()
    {using var b=Browser();var l=await Begin(b);var p=Configure(l);await Success(b,p);using var replay=await Callback(b,p);await Failure(replay);Calls(1,1,1);}
    [TestCase("no-refresh"),TestCase("session400"),TestCase("unsigned")]
    public async Task SourceSuccessVariants(string mode){using var b=Browser();var p=Configure(await Begin(b),mode);await Success(b,p);Calls(1,1,1);}
    [Test] public async Task IndependentStatesCanFinishOutOfOrder()
    {using var a=Browser();using var b=Browser();var first=Configure(await Begin(a));var second=Configure(await Begin(b));Assert.That(first.Login.Nonce,Is.Not.EqualTo(second.Login.Nonce));await Success(b,second);await Success(a,first);Calls(2,2,2);}
    [Test] public async Task OtherBrowserCanRedeemOwnedState()
    {using var a=Browser();using var b=Browser();var p=Configure(await Begin(a));await Success(b,p);using var r=await a.GetAsync("/api/userloggedin");Assert.That(await r.Content.ReadAsStringAsync(),Is.EqualTo("false"));Calls(1,1,1);}
    [TestCase(null),TestCase("https://unowned.invalid/path"),TestCase("//unowned.invalid/path")]
    public async Task UnsafeReturnRedirectsToLocalRoot(string? value){using var b=Browser();await Success(b,Configure(await Begin(b,value)));Calls(1,1,1);}
    [TestCase("400"),TestCase("missing")]
    public async Task DiscoveryFailureStopsBeforeToken(string mode){discoveryMode=mode;using var b=Browser();using var response=await b.GetAsync("/login");await Failure(response);Calls(1,0,0);}
    [TestCase("missing"),TestCase("unknown")]
    public async Task InvalidStateStopsBeforeProvider(string variant)
    {
        using var b=Browser();string query="";
        if(variant=="unknown")query="&state=unknown-"+Guid.NewGuid().ToString("N");

        using var r=await b.GetAsync("/callback/login/local?code=unused"+query);await Failure(r);Calls(0,0,0);
    }
    [TestCase("missing-code"),TestCase("token400"),TestCase("malformed"),TestCase("missing-id"),TestCase("missing-thumb"),TestCase("wrong-signature"),TestCase("bad-cert"),TestCase("token-nonce")]
    public async Task FailureOrderingBeforeCookieIssuance(string mode)
    {
        using var b=Browser();var l=await Begin(b);var p=Configure(l,mode);
        using var r=await Callback(b,p,code:mode=="missing-code"?"":null);await Failure(r);
        var token=mode is "missing-code"?0:1;var session=mode is "wrong-signature" or "bad-cert" or "token-nonce"?1:0;Calls(1,token,session);
        // Source-derived: failures before successful proof leave this SAME state
        // reusable. A new owned provider code avoids conflating code replay.
        var retry=Configure(l);
        await Success(b,retry);
        Calls(1,token+1,session+1);
    }
}



