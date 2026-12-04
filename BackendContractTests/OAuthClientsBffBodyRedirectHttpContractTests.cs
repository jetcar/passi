using System.Text;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private const string RedirectRawJson = "{ \"name\":\"é😀\", \"n\":1e+02, \"name\":\"\\u0061\" }";

    private async Task AssertBodyRedirects(bool update, int status, string body,
        (int Port,string Path,string Method,bool Auth,bool Body)[] expected)
    {
        var directory = Path.GetDirectoryName(Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_CONFIG"))!;
        var journal = Path.Combine(directory,"body-redirect-effects-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var handler = redirect!;
        redirect = async ctx => {
            var actual = seen.Last();
            await File.AppendAllTextAsync(journal,System.Text.Json.JsonSerializer.Serialize(new {
                actual.Port,actual.Path,actual.Method,actual.ContentType,Base64Body=Convert.ToBase64String(actual.Bytes) }) + "\n",Encoding.UTF8);
            await handler(ctx);
        };
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var response = await CreateClient("withToken"," \n" + RedirectRawJson + "\t ",updateId:update ? "Client.A-01" : null);
        Assert.That(timer.Elapsed,Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That((int)response.StatusCode,Is.EqualTo(status));
        Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo(body));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
        Assert.That(response.Headers.CacheControl,Is.Null);
        var requests = seen.ToArray(); Assert.That(requests.Length,Is.EqualTo(expected.Length));
        for(var i=0;i<expected.Length;i++)
        {
            var actual=requests[i]; var item=expected[i];
            Assert.That((actual.Port,actual.Path,actual.Method),Is.EqualTo((item.Port,item.Path,item.Method)),$"hop {i}");
            Assert.That(actual.Authorization,Is.EqualTo(item.Auth ? "Bearer " + OAuthClientsBffPreparationTests.AccessToken : ""));
            Assert.That(actual.Cookie,Is.Empty); Assert.That(actual.Csrf,Is.Empty);
            Assert.That(actual.ContentType,Is.EqualTo(item.Body ? "application/json; charset=utf-8" : ""),$"content type hop {i}");
            Assert.That(actual.Bytes,Is.EqualTo(Encoding.UTF8.GetBytes(item.Body ? RedirectRawJson : "")),$"bytes hop {i}");
            Assert.That(Guid.TryParse(actual.Trace,out _),Is.True); Assert.That(actual.Trace,Is.EqualTo(requests[0].Trace));
        }
        var effects=expected.Select(x=>System.Text.Json.JsonSerializer.Serialize(new {
            x.Port,x.Path,x.Method,ContentType=x.Body ? "application/json; charset=utf-8" : "",
            Base64Body=Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Body ? RedirectRawJson : "")) })).ToArray();
        Assert.That(await File.ReadAllLinesAsync(journal),Is.EqualTo(effects),"Exact retained synthetic request receipts");
        TestContext.AddTestAttachment(journal,"Synthetic body-bearing redirect receipts");
    }

    [TestCase(false,301,false),TestCase(false,302,false),TestCase(false,303,false),TestCase(false,307,false),TestCase(false,308,false),
     TestCase(true,301,false),TestCase(true,302,false),TestCase(true,303,false),TestCase(true,307,false),TestCase(true,308,false),
     TestCase(false,301,true),TestCase(false,307,true),TestCase(true,301,true),TestCase(true,307,true),Category("OAuthClientsBffBodyRedirectHttp")]
    public async Task BodyRedirectPreservesRawBytesUnlessMethodConvertsToGet(bool update,int status,bool otherOrigin)
    {
        var start=update ? "/openidc/api/clients/Client.A-01" : "/openidc/api/clients";
        var method=update ? "PUT" : "POST";
        var converted=status==303 || (!update && status is 301 or 302);
        redirect=ctx=>ctx.Request.Path==start ? RedirectReply(ctx,status,"intermediate",otherOrigin ? redirectOrigin+"/body-final?owned=1" : "/body-final?owned=1") : RedirectReply(ctx,201,"body redirect é😀");
        var port=new Uri(upstreamUrl).Port;
        await AssertBodyRedirects(update,201,"body redirect é😀",[(port,start,method,true,true),
            (otherOrigin ? new Uri(redirectOrigin).Port : port,"/body-final?owned=1",converted ? "GET" : method,false,!converted)]);
    }

    [TestCase(false,302,503,10),TestCase(false,307,503,10),TestCase(true,302,503,10),TestCase(true,307,503,10),
     TestCase(false,303,400,1),TestCase(true,303,400,1),Category("OAuthClientsBffBodyRedirectHttp")]
    public async Task BodyRedirectRetriesRestoreOriginalMethodBodyAndSavedToken(bool update,int redirectStatus,int terminal,int attempts)
    {
        var start=update ? "/openidc/api/clients/Client.A-01" : "/openidc/api/clients";
        var method=update ? "PUT" : "POST";
        var converted=redirectStatus==303 || (!update && redirectStatus==302);
        redirect=ctx=>ctx.Request.Path==start ? RedirectReply(ctx,redirectStatus,"intermediate","/body-terminal") : RedirectReply(ctx,terminal,"terminal body redirect");
        var port=new Uri(upstreamUrl).Port;
        await AssertBodyRedirects(update,terminal,"terminal body redirect",Enumerable.Range(0,attempts).SelectMany(_=>new[] {
            (port,start,method,true,true),(port,"/body-terminal",converted ? "GET" : method,false,!converted) }).ToArray());
    }

    [TestCase(false),TestCase(true),Category("OAuthClientsBffBodyRedirectHttp")]
    public async Task BodyRedirectRebuildsOriginalBodyWhenAlreadyGetRedirectsAgain(bool update)
    {
        var start=update ? "/openidc/api/clients/Client.A-01" : "/openidc/api/clients";
        var method=update ? "PUT" : "POST";
        redirect=ctx=>ctx.Request.Path.Value switch {
            var path when path==start=>RedirectReply(ctx,307,"one","/body-preserved?first=1"),
            "/body-preserved"=>RedirectReply(ctx,303,"two",redirectOrigin+"/body-converted?second=2"),
            "/body-converted"=>RedirectReply(ctx,308,"three","/body-final"),
            _=>RedirectReply(ctx,200,"mixed body redirect") };
        var port=new Uri(upstreamUrl).Port; var other=new Uri(redirectOrigin).Port;
        await AssertBodyRedirects(update,200,"mixed body redirect",[(port,start,method,true,true),(port,"/body-preserved?first=1",method,false,true),
            (other,"/body-converted?second=2","GET",false,false),(other,"/body-final?second=2","GET",false,true)]);
    }
}
