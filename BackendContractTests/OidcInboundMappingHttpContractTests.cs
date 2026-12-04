// NONCOMPILED. Static literal mapping oracle from IdentityModel 8.23.0 MIT-licensed source.
// Generated once from pinned source; NO reflection/default map lookup at test runtime.
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class OidcLogoutHttpContractTests
{
    private static readonly (string Alias,string Uri)[] PinnedInboundAliases = [
        ("actort", "http://schemas.xmlsoap.org/ws/2009/09/identity/claims/actor"),
        ("birthdate", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/dateofbirth"),
        ("email", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress"),
        ("family_name", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname"),
        ("gender", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/gender"),
        ("given_name", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname"),
        ("nameid", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"),
        ("sub", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"),
        ("website", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/webpage"),
        ("unique_name", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name"),
        ("oid", "http://schemas.microsoft.com/identity/claims/objectidentifier"),
        ("scp", "http://schemas.microsoft.com/identity/claims/scope"),
        ("tid", "http://schemas.microsoft.com/identity/claims/tenantid"),
        ("acr", "http://schemas.microsoft.com/claims/authnclassreference"),
        ("adfs1email", "http://schemas.xmlsoap.org/claims/EmailAddress"),
        ("adfs1upn", "http://schemas.xmlsoap.org/claims/UPN"),
        ("amr", "http://schemas.microsoft.com/claims/authnmethodsreferences"),
        ("authmethod", "http://schemas.microsoft.com/ws/2008/06/identity/claims/authenticationmethod"),
        ("certapppolicy", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/applicationpolicy"),
        ("certauthoritykeyidentifier", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/authoritykeyidentifier"),
        ("certbasicconstraints", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/basicconstraints"),
        ("certeku", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/eku"),
        ("certissuer", "http://schemas.microsoft.com/2012/12/certificatecontext/field/issuer"),
        ("certissuername", "http://schemas.microsoft.com/2012/12/certificatecontext/field/issuername"),
        ("certkeyusage", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/keyusage"),
        ("certnotafter", "http://schemas.microsoft.com/2012/12/certificatecontext/field/notafter"),
        ("certnotbefore", "http://schemas.microsoft.com/2012/12/certificatecontext/field/notbefore"),
        ("certpolicy", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatepolicy"),
        ("certpublickey", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/rsa"),
        ("certrawdata", "http://schemas.microsoft.com/2012/12/certificatecontext/field/rawdata"),
        ("certserialnumber", "http://schemas.microsoft.com/ws/2008/06/identity/claims/serialnumber"),
        ("certsignaturealgorithm", "http://schemas.microsoft.com/2012/12/certificatecontext/field/signaturealgorithm"),
        ("certsubject", "http://schemas.microsoft.com/2012/12/certificatecontext/field/subject"),
        ("certsubjectaltname", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/san"),
        ("certsubjectkeyidentifier", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/subjectkeyidentifier"),
        ("certsubjectname", "http://schemas.microsoft.com/2012/12/certificatecontext/field/subjectname"),
        ("certtemplateinformation", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatetemplateinformation"),
        ("certtemplatename", "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatetemplatename"),
        ("certthumbprint", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/thumbprint"),
        ("certx509version", "http://schemas.microsoft.com/2012/12/certificatecontext/field/x509version"),
        ("clientapplication", "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-application"),
        ("clientip", "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-ip"),
        ("clientuseragent", "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-user-agent"),
        ("commonname", "http://schemas.xmlsoap.org/claims/CommonName"),
        ("denyonlyprimarygroupsid", "http://schemas.microsoft.com/ws/2008/06/identity/claims/denyonlyprimarygroupsid"),
        ("denyonlyprimarysid", "http://schemas.microsoft.com/ws/2008/06/identity/claims/denyonlyprimarysid"),
        ("denyonlysid", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/denyonlysid"),
        ("devicedispname", "http://schemas.microsoft.com/2012/01/devicecontext/claims/displayname"),
        ("deviceid", "http://schemas.microsoft.com/2012/01/devicecontext/claims/identifier"),
        ("deviceismanaged", "http://schemas.microsoft.com/2012/01/devicecontext/claims/ismanaged"),
        ("deviceostype", "http://schemas.microsoft.com/2012/01/devicecontext/claims/ostype"),
        ("deviceosver", "http://schemas.microsoft.com/2012/01/devicecontext/claims/osversion"),
        ("deviceowner", "http://schemas.microsoft.com/2012/01/devicecontext/claims/userowner"),
        ("deviceregid", "http://schemas.microsoft.com/2012/01/devicecontext/claims/registrationid"),
        ("endpointpath", "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-endpoint-absolute-path"),
        ("forwardedclientip", "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-forwarded-client-ip"),
        ("group", "http://schemas.xmlsoap.org/claims/Group"),
        ("groupsid", "http://schemas.microsoft.com/ws/2008/06/identity/claims/groupsid"),
        ("idp", "http://schemas.microsoft.com/identity/claims/identityprovider"),
        ("insidecorporatenetwork", "http://schemas.microsoft.com/ws/2012/01/insidecorporatenetwork"),
        ("isregistereduser", "http://schemas.microsoft.com/2012/01/devicecontext/claims/isregistereduser"),
        ("ppid", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/privatepersonalidentifier"),
        ("primarygroupsid", "http://schemas.microsoft.com/ws/2008/06/identity/claims/primarygroupsid"),
        ("primarysid", "http://schemas.microsoft.com/ws/2008/06/identity/claims/primarysid"),
        ("proxy", "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-proxy"),
        ("pwdchgurl", "http://schemas.microsoft.com/ws/2012/01/passwordchangeurl"),
        ("pwdexpdays", "http://schemas.microsoft.com/ws/2012/01/passwordexpirationdays"),
        ("pwdexptime", "http://schemas.microsoft.com/ws/2012/01/passwordexpirationtime"),
        ("relyingpartytrustid", "http://schemas.microsoft.com/2012/01/requestcontext/claims/relyingpartytrustid"),
        ("role", "http://schemas.microsoft.com/ws/2008/06/identity/claims/role"),
        ("roles", "http://schemas.microsoft.com/ws/2008/06/identity/claims/role"),
        ("upn", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn"),
        ("winaccountname", "http://schemas.microsoft.com/ws/2008/06/identity/claims/windowsaccountname"),
    ];
    public static IEnumerable<TestCaseData> InboundMappingCases(){foreach(var (alias,uri) in PinnedInboundAliases)foreach(var variant in new[]{"equal","changed","uppercase-alias","uppercase-uri"})yield return new TestCaseData(alias,uri,variant).SetName("InboundMap_"+alias+"_"+variant);}
    [TestCaseSource(nameof(InboundMappingCases)),Category("OidcInboundMappingHttp")]
    public async Task EveryPinnedInboundAliasHasLiteralMappingAndOrdinalNameMatching(string alias,string uri,string variant)
    {
        using var preserved=new LogoutResidualState(this);
        var first=variant=="uppercase-alias"?alias.ToUpperInvariant():alias;
        var second=variant=="uppercase-uri"?uri.ToUpperInvariant():uri;
        // No unrelated preferred subject/nameidentifier/upn: these would mask fallback differences.
        // sub/nameid/upn map into the extractor's preferred-claim branch themselves.
        var left=JsonSerializer.Serialize(new Dictionary<string,string>{{first,"synthetic-value"}});
        var right=JsonSerializer.Serialize(new Dictionary<string,string>{{second,variant=="changed"?"changed-value":"synthetic-value"}});
        await ResidualRoundTrip(left,right,variant=="equal");
    }

    // Only mappings actually observable in UserInfo's projection. Other73-map behavior
    // is established through the real antiforgery extractor, not fabricated extra fields.
    [TestCase("sub","http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier")]
    [TestCase("nameid","http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier")]
    [TestCase("unique_name","http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name")]
    [TestCase("email","http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")]
    [TestCase("role","http://schemas.microsoft.com/ws/2008/06/identity/claims/role")]
    [TestCase("roles","http://schemas.microsoft.com/ws/2008/06/identity/claims/role")]
    [Category("OidcInboundMappingHttp")]
    public async Task UserInfoProjectsOnlyItsMappedSubjectNameEmailAndRoles(string alias,string uri)
    {
        using var preserved=new LogoutResidualState(this);using var browser=Browser();
        foreach(var variant in new[]{"alias","uri","changed","uppercase"})
        {
            var name=variant=="uri"?uri:variant=="uppercase"?alias.ToUpperInvariant():alias;
            var value=variant=="changed"?"changed-value":"synthetic-value";
            var subject=alias is "sub" or "nameid";
            var selected=new Dictionary<string,object>();
            // Fixed literal URI avoids reliance on a second alias mapping in this oracle.
            if(!subject)selected["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"]="fixed-subject";
            selected[name]=value;
            browser.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",LogoutBearer("valid",JsonSerializer.Serialize(selected)));
            using var response=await browser.GetAsync("/openidc/connect/userinfo");
            Assert.That(response.Headers.WwwAuthenticate,Is.Empty);Assert.That(response.Headers.Location,Is.Null);
            if(subject&&variant=="uppercase"){
                Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Unauthorized));
                // This is a plain MVC Controller, without ApiController client-error wrapping.
                Assert.That(await response.Content.ReadAsByteArrayAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);continue;
            }
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
            string? mappedName=alias=="unique_name"&&variant!="uppercase"?value:null;
            string? email=alias=="email"&&variant!="uppercase"?value:mappedName;
            var expected=new JsonObject{["sub"]=subject?value:"fixed-subject",["email"]=email,["name"]=mappedName,["preferred_username"]=mappedName};
            if((alias is "role" or "roles")&&variant!="uppercase")expected["roles"]=new JsonArray(value);
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()),expected),Is.True);
        }
    }
}

