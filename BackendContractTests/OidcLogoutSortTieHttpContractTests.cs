// NONCOMPILED. Source-derived expected outcomes; run .NET reference before Rust.
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class OidcLogoutHttpContractTests
{
    [TestCase(17,false),TestCase(17,true),TestCase(33,false),TestCase(33,true)]
    [Category("OidcLogoutResidualHttp")]
    public async Task EqualFallbackTypesDependOnIntrosortPermutation(int total,bool compensate)
    {
        using var preserved=new LogoutResidualState(this);
        var values=Enumerable.Range(0,total-4).Select(i=>"v"+i).ToArray();
        // These are independently derived literal permutations of runtime
        // ArraySortHelper's comparison overload, NOT computed by production code.
        int[] positions=total==17
            ? [9,8,7,6,5,4,12,2,1,0,3,10,11]
            : [2,3,4,5,6,7,8,9,10,28,27,13,14,12,16,17,18,19,20,21,22,23,24,25,26,0,11,1,15];
        var second=compensate?positions.Select(i=>"v"+i).ToArray():values;
        // Both identities contain the same type/value multiset. Only positions
        // differ: a stable sort accepts the uncompensated pair, whereas .NET
        // introsort accepts the compensated pair. Three base JWT claims are
        // inserted first by LogoutBearer: iss, exp, nbf.
        var firstJson=JsonSerializer.Serialize(new Dictionary<string,object>{{"z","z"},{"custom",values}});
        var secondJson=JsonSerializer.Serialize(new Dictionary<string,object>{{"custom",second},{"z","z"}});
        await ResidualRoundTrip(firstJson,secondJson,compensate);
    }
}

// Standalone .NET-only source characterization, NOT inherited HTTP category.
// A valid JWT fixture necessarily has issuer/expiry claims, so exactly three
// total claims with a repeated arbitrary type is not a valid shared HTTP vector.
[TestFixture]
public sealed class OidcClaimSortReferenceTests
{
    [Test,Category("OidcClaimSortReference")]
    public void ThreeElementSwapNetworkReversesEqualKeysAroundSmallerLastKey()
    {
        TestContext.Progress.WriteLine(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        TestContext.Progress.WriteLine(typeof(object).Assembly.GetName().Version);
        var claims=new List<Claim>{new("z","first"),new("z","second"),new("a","small")};
        claims.Sort((a,b)=>string.Compare(a.Type,b.Type,StringComparison.Ordinal));
        Assert.That(claims.Select(c=>c.Type+":"+c.Value),Is.EqualTo(new[]{"a:small","z:second","z:first"}));
    }
}
