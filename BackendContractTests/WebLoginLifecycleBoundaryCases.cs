// Additional shared boundaries; establish .NET behavior before Rust changes.
// Harness hook: after token dictionary initialized, call ApplyBoundaryTokenFields(p,token).
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class WebLoginLifecycleHttpContractTests
{
    private readonly Dictionary<string,object?> boundaryExpiry=new();
    private void ApplyBoundaryTokenFields(Plan p,Dictionary<string,object> token)
    {if(boundaryExpiry.TryGetValue(p.Code,out var value))token["expires_in"]=value!;}
    private Plan BoundaryPlan(Login l,string? rename=null,int padding=0)
    {
        var p=Configure(l);
        var bytes=p.Jwt.Split('.')[1].Replace('-','+').Replace('_','/');
        bytes=bytes.PadRight((bytes.Length+3)/4*4,'=');
        var original=JsonNode.Parse(Convert.FromBase64String(bytes))!.AsObject();
        var changed=new JsonObject();
        foreach(var pair in original)changed.Add(pair.Key==rename?pair.Key.ToUpperInvariant():pair.Key,pair.Value?.DeepClone());
        if(padding!=0)changed.Add("owned_padding",new string('x',padding));
        var input=B64(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""))+"."+B64(Encoding.UTF8.GetBytes(changed.ToJsonString()));
        var jwt=input+"."+B64(proofKey.SignData(Encoding.ASCII.GetBytes(input),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
        p=p with{Jwt=jwt};plans[p.Code]=p;return p;
    }
    private AuthenticationTicket ResponseTicket(HttpResponseMessage response)
    {
        // Decode the actual wire cookie, including past-expiry tickets which a
        // real CookieContainer correctly refuses to retain.
        var http=new DefaultHttpContext();
        http.Request.Headers.Cookie=string.Join("; ",response.Headers.GetValues("Set-Cookie").Select(v=>v.Split(';')[0]).Where(v=>!v.EndsWith("=",StringComparison.Ordinal)));
        var cookie=new Microsoft.AspNetCore.Authentication.Cookies.ChunkingCookieManager().GetRequestCookie(http,cookieName);
        var ticket=NewsContextServices.Format(services).Unprotect(cookie!);
        Assert.That(ticket,Is.Not.Null);Assert.That(ticket!.AuthenticationScheme,Is.EqualTo("Cookies"));Assert.That(ticket.Properties.IsPersistent,Is.True);
        return ticket;
    }
    private static void Redirected(HttpResponseMessage response,Plan p)
    {Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Found));Assert.That(response.Headers.Location!.OriginalString,Is.EqualTo(p.Login.Return));}
    [TestCase("sub"),TestCase("sessionId"),TestCase("Thumbprint"),TestCase(ClaimTypes.Name),TestCase(ClaimTypes.Email)]
    public async Task OrdinaryIdentityLookupIgnoresClaimTypeCase(string rename)
    {
        using var b=Browser();var p=BoundaryPlan(await Begin(b),rename);
        using var response=await Callback(b,p);Redirected(response,p);
        var ticket=ResponseTicket(response);
        var expected=new List<(string,string)>{
            ("PublicCert",p.PublicCertificate),("ValidFrom",proofCertificate.NotBefore.ToShortDateString()),("ValidTo",proofCertificate.NotAfter.ToShortDateString())};
        foreach(var (type,value) in new[]{("sub","owned-sub"),("sessionId",p.Session),(ClaimTypes.Name,"owned-name"),(ClaimTypes.Email,"owned@example.test"),("nonce","token-nonce-not-cache"),("iss","synthetic-untrusted-issuer"),("exp","4102444800"),("Thumbprint","owned-thumb")})
            expected.Add((type==rename?type.ToUpperInvariant():type,value));
        expected.AddRange(new[]{("access_token","access-"+p.Code),("id_token",p.Jwt),("refresh_token","refresh-"+p.Code),(ClaimTypes.Email,"owned@example.test"),(ClaimTypes.Name,"owned-name"),(ClaimTypes.NameIdentifier,"owned-sub")});
        Assert.That(ticket.Principal.Claims.Select(c=>(c.Type,c.Value)),Is.EqualTo(expected));
        using var info=await b.GetAsync("/api/userinfo");Assert.That(info.StatusCode,Is.EqualTo(HttpStatusCode.OK));
        using var json=JsonDocument.Parse(await info.Content.ReadAsStringAsync());
        Assert.That(json.RootElement.EnumerateArray().Select(c=>(c.GetProperty("type").GetString(),c.GetProperty("value").GetString())),Is.EqualTo(expected));
        Calls(1,1,1);
    }
    [TestCase("null",3600L),TestCase("max",2147483647L),TestCase("min",-2147483648L)]
    public async Task TokenExpiryNullAndInt32Boundaries(string variant,long seconds)
    {
        using var b=Browser();var p=Configure(await Begin(b));boundaryExpiry[p.Code]=variant=="null"?null:seconds;
        var before=DateTimeOffset.UtcNow;using var response=await Callback(b,p);Redirected(response,p);
        var ticket=ResponseTicket(response);
        Assert.That(ticket.Properties.ExpiresUtc,Is.InRange(before.AddSeconds(seconds-1),DateTimeOffset.UtcNow.AddSeconds(seconds+1)));
        Assert.That(ticket.Properties.GetTokenValue("access_token"),Is.EqualTo("access-"+p.Code));
        Assert.That(ticket.Properties.GetTokenValue("id_token"),Is.EqualTo(p.Jwt));
        Assert.That(ticket.Properties.GetTokenValue("refresh_token"),Is.EqualTo("refresh-"+p.Code));
        // Even a past-expiry successful sign-in consumes this state.
        using var replay=await Callback(b,p);await Failure(replay);Calls(1,1,1);
    }
    [TestCase(2147483648L),TestCase(-2147483649L)]
    public async Task TokenExpiryOutsideInt32FailsBeforeSessionAndCanRetry(long seconds)
    {
        using var b=Browser();var login=await Begin(b);var p=Configure(login);boundaryExpiry[p.Code]=seconds;
        using var response=await Callback(b,p);await Failure(response);Calls(1,1,0);
        await Success(b,Configure(login));Calls(1,2,1);
    }
    [Test] public async Task SmallerFreshLoginDeletesOnlyReceivedSurplusCookieChunks()
    {
        using var b=Browser();var large=BoundaryPlan(await Begin(b),padding:3000);
        using var first=await Callback(b,large);Redirected(first,large);var ticket=ResponseTicket(first);
        Assert.That(ticket.Principal.FindFirst("owned_padding")!.Value,Is.EqualTo(new string('x',3000)));
        var oldHeader=first.Headers.GetValues("Set-Cookie").ToArray();
        var oldChunks=oldHeader.Select(v=>v.Split('=')[0]).Where(n=>n.StartsWith(cookieName+"C",StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        Assert.That(oldChunks.Count,Is.GreaterThan(1));
        var small=Configure(await Begin(b));using var second=await Callback(b,small);Redirected(second,small);ResponseTicket(second);
        var headers=second.Headers.GetValues("Set-Cookie").ToArray();
        var liveChunks=headers.Where(v=>!v.StartsWith(v.Split('=')[0]+"=;",StringComparison.Ordinal)).Select(v=>v.Split('=')[0]).Where(n=>n.StartsWith(cookieName+"C",StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var surplus=oldChunks.Except(liveChunks).ToArray();Assert.That(surplus,Is.Not.Empty);
        var deleted=headers.Where(v=>v.Split(';')[0].EndsWith("=",StringComparison.Ordinal)).ToArray();
        Assert.That(deleted.Select(v=>v.Split('=')[0]),Is.EquivalentTo(surplus));
        foreach(var value in deleted){Assert.That(value,Does.Contain("expires=Thu, 01 Jan 1970 00:00:00 GMT"));Assert.That(value,Does.Contain("path=/"));}
        Assert.That(NewsContextServices.Format(services).Unprotect(ReadCookie(b))!.Properties.GetTokenValue("id_token"),Is.EqualTo(small.Jwt));
        Calls(2,2,2);
    }
}

