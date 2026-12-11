using Microsoft.AspNetCore.Http;
using OpenIDC.Services;

namespace BackendContractTests;

internal sealed class ContractLoginRateLimiter : ILoginRateLimiter
{
    public bool TryAcquire(HttpContext context, string username, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        return true;
    }

    public bool TryAcquireToken(HttpContext context, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        return true;
    }
}

internal sealed class ContractLoginStartTokens : ILoginStartTokenService
{
    public string Issue(HttpContext context, LoginStartTokenRequest request) => "contract-token";
    public bool TryConsume(HttpContext context, string token, LoginStartTokenRequest request) => true;
    public void BindSession(HttpContext context, string sessionId, LoginStartTokenRequest request) { }
    public bool IsSessionBound(HttpContext context, string sessionId, LoginStartTokenRequest request) => true;
    public bool TryConsumeSession(HttpContext context, string sessionId, LoginStartTokenRequest request) => true;
}
