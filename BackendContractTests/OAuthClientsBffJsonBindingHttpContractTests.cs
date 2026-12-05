using System.Text.Json.Nodes;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    [TestCase(false,false),TestCase(true,false),TestCase(false,true),TestCase(true,true),Category("OAuthClientsBffJsonBindingHttp")]
    public async Task JsonDepth32RetainsRawTextIncludingQuotedStructuralCharacters(bool update,bool quotedBrackets)
    {
        var body=new string('[',32)+(quotedBrackets ? "\"[{\\\"}]\"" : "0")+new string(']',32);
        CaptureCreateReceipts();
        using var response=await CreateClient("withToken",body,updateId:update?"Client.A-01":null);
        Assert.That((int)response.StatusCode,Is.EqualTo(200),await response.Content.ReadAsStringAsync());
        Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
        await CreatedForwarded(body,1,update?"PUT":"POST",update?"/openidc/api/clients/Client.A-01":"/openidc/api/clients");
    }

    [TestCase(false,"array-depth"),TestCase(true,"array-depth"),TestCase(false,"object-depth"),TestCase(true,"object-depth"),
     TestCase(false,"whitespace"),TestCase(true,"whitespace"),TestCase(false,"root-comment"),TestCase(true,"root-comment"),
     TestCase(false,"value-comment"),TestCase(true,"value-comment"),TestCase(false,"object-comma"),TestCase(true,"object-comma"),
     TestCase(false,"array-comma"),TestCase(true,"array-comma"),TestCase(false,"trailing-root"),TestCase(true,"trailing-root"),
     TestCase(false,"escape"),TestCase(true,"escape"),TestCase(false,"leading-zero"),TestCase(true,"leading-zero"),Category("OAuthClientsBffJsonBindingHttp")]
    public async Task JsonBindingRejectsBoundedMalformedInputsBeforeForwarding(bool update,string kind)
    {
        var (body,message,line,column)=kind switch {
            "array-depth"=>(new string('[',33)+"0"+new string(']',33),"The maximum configured depth of 32 has been exceeded. Cannot read next JSON array.",0,32),
            "object-depth"=>(string.Concat(Enumerable.Repeat("{\"a\":",33))+"0"+new string('}',33),"The maximum configured depth of 32 has been exceeded. Cannot read next JSON object.",0,160),
            "whitespace"=>(" \r\n\t ","The input does not contain any JSON tokens. Expected the input to start with a valid JSON token, when isFinalBlock is true.",1,2),
            "root-comment"=>("/* comment */ {}","'/' is an invalid start of a value.",0,0),
            "value-comment"=>("{\"a\":1/*x*/}","'/' is invalid after a value. Expected either ',', '}', or ']'.",0,6),
            "object-comma"=>("{\"a\":1,}","The JSON object contains a trailing comma at the end which is not supported in this mode. Change the reader options.",0,7),
            "array-comma"=>("[1,]","The JSON array contains a trailing comma at the end which is not supported in this mode. Change the reader options.",0,3),
            "trailing-root"=>("{} {}","'{' is invalid after a single JSON value. Expected end of data.",0,3),
            "escape"=>("\"\\q\"","'q' is an invalid escapable character within a JSON string. The string should be correctly escaped.",0,2),
            "leading-zero"=>("01","Invalid leading zero before '1'.",0,1),
            _=>throw new ArgumentOutOfRangeException(nameof(kind)) };
        using var response=await CreateClient("withToken",body,updateId:update?"Client.A-01":null);
        await CreateBindingProblem(response,400,new JsonObject { ["$"]=new JsonArray($"{message} Path: $ | LineNumber: {line} | BytePositionInLine: {column}.") });
        Assert.That(seen,Is.Empty);
    }
}
