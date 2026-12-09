// NONCOMPILED. Provisional .NET HTTP oracle; no reference execution yet.
using System.Text.Json;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class OidcLogoutHttpContractTests
{
    [TestCase("same-order",false)]
    [TestCase("compensated",true)]
    [TestCase("changed-value",false)]
    [Category("OidcLogoutResidualHttp")]
    public async Task FallbackTiePermutationUsesUtf16OrdinalRatherThanScalarOrder(string variant,bool accepted)
    {
        using var preserved=new LogoutResidualState(this);
        // Both sorts agree that iss/exp/nbf precede these names. They disagree
        // only on these two names: UTF16 D800 < E000; scalar/UTF8 10000 > E000.
        const string repeated="z\U00010000";
        const string distinct="z\uE000";
        var values=Enumerable.Range(0,13).Select(i=>"v"+i).ToArray();
        // Independent literal permutation for seventeen total expanded claims.
        // UTF16 runtime-sort result indexes:
        // first  = 10,9,8,7,6,5,4,3,2,1,0,11,12
        // second = 11,10,9,8,7,6,5,4,3,2,1,0,12
        int[] positions=[11,0,1,2,3,4,5,6,7,8,9,10,12];
        var second=variant=="same-order"?values:positions.Select(i=>"v"+i).ToArray();
        if(variant=="changed-value")second[12]="changed";
        var firstJson=JsonSerializer.Serialize(new Dictionary<string,object>{{distinct,"sentinel"},{repeated,values}});
        var secondJson=JsonSerializer.Serialize(new Dictionary<string,object>{{repeated,second},{distinct,"sentinel"}});
        await ResidualRoundTrip(firstJson,secondJson,accepted);
    }
}
