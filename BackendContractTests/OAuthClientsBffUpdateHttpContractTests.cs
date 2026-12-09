using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private Task<HttpResponseMessage> UpdateClient(string? variant,string? body,string? type="application/json",string csrf="valid",string id="Client.A-01",string? encoded=null)
        => CreateClient(variant,body,type,csrf,id,encoded);
    private async Task UpdatedSuccess(HttpResponseMessage response,string body,string path="/openidc/api/clients/Client.A-01")
    {
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));await CreatedForwarded(body,1,"PUT",path);
    }
    [TestCase("Client.A-01",null,"Client.A-01"),TestCase("Client A+01:xy",null,"Client%20A%2B01%3Axy"),TestCase("é😀",null,"%C3%A9%F0%9F%98%80"),
     TestCase("unused","Client%2FA","Client%252FA"),TestCase("unused","Client%2fA","Client%252fA"),TestCase("unused","Bad%E2%82%C3%A9","Bad%25E2%2582%C3%A9"),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateEscapesBoundIdentifierAndForwardsExactPutBody(string id,string? encoded,string expected)
    {CaptureCreateReceipts();using var response=await UpdateClient("withToken"," {\"name\":\"é😀\"} ",id:id,encoded:encoded);await UpdatedSuccess(response,"{\"name\":\"é😀\"}","/openidc/api/clients/"+expected);}
    [TestCase("null","null"),TestCase("1e400","1e400"),TestCase("[true, null]","[true, null]"),TestCase("\"é\\u0041\"","\"é\\u0041\""),TestCase(" \n{\"name\":1, \"Name\":null, \"name\":2} \t","{\"name\":1, \"Name\":null, \"name\":2}"),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdatePreservesJsonElementRootAndLexemes(string body,string expected)
    {CaptureCreateReceipts();using var response=await UpdateClient("withToken",body);await UpdatedSuccess(response,expected);}
    [TestCase(null),TestCase("malformed"),TestCase("expired"),TestCase("unauthenticated"),TestCase("expiredToken"),TestCase("unauthenticatedToken"),TestCase("admin"),TestCase("member"),TestCase("emptyToken"),TestCase("onlyRefresh"),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateRequiresAuthenticatedSavedTokenAfterValidBinding(string? variant)
    {using var response=await UpdateClient(variant,"{}");await Unauthorized(response);Assert.That(seen,Is.Empty);}
    [TestCase("withToken","missing"),TestCase("withToken","wrong-identity"),TestCase("withToken","missing-cookie"),TestCase(null,"tampered"),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateCsrfFailurePrecedesMalformedBodyAndAuthentication(string? variant,string csrf)
    {using var response=await UpdateClient(variant,"{",csrf:csrf);await CreateBindingProblem(response,400);Assert.That(seen,Is.Empty);}
    [TestCase("withToken","{"),TestCase(null,"{"),TestCase("withToken",""),TestCase(null,""),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateBodyBindingFailurePrecedesControllerAuthentication(string? variant,string body)
    {
        using var response=await UpdateClient(variant,body);
        var errors=body==""?new JsonObject { [""]=new JsonArray("A non-empty request body is required.") }:new JsonObject { ["$"]=new JsonArray("Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 1.") };
        await CreateBindingProblem(response,400,errors);Assert.That(seen,Is.Empty);
    }
    [Test,Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateUnsupportedMediaTypePrecedesControllerAuthentication()
    {using var response=await UpdateClient(null,"{}","text/plain");await CreateBindingProblem(response,415);Assert.That(seen,Is.Empty);}
    [TestCase("withToken"),TestCase(null),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateWhitespaceIdentifierFailsBeforeForwardAuthorization(string? variant)
    {using var response=await CreateClient(variant,"{}",updateId:" ",expectCorrelation:false);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(seen,Is.Empty);}
    [TestCase(200,1),TestCase(201,1),TestCase(204,1),TestCase(400,1),TestCase(503,10),Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateRetriesExactPutBodyAndPreservesTerminalResponse(int status,int count)
    {
        plan=new([status]," {\"updated\":true} ",contentType:"text/plain");CaptureCreateReceipts();var timer=System.Diagnostics.Stopwatch.StartNew();
        using var response=await UpdateClient("withToken"," {\"name\":\"new\"} ");Assert.That(timer.Elapsed,Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo(status==204?"":" {\"updated\":true} "));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));await CreatedForwarded("{\"name\":\"new\"}",count,"PUT","/openidc/api/clients/Client.A-01");
    }
    [Test,Category("OAuthClientsBffUpdateHttp")]
    public async Task UpdateTransportFailureRetainsTenPutReceipts()
    {plan=new([200],"",abort:true);CaptureCreateReceipts();var timer=System.Diagnostics.Stopwatch.StartNew();using var response=await UpdateClient("withToken","{}");Assert.That(timer.Elapsed,Is.LessThan(TimeSpan.FromSeconds(35)));Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadGateway));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("{\"errors\":\"Identity service unavailable\"}"));await CreatedForwarded("{}",10,"PUT","/openidc/api/clients/Client.A-01");}
}

