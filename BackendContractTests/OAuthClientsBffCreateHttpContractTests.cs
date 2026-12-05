using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private async Task<HttpResponseMessage> CreateClient(string? variant,string? body,string? contentType="application/json",string csrfMode="valid",string? updateId=null,string? encodedUpdateId=null,bool expectCorrelation=true,byte[]? rawBody=null)
    {
        var csrf = RotationCsrf(csrfMode == "wrong-identity" ? "member" : variant);
        using var request = new HttpRequestMessage(updateId == null ? HttpMethod.Post : HttpMethod.Put,"/api/oauthclients"+(updateId == null ? "" : "/"+(encodedUpdateId ?? Uri.EscapeDataString(updateId)))+"?browser=not-forwarded");
        if(body != null || rawBody != null) { request.Content = new ByteArrayContent(rawBody ?? Encoding.UTF8.GetBytes(body!)); if(contentType != null) request.Content.Headers.TryAddWithoutValidation("Content-Type",contentType); }
        var cookies = new List<string>(); if(Auth(variant) is {} auth) cookies.Add(authCookieName+"="+auth);
        if(csrfMode != "missing-cookie") cookies.Add(csrfCookieName+"="+csrf.Cookie);
        if(cookies.Count != 0) request.Headers.TryAddWithoutValidation("Cookie",string.Join("; ",cookies));
        if(csrfMode != "missing") request.Headers.TryAddWithoutValidation("RequestVerificationToken",csrfMode == "tampered" ? "not-a-token" : csrf.Token);
        request.Headers.TryAddWithoutValidation("Authorization","Bearer browser-must-not-forward");
        request.Headers.TryAddWithoutValidation("custom_trace_id","browser-must-not-forward");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID","oauth-bff-"+env.Run);
        request.Headers.TryAddWithoutValidation("Accept","application/xml");
        var response = await client.SendAsync(request);
        if(expectCorrelation) Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(),Is.EqualTo("oauth-bff-"+env.Run)); else Assert.That(response.Headers.Contains("X-Correlation-ID"),Is.False);
        Assert.That(response.Headers.Location,Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);
        Assert.That(response.Headers.CacheControl,Is.Null); Assert.That(await env.Snapshot(),Is.EqualTo(snapshot));
        return response;
    }
    private static async Task CreateBindingProblem(HttpResponseMessage response,int status,JsonObject? errors=null)
    {
        var raw=await response.Content.ReadAsStringAsync(); Assert.That((int)response.StatusCode,Is.EqualTo(status),raw);
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
        var actual=JsonNode.Parse(raw)!.AsObject(); Assert.That(actual["traceId"]!.GetValue<string>(),Is.Not.Empty);actual.Remove("traceId");
        var expected=new JsonObject { ["type"]="https://tools.ietf.org/html/rfc9110#section-"+(status==415?"15.5.16":"15.5.1"),["title"]=errors!=null?"One or more validation errors occurred.":status==415?"Unsupported Media Type":"Bad Request",["status"]=status };
        if(errors!=null)expected["errors"]=errors;
        Assert.That(JsonNode.DeepEquals(actual,expected),Is.True,"Actual: "+raw+" Expected: "+expected);
    }
    private void CaptureCreateReceipts()
    {
        var journal=Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_CONFIG"))!,"create-receipts-"+Guid.NewGuid().ToString("N")+".jsonl");
        redirect=async ctx => {
            var request=seen.Last();
            await File.AppendAllTextAsync(journal,JsonSerializer.Serialize(new {request.Method,request.Path,request.ContentType,Body=Convert.ToBase64String(request.Bytes)})+"\n",Encoding.UTF8);
            var current=plan; var index=current.Count-1;
            if(current.Abort) {ctx.Abort();return;}
            ctx.Response.StatusCode=current.Statuses[Math.Min(index,current.Statuses.Length-1)];
            ctx.Response.ContentType=current.ContentType;
            if(ctx.Response.StatusCode!=204)await ctx.Response.WriteAsync(current.Body);
        };
        createJournal=journal;
    }
    private string? createJournal;
    private async Task CreatedForwarded(string body,int count,string method="POST",string path="/openidc/api/clients")
    {
        var requests=seen.ToArray();Assert.That(requests.Length,Is.EqualTo(count));
        foreach(var request in requests)
        {
            Assert.That(request.Method,Is.EqualTo(method));Assert.That(request.Path,Is.EqualTo(path));
            Assert.That(request.Port,Is.EqualTo(new Uri(upstreamUrl).Port));
            Assert.That(request.Authorization,Is.EqualTo("Bearer "+OAuthClientsBffPreparationTests.AccessToken));
            Assert.That(request.Cookie,Is.Empty);Assert.That(request.Csrf,Is.Empty);
            Assert.That(request.ContentType,Is.EqualTo("application/json; charset=utf-8"));
            Assert.That(request.Bytes,Is.EqualTo(Encoding.UTF8.GetBytes(body)));Assert.That(request.Body,Is.EqualTo(body));
            Assert.That(Guid.TryParse(request.Trace,out _),Is.True);Assert.That(request.Trace,Is.EqualTo(requests[0].Trace));
        }
        var expected=JsonSerializer.Serialize(new {Method=method,Path=path,ContentType="application/json; charset=utf-8",Body=Convert.ToBase64String(Encoding.UTF8.GetBytes(body))});
        Assert.That(await File.ReadAllLinesAsync(createJournal!),Is.EqualTo(Enumerable.Repeat(expected,count)));
        TestContext.AddTestAttachment(createJournal!,"Synthetic create receipts, not real provider clients");
    }
    [TestCase("{}","{}"),TestCase("null","null"),TestCase("true","true"),TestCase("false","false"),TestCase("1e+02","1e+02"),TestCase("-0","-0"),TestCase("1e400","1e400"),
     TestCase("[1, null, {\"x\":2}]","[1, null, {\"x\":2}]"),TestCase("\"é😀\\u0041\"","\"é😀\\u0041\""),
     TestCase(" \r\n{ \"Name\": 1, \"name\":null, \"Name\":\"last\" } \t","{ \"Name\": 1, \"name\":null, \"Name\":\"last\" }"),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateForwardsJsonElementLexemesWithoutReserialization(string body,string forwarded)
    {
        CaptureCreateReceipts(); using var response=await CreateClient("withToken",body);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));await CreatedForwarded(forwarded,1);
    }
    [TestCase("text/json"),TestCase("application/vnd.example+json"),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateAcceptsJsonMediaTypesButAlwaysForwardsApplicationJson(string type)
    { CaptureCreateReceipts();using var response=await CreateClient("withToken","{\"x\":1}",type);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("[]"));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));await CreatedForwarded("{\"x\":1}",1); }
    [TestCase(null),TestCase("malformed"),TestCase("expired"),TestCase("unauthenticated"),TestCase("expiredToken"),TestCase("unauthenticatedToken"),TestCase("admin"),TestCase("member"),TestCase("emptyToken"),TestCase("onlyRefresh"),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateRequiresAuthenticatedSavedTokenAfterValidBinding(string? variant)
    {using var response=await CreateClient(variant,"{}");await Unauthorized(response);Assert.That(seen,Is.Empty);}
    [TestCase("withToken","missing"),TestCase("withToken","tampered"),TestCase("withToken","missing-cookie"),TestCase("withToken","wrong-identity"),TestCase(null,"missing"),TestCase("malformed","tampered"),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateCsrfFailurePrecedesMalformedBodyAndAuthentication(string? variant,string mode)
    {using var response=await CreateClient(variant,"{",csrfMode:mode);await CreateBindingProblem(response,400);Assert.That(seen,Is.Empty);}
    [TestCase("withToken","text/plain"),TestCase("withToken","application/xml"),TestCase("withToken",null),TestCase(null,"text/plain"),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateUnsupportedMediaTypePrecedesControllerAuthentication(string? variant,string? type)
    {using var response=await CreateClient(variant,"{}",type);await CreateBindingProblem(response,415);Assert.That(seen,Is.Empty);}
    [TestCase("withToken"),TestCase(null),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateEmptyJsonBodyIsBindingFailure(string? variant)
    {using var response=await CreateClient(variant,"");await CreateBindingProblem(response,400,new JsonObject { [""]=new JsonArray("A non-empty request body is required.") });Assert.That(seen,Is.Empty);}
    [TestCase("withToken"),TestCase(null),Category("OAuthClientsBffCreateHttp")]
    public async Task CreateMalformedJsonIsBindingFailureBeforeControllerAuthentication(string? variant)
    {using var response=await CreateClient(variant,"{");await CreateBindingProblem(response,400,new JsonObject { ["$"]=new JsonArray("Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 1.") });Assert.That(seen,Is.Empty);}
    [TestCase(200,1),TestCase(201,1),TestCase(204,1),TestCase(400,1),TestCase(503,10),Category("OAuthClientsBffCreateHttp")]
    public async Task CreatePreservesResponseAndRepeatsExactBodyOnRetries(int status,int count)
    {
        plan=new([status]," {\"id\":\"synthetic-only\"} ",contentType:"text/plain");CaptureCreateReceipts();var timer=System.Diagnostics.Stopwatch.StartNew();
        using var response=await CreateClient("withToken"," {\"name\":\"é😀\"} ");Assert.That(timer.Elapsed,Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo(status==204?"":" {\"id\":\"synthetic-only\"} "));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));await CreatedForwarded("{\"name\":\"é😀\"}",count);
    }
    [Test,Category("OAuthClientsBffCreateHttp")]
    public async Task CreateTransportFailureRetainsTenSyntheticReceipts()
    {plan=new([200],"",abort:true);CaptureCreateReceipts();var timer=System.Diagnostics.Stopwatch.StartNew();using var response=await CreateClient("withToken","{}");Assert.That(timer.Elapsed,Is.LessThan(TimeSpan.FromSeconds(35)));Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadGateway));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("{\"errors\":\"Identity service unavailable\"}"));await CreatedForwarded("{}",10);}
}


