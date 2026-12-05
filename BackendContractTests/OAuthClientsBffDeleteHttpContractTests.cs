// Frozen .NET reference: oauthclients-bff-read-parity-4c3cc7dd4cf7443484ef9d3b47598a00 (25 cases).
// Reuses the existing partial fixture and ONLY its two owned loopback responders.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private const string DeleteClientId = "Owned.Delete.A-01";
    private const string DeleteStart = "/openidc/api/clients/Owned.Delete.A-01";
    private readonly HashSet<string> deleteFixtureIds = new(StringComparer.Ordinal);

    private async Task<HttpResponseMessage> DeleteClient(string? identity, string id, string? token, string? cookie,
        string? browserBody = null, bool correlation = true)
    {
        Assert.That(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION"), Is.EqualTo("fixture-owned-only"));
        Assert.That(deleteFixtureIds.Contains(id), Is.True, "Only this test's registered synthetic responder identifier is allowed");
        var uri = new Uri(upstreamUrl);
        Assert.That(uri.Scheme, Is.EqualTo("http")); Assert.That(uri.Host, Is.EqualTo("127.0.0.1")); Assert.That(uri.Port, Is.GreaterThan(1024));
        Assert.That(uri.AbsolutePath.TrimEnd('/'), Is.EqualTo("/openidc"));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/oauthclients/" + Uri.EscapeDataString(id) + "?ignored=browser");
        if (browserBody != null) request.Content = new StringContent(browserBody, Encoding.UTF8, "application/json");
        var cookies = new List<string>(); if (Auth(identity) is { } auth) cookies.Add(authCookieName + "=" + auth);
        if (cookie != null) cookies.Add(csrfCookieName + "=" + cookie);
        if (cookies.Count != 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (token != null) request.Headers.TryAddWithoutValidation("RequestVerificationToken", token);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer incoming-must-not-forward");
        request.Headers.TryAddWithoutValidation("custom_trace_id", "incoming-must-not-forward");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "oauth-bff-" + env.Run);
        var response = await client.SendAsync(request);
        if (correlation) Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("oauth-bff-" + env.Run));
        else Assert.That(response.Headers.Contains("X-Correlation-ID"), Is.False);
        Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot)); return response;
    }

    // Install after choosing plan/redirect. Captures each receipt before abort or
    // response and never deletes any file or business record. Each call retains a new journal.
    private string CaptureDeleteReceipts(string id)
    {
        deleteFixtureIds.Add(id);
        var directory = Path.GetDirectoryName(env.ConfigPath)!;
        var path = Path.Combine(directory, "delete-effects-" + Guid.NewGuid().ToString("N") + ".jsonl");
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        var prior = redirect;
        redirect = async ctx => {
            await File.AppendAllTextAsync(path, JsonSerializer.Serialize(new {
                Port = ctx.Connection.LocalPort, Path = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget,
                Method = ctx.Request.Method }) + "\n", Encoding.UTF8);
            if (prior != null) { await prior(ctx); return; }
            // Respond has already captured raw bytes and advanced Plan.Count.
            var current = plan;
            if (current.Abort) { ctx.Abort(); return; }
            ctx.Response.StatusCode = current.Statuses[Math.Min(current.Count - 1, current.Statuses.Length - 1)];
            if (current.ContentType != null) ctx.Response.ContentType = current.ContentType;
            if (ctx.Response.StatusCode != 204) await ctx.Response.WriteAsync(current.Body);
        };
        return path;
    }
    private async Task DeleteReceipts(string journal, (int Port,string Path,string Method,bool Auth)[] expected)
    {
        var actual = seen.ToArray(); Assert.That(actual.Length, Is.EqualTo(expected.Length));
        for (var i = 0; i < expected.Length; i++) {
            var row = actual[i]; var item = expected[i];
            Assert.That((row.Port,row.Path,row.Method), Is.EqualTo((item.Port,item.Path,item.Method)));
            Assert.That(row.Authorization, Is.EqualTo(item.Auth ? "Bearer " + OAuthClientsBffPreparationTests.AccessToken : ""));
            Assert.That(row.Cookie, Is.Empty); Assert.That(row.Csrf, Is.Empty); Assert.That(row.Body, Is.Empty);
            Assert.That(row.Bytes, Is.Empty); Assert.That(row.ContentType, Is.Empty);
            Assert.That(Guid.TryParse(row.Trace,out _), Is.True); Assert.That(row.Trace, Is.EqualTo(actual[0].Trace));
        }
        Assert.That(await File.ReadAllLinesAsync(journal), Is.EqualTo(expected.Select(x=>JsonSerializer.Serialize(new {x.Port,x.Path,x.Method})).ToArray()));
        TestContext.AddTestAttachment(journal,"Owned synthetic upstream receipts; not real client deletion");
    }
    private static async Task DeleteForwarded(HttpResponseMessage response,int status,string body)
    {
        Assert.That((int)response.StatusCode, Is.EqualTo(status)); Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(status==204 ? "" : body));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json")); Assert.That(response.Headers.CacheControl, Is.Null);
    }

    [TestCase(null),TestCase("malformed"),TestCase("expiredToken"),TestCase("unauthenticatedToken"),TestCase("member"),TestCase("emptyToken"),TestCase("onlyRefresh"),Category("OAuthClientsBffDeleteHttp")]
    public async Task DeleteRequiresRealAuthenticatedSavedToken(string? identity)
    {
        var journal=CaptureDeleteReceipts(DeleteClientId); var csrf=RotationCsrf(identity);
        using var response=await DeleteClient(identity,DeleteClientId,csrf.Token,csrf.Cookie,"{ignored");
        await Unauthorized(response); await DeleteReceipts(journal,[]);
    }
    [TestCase("missing"),TestCase("tampered"),TestCase("missing-cookie"),TestCase("wrong-identity"),Category("OAuthClientsBffDeleteHttp")]
    public async Task DeleteChecksCsrfBeforeForwarding(string mode)
    {
        var journal=CaptureDeleteReceipts(DeleteClientId); var csrf=RotationCsrf(mode=="wrong-identity"?"member":"withToken");
        using var response=await DeleteClient("withToken",DeleteClientId,mode=="missing"?null:mode=="tampered"?"bad":csrf.Token,mode=="missing-cookie"?null:csrf.Cookie,"{ignored");
        var raw=await response.Content.ReadAsStringAsync();Assert.That((int)response.StatusCode,Is.EqualTo(400),raw);
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
        var node=JsonNode.Parse(raw)!.AsObject();Assert.That(node["traceId"]!.GetValue<string>(),Is.Not.Empty);node.Remove("traceId");
        Assert.That(JsonNode.DeepEquals(node,new JsonObject { ["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.1",["title"]="Bad Request",["status"]=400 }),Is.True);
        await DeleteReceipts(journal,[]);
    }
    [TestCase(200,1),TestCase(204,1),TestCase(400,1),TestCase(404,10),TestCase(503,10),Category("OAuthClientsBffDeleteHttp")]
    public async Task DeletePreservesStatusAndRepeatsOnlySyntheticReceipts(int status,int attempts)
    {
        plan=new([status]," {\"deleted\":\"synthetic é😀\"} ",contentType:"text/plain");var journal=CaptureDeleteReceipts(DeleteClientId);var csrf=await Context("withToken");
        using var response=await DeleteClient("withToken",DeleteClientId,csrf.Token,csrf.Cookie,"{unbound-malformed");
        await DeleteForwarded(response,status,plan.Body);
        await DeleteReceipts(journal,Enumerable.Range(0,attempts).Select(_=>(new Uri(upstreamUrl).Port,DeleteStart,"DELETE",true)).ToArray());
    }
    [TestCase("Owned A+01:xy","Owned%20A%2B01%3Axy"),TestCase("Owned.é😀","Owned.%C3%A9%F0%9F%98%80"),Category("OAuthClientsBffDeleteHttp")]
    public async Task DeleteEscapesBoundIdentifierWithoutBody(string id,string escaped)
    {
        var journal=CaptureDeleteReceipts(id);var csrf=await Context("withToken");
        using var response=await DeleteClient("withToken",id,csrf.Token,csrf.Cookie,"{ignored");await DeleteForwarded(response,200,"[]");
        await DeleteReceipts(journal,[(new Uri(upstreamUrl).Port,"/openidc/api/clients/"+escaped,"DELETE",true)]);
    }
    [TestCase(301),TestCase(302),TestCase(303),TestCase(307),TestCase(308),Category("OAuthClientsBffDeleteHttp")]
    public async Task DeleteRedirectMethodAndTokenProjection(int status)
    {
        redirect=ctx=>ctx.Request.Path==DeleteStart?RedirectReply(ctx,status,"intermediate",redirectOrigin+"/owned-delete-result"):RedirectReply(ctx,200,"done");
        var journal=CaptureDeleteReceipts(DeleteClientId);var csrf=await Context("withToken");
        using var response=await DeleteClient("withToken",DeleteClientId,csrf.Token,csrf.Cookie,"{ignored");await DeleteForwarded(response,200,"done");
        await DeleteReceipts(journal,[(new Uri(upstreamUrl).Port,DeleteStart,"DELETE",true),(new Uri(redirectOrigin).Port,"/owned-delete-result",status==303?"GET":"DELETE",false)]);
    }
    [Test,Category("OAuthClientsBffDeleteHttp")]
    public async Task DeleteRedirectRetryRestartsOriginalAuthenticatedMethod()
    {
        redirect=ctx=>ctx.Request.Path==DeleteStart?RedirectReply(ctx,303,"intermediate","/owned-terminal"):RedirectReply(ctx,503,"terminal");
        var journal=CaptureDeleteReceipts(DeleteClientId);var csrf=await Context("withToken");
        using var response=await DeleteClient("withToken",DeleteClientId,csrf.Token,csrf.Cookie);await DeleteForwarded(response,503,"terminal");
        var port=new Uri(upstreamUrl).Port;
        await DeleteReceipts(journal,Enumerable.Range(0,10).SelectMany(_=>new[]{(port,DeleteStart,"DELETE",true),(port,"/owned-terminal","GET",false)}).ToArray());
    }
    [Test,Category("OAuthClientsBffDeleteHttp")]
    public async Task DeleteTransportAbortRetainsTenReceiptsAndGatewayFailure()
    {
        plan=new([200],"",abort:true);var journal=CaptureDeleteReceipts(DeleteClientId);var csrf=await Context("withToken");
        using var response=await DeleteClient("withToken",DeleteClientId,csrf.Token,csrf.Cookie);
        Assert.That((int)response.StatusCode,Is.EqualTo(502));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()),new JsonObject{["errors"]="Identity service unavailable"}),Is.True);
        await DeleteReceipts(journal,Enumerable.Range(0,10).Select(_=>(new Uri(upstreamUrl).Port,DeleteStart,"DELETE",true)).ToArray());
    }
}

