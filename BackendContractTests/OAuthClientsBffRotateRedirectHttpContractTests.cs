using System.Text;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private const string RotationStart = "/openidc/api/clients/Client.A-01/secret";

    private async Task AssertRotationRedirects(int status, string body,
        (int Port, string Path, string Method, bool Auth)[] expected)
    {
        // A retained, append-only stub journal makes repeated synthetic POST effects observable.
        // It contains only method/port/path, never cookies, tokens or request headers.
        var directory = Path.GetDirectoryName(Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_CONFIG"))!;
        var journal = Path.Combine(directory, "rotation-effects-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var handler = redirect!;
        redirect = async ctx => {
            if (ctx.Request.Method == "POST")
                await File.AppendAllTextAsync(journal, System.Text.Json.JsonSerializer.Serialize(new {
                    Port = ctx.Connection.LocalPort, Path = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget,
                    Method = ctx.Request.Method }) + "\n", Encoding.UTF8);
            await handler(ctx);
        };
        var csrf = await Context("withToken");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Rotate("withToken", "Client.A-01", csrf.Token, csrf.Cookie,
            new StringContent("{must-not-forward", Encoding.UTF8, "application/json"));
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(body));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        Assert.That(response.Headers.CacheControl, Is.Null);
        var requests = seen.ToArray(); Assert.That(requests.Length, Is.EqualTo(expected.Length));
        for (var i = 0; i < expected.Length; i++)
        {
            var actual = requests[i]; var item = expected[i];
            Assert.That((actual.Port,actual.Path,actual.Method), Is.EqualTo((item.Port,item.Path,item.Method)), $"hop {i}");
            Assert.That(actual.Authorization, Is.EqualTo(item.Auth ? "Bearer " + OAuthClientsBffPreparationTests.AccessToken : ""));
            Assert.That(actual.Cookie, Is.Empty); Assert.That(actual.Csrf, Is.Empty); Assert.That(actual.Body, Is.Empty);
            Assert.That(Guid.TryParse(actual.Trace, out _), Is.True); Assert.That(actual.Trace, Is.EqualTo(requests[0].Trace));
        }
        var effects = expected.Where(x => x.Method == "POST").Select(x => System.Text.Json.JsonSerializer.Serialize(new { x.Port,x.Path,x.Method })).ToArray();
        Assert.That(await File.ReadAllLinesAsync(journal), Is.EqualTo(effects), "Exact retained synthetic POST effects, including retries");
        TestContext.AddTestAttachment(journal, "Synthetic upstream POST effects");
    }

    [TestCase(301,false),TestCase(302,false),TestCase(303,false),TestCase(307,false),TestCase(308,false),
     TestCase(301,true),TestCase(302,true),TestCase(303,true),TestCase(307,true),TestCase(308,true),
     Category("OAuthClientsBffRotateRedirectHttp")]
    public async Task RotationRedirectStatusControlsMethodAndStripsSavedToken(int status, bool otherOrigin)
    {
        var port = new Uri(upstreamUrl).Port;
        redirect = ctx => ctx.Request.Path == RotationStart
            ? RedirectReply(ctx,status,"intermediate",otherOrigin ? redirectOrigin + "/rotated?owned=1" : "../rotated?owned=1")
            : RedirectReply(ctx,201,"synthetic rotation é😀");
        await AssertRotationRedirects(201,"synthetic rotation é😀",[
            (port,RotationStart,"POST",true),
            (otherOrigin ? new Uri(redirectOrigin).Port : port,otherOrigin ? "/rotated?owned=1" : "/openidc/api/clients/rotated?owned=1",status is 307 or 308 ? "POST" : "GET",false)]);
    }

    [TestCase(302,400,1),TestCase(307,400,1),TestCase(302,503,10),TestCase(307,503,10),Category("OAuthClientsBffRotateRedirectHttp")]
    public async Task RotationRedirectRetriesRestartAuthenticatedPostAndRepeatOnlyPostEffects(int redirectStatus,int terminal,int attempts)
    {
        redirect = ctx => ctx.Request.Path == RotationStart ? RedirectReply(ctx,redirectStatus,"intermediate","/terminal") : RedirectReply(ctx,terminal,"terminal rotation");
        var port = new Uri(upstreamUrl).Port;
        await AssertRotationRedirects(terminal,"terminal rotation",Enumerable.Range(0,attempts).SelectMany(_ => new[] {
            (port,RotationStart,"POST",true),(port,"/terminal",redirectStatus == 307 ? "POST" : "GET",false) }).ToArray());
    }

    [TestCase(300,"/not-followed"),TestCase(302,null),Category("OAuthClientsBffRotateRedirectHttp")]
    public async Task RotationUnfollowedRedirectRetainsBodyAndRepeatsOriginalPost(int status,string? location)
    {
        redirect = ctx => RedirectReply(ctx,status,"unfollowed rotation",location);
        await AssertRotationRedirects(status,"unfollowed rotation",Enumerable.Range(0,10).Select(_ => (new Uri(upstreamUrl).Port,RotationStart,"POST",true)).ToArray());
    }

    [Test,Category("OAuthClientsBffRotateRedirectHttp")]
    public async Task RotationPreservingRedirectLimitRecordsAllRepeatedPostEffects()
    {
        redirect = ctx => {
            var hop = ctx.Request.Path == RotationStart ? 0 : int.Parse(ctx.Request.Path.Value!["/rotation-hop/".Length..],System.Globalization.CultureInfo.InvariantCulture);
            return RedirectReply(ctx,307,$"rotation hop {hop}",$"/rotation-hop/{hop+1}"); };
        var port = new Uri(upstreamUrl).Port;
        await AssertRotationRedirects(307,"rotation hop 50",Enumerable.Range(0,10).SelectMany(_ => Enumerable.Range(0,51).Select(hop =>
            (port,hop == 0 ? RotationStart : $"/rotation-hop/{hop}","POST",hop == 0))).ToArray());
    }

    [Test,Category("OAuthClientsBffRotateRedirectHttp")]
    public async Task RotationMixedRedirectsPreserveCurrentMethodAfterConversionToGet()
    {
        redirect = ctx => ctx.Request.Path.Value switch {
            RotationStart => RedirectReply(ctx,307,"one","/preserved?first=1"),
            "/preserved" => RedirectReply(ctx,303,"two",redirectOrigin + "/converted?second=2"),
            "/converted" => RedirectReply(ctx,308,"three","/final"),
            _ => RedirectReply(ctx,200,"mixed rotation") };
        var port = new Uri(upstreamUrl).Port; var other = new Uri(redirectOrigin).Port;
        await AssertRotationRedirects(200,"mixed rotation",[(port,RotationStart,"POST",true),(port,"/preserved?first=1","POST",false),
            (other,"/converted?second=2","GET",false),(other,"/final?second=2","GET",false)]);
    }
}
