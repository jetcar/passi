using System.Net;
using System.Text;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    [TestCase(" ","withToken"),TestCase(" ",null),TestCase("\u00a0","withToken"),TestCase("\u00a0",null),TestCase("\u2003","withToken"),TestCase("\u2003",null),
     TestCase(" ","malformed"),TestCase(" ","emptyToken"),Category("OAuthClientsBffWhitespaceHttp")]
    public async Task RotationWhitespaceArgumentFailurePrecedesAuthorizationAndIgnoresJsonBody(string id,string? variant)
    {
        var csrf=RotationCsrf(variant);
        using var response=await Rotate(variant,id,csrf.Token,csrf.Cookie,new StringContent("{broken",Encoding.UTF8,"application/json"),expectCorrelation:false);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
        Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(response.Headers.CacheControl,Is.Null);Assert.That(seen,Is.Empty);
    }
    [TestCase("withToken","missing"),TestCase(null,"missing"),TestCase("malformed","tampered"),Category("OAuthClientsBffWhitespaceHttp")]
    public async Task RotationCsrfRejectionPrecedesWhitespaceArgumentFailure(string? variant,string mode)
    {
        var csrf=RotationCsrf(variant);
        using var response=await Rotate(variant,"\u00a0",mode=="missing"?null:"not-a-token",csrf.Cookie,new StringContent("{broken",Encoding.UTF8,"application/json"));
        await CreateBindingProblem(response,400);Assert.That(seen,Is.Empty);
    }
    [TestCase(" Client.A-01 ","%20Client.A-01%20"),TestCase("\u200b","%E2%80%8B"),TestCase("\ufeff","%EF%BB%BF"),Category("OAuthClientsBffWhitespaceHttp")]
    public async Task RotationNonWhitespaceRouteValuesArePreservedWithoutTrimming(string id,string forwarded)
    {
        var csrf=await Context("withToken");using var response=await Rotate("withToken",id,csrf.Token,csrf.Cookie);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
        RotationForwarded(1,"/openidc/api/clients/"+forwarded+"/secret");
    }
}
