using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private const string EncodedJson = "{ \"name\":\"é😀\",\"n\":1e+02,\"name\":\"\\u0061\" }";

    [TestCase(false,"utf8"),TestCase(true,"utf8"),TestCase(false,"quoted-utf8"),TestCase(true,"quoted-utf8"),
     TestCase(false,"utf8-bom"),TestCase(true,"utf8-bom"),TestCase(false,"utf16"),TestCase(true,"utf16"),
     TestCase(false,"quoted-utf16"),TestCase(true,"quoted-utf16"),TestCase(false,"utf16-bom"),TestCase(true,"utf16-bom"),
     TestCase(false,"unicode-alias"),TestCase(true,"unicode-alias"),Category("OAuthClientsBffRequestEncodingHttp")]
    public async Task RequestEncodingPreservesJsonElementTextAndForwardsUtf8(bool update,string kind)
    {
        var utf16=kind.Contains("utf16") || kind=="unicode-alias";
        var encoding=utf16 ? Encoding.Unicode : Encoding.UTF8;
        var label=kind switch { "quoted-utf8"=>"\"UTF-8\"", "quoted-utf16"=>"\"UTF-16\"", "unicode-alias"=>"unicode", _=>utf16 ? "utf-16" : "utf-8" };
        var bytes=encoding.GetBytes(" \n"+EncodedJson+"\t ");
        if(kind.EndsWith("-bom")) bytes=encoding.GetPreamble().Concat(bytes).ToArray();
        CaptureCreateReceipts();
        using var response=await CreateClient("withToken",null,"application/json; charset="+label,updateId:update?"Client.A-01":null,rawBody:bytes);
        Assert.That((int)response.StatusCode,Is.EqualTo(200),await response.Content.ReadAsStringAsync());
        Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
        await CreatedForwarded(EncodedJson,1,update?"PUT":"POST",update?"/openidc/api/clients/Client.A-01":"/openidc/api/clients");
    }

    [TestCase(false,"utf-16BE"),TestCase(true,"utf-16BE"),TestCase(false,"iso-8859-1"),TestCase(true,"iso-8859-1"),
     TestCase(false,"unknown-encoding"),TestCase(true,"unknown-encoding"),TestCase(false,"\"unknown-encoding\""),TestCase(true,"\"unknown-encoding\""),Category("OAuthClientsBffRequestEncodingHttp")]
    public async Task UnsupportedRequestCharsetDoesNotFallBackToUtf8(bool update,string charset)
    {
        using var response=await CreateClient("withToken",null,"application/json; charset="+charset,updateId:update?"Client.A-01":null,rawBody:Encoding.UTF8.GetBytes(EncodedJson));
        await CreateBindingProblem(response,415);Assert.That(seen,Is.Empty);
    }

    [TestCase(false),TestCase(true),Category("OAuthClientsBffRequestEncodingHttp")]
    public async Task Utf8BomDoesNotOverrideUnsupportedExplicitRequestCharset(bool update)
    {
        using var response=await CreateClient("withToken",null,"application/json; charset=iso-8859-1",updateId:update?"Client.A-01":null,
            rawBody:Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(EncodedJson)).ToArray());
        await CreateBindingProblem(response,415);Assert.That(seen,Is.Empty);
    }

    [TestCase(false,false),TestCase(true,false),TestCase(false,true),TestCase(true,true),Category("OAuthClientsBffRequestEncodingHttp")]
    public async Task RequestCharsetBindingRunsAfterCsrfBeforeControllerAuthorization(bool update,bool invalidCsrf)
    {
        using var response=await CreateClient(null,null,"application/json; charset=unknown-encoding",csrfMode:invalidCsrf?"tampered":"valid",updateId:update?"Client.A-01":null,rawBody:[0xff]);
        await CreateBindingProblem(response,invalidCsrf?400:415);Assert.That(seen,Is.Empty);
    }

    [TestCase(false),TestCase(true),Category("OAuthClientsBffRequestEncodingHttp")]
    public async Task InvalidLeadingUtf8ByteHasExactJsonBindingError(bool update)
    {
        using var response=await CreateClient("withToken",null,"application/json; charset=utf-8",updateId:update?"Client.A-01":null,rawBody:[0xff]);
        await CreateBindingProblem(response,400,new JsonObject { ["$"]=new JsonArray("'0xFF' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0.") });
        Assert.That(seen,Is.Empty);
    }

    [TestCase(false,false),TestCase(true,false),TestCase(false,true),TestCase(true,true),Category("OAuthClientsBffRequestEncodingHttp")]
    public async Task InvalidUtf16TranscodingDoesNotReachUpstream(bool update,bool unpairedSurrogate)
    {
        byte[] bytes=unpairedSurrogate ? [0x22,0x00,0x00,0xd8,0x22,0x00] : [0x22,0x00,0x41];
        using var response=await CreateClient("withToken",null,"application/json; charset=utf-16",updateId:update?"Client.A-01":null,expectCorrelation:false,rawBody:bytes);
        Assert.That((int)response.StatusCode,Is.EqualTo(500),await response.Content.ReadAsStringAsync());
        Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);
        Assert.That(seen,Is.Empty);
    }
}
