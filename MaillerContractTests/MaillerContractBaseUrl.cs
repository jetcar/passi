// Dedicated-project compatibility helper. Same caller name as staged fixtures;
// no dependency on BackendContractTests or its three web applications.
namespace BackendContractTests;
internal static class PublicHttpContractTests
{
    internal static Uri ValidateBaseUrl(string target)
    {
        if(!Uri.TryCreate(target,UriKind.Absolute,out var address)||address.Scheme!="http"
            ||address.Host!="127.0.0.1"||address.Port<=1024||address.AbsolutePath!="/"
            ||address.Query!=""||address.Fragment!=""||address.UserInfo!="")
            throw new InvalidOperationException("Explicit loopback high-port HTTP base URL required.");
        return address;
    }
}
