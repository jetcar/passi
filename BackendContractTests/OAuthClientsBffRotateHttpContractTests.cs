using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace BackendContractTests;

public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private (string Token, string Cookie) RotationCsrf(string? variant)
    {
        using var scope = verifier.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var ticket = variant is null or "malformed" ? null : NewsContextServices.Format(verifier).Unprotect(Auth(variant)!);
        context.User = ticket is not null && ticket.Properties.ExpiresUtc > DateTimeOffset.UtcNow
            ? ticket.Principal : new ClaimsPrincipal(new ClaimsIdentity());
        var tokens = scope.ServiceProvider.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        Assert.That(tokens.CookieToken, Is.Not.Null.And.Not.Empty);
        return (tokens.RequestToken!, tokens.CookieToken!);
    }
    private async Task<HttpResponseMessage> Rotate(string? variant, string clientId, string? token, string? csrfCookie, HttpContent? body = null, string? encodedClientId = null, bool expectCorrelation = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/oauthclients/" + (encodedClientId ?? Uri.EscapeDataString(clientId)) + "/secret?browser=not-forwarded") { Content = body };
        var cookies = new List<string>();
        if (Auth(variant) is { } auth) cookies.Add(authCookieName + "=" + auth);
        if (csrfCookie != null) cookies.Add(csrfCookieName + "=" + csrfCookie);
        if (cookies.Count != 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (token != null) request.Headers.TryAddWithoutValidation("RequestVerificationToken", token);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer incoming-must-not-forward");
        request.Headers.TryAddWithoutValidation("custom_trace_id", "incoming-must-not-forward");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "oauth-bff-" + env.Run);
        var response = await client.SendAsync(request);
        if (expectCorrelation) Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("oauth-bff-" + env.Run)); else Assert.That(response.Headers.Contains("X-Correlation-ID"), Is.False);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return response;
    }
    private void RotationForwarded(int count, string path)
    {
        var requests = seen.ToArray(); Assert.That(requests.Length, Is.EqualTo(count));
        for (var i = 0; i < count; i++)
        {
            var request = requests[i];
            Assert.That(request.Method, Is.EqualTo("POST")); Assert.That(request.Path, Is.EqualTo(path));
            Assert.That(request.Port, Is.EqualTo(new Uri(upstreamUrl).Port));
            Assert.That(request.Authorization, Is.EqualTo("Bearer " + OAuthClientsBffPreparationTests.AccessToken));
            Assert.That(request.Cookie, Is.Empty); Assert.That(request.Csrf, Is.Empty); Assert.That(request.Body, Is.Empty);
            Assert.That(Guid.TryParse(request.Trace, out _), Is.True); Assert.That(request.Trace, Is.EqualTo(requests[0].Trace));
        }
    }
    [TestCase(null), TestCase("malformed"), TestCase("expired"), TestCase("unauthenticated"), TestCase("expiredToken"), TestCase("unauthenticatedToken"),
     TestCase("admin"), TestCase("member"), TestCase("emptyToken"), TestCase("onlyRefresh"), Category("OAuthClientsBffRotateHttp")]
    public async Task RotationRequiresAuthenticatedSavedTokenAfterValidCsrf(string? variant)
    {
        var csrf = RotationCsrf(variant);
        using var response = await Rotate(variant, "Client.A-01", csrf.Token, csrf.Cookie);
        await Unauthorized(response); Assert.That(seen, Is.Empty);
    }
    [TestCase("missing"), TestCase("tampered"), TestCase("missing-cookie"), TestCase("wrong-identity"), TestCase("empty"), TestCase("anonymous"), TestCase("malformed-auth"), Category("OAuthClientsBffRotateHttp")]
    public async Task RotationRejectsInvalidCsrfBeforeForwarding(string mode)
    {
        var csrf = RotationCsrf(mode == "wrong-identity" ? "member" : "withToken");
        var token = mode is "missing" or "anonymous" or "malformed-auth" ? null : mode == "tampered" ? "not-a-token" : mode == "empty" ? "" : csrf.Token;
        using var response = await Rotate(mode == "anonymous" ? null : mode == "malformed-auth" ? "malformed" : "withToken", "Client.A-01", token, mode == "missing-cookie" ? null : csrf.Cookie,
            new StringContent("{broken", Encoding.UTF8, "application/json"));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), raw);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var value = JsonNode.Parse(raw)!.AsObject(); Assert.That(value["traceId"]!.GetValue<string>(), Is.Not.Empty); value.Remove("traceId");
        Assert.That(JsonNode.DeepEquals(value,new JsonObject { ["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.1",["title"]="Bad Request",["status"]=400 }), Is.True, raw);
        Assert.That(response.Headers.CacheControl, Is.Null); Assert.That(seen, Is.Empty);
    }
    [TestCase(200,1), TestCase(201,1), TestCase(204,1), TestCase(400,1), TestCase(401,10), TestCase(403,10), TestCase(503,10), Category("OAuthClientsBffRotateHttp")]
    public async Task RotationPreservesUpstreamStatusBodyAndRetryCount(int status, int count)
    {
        const string body = " {\"clientSecret\":\"synthetic-local-only\",\"unicode\":\"é😀\"} ";
        plan = new([status],body,contentType:"text/plain");
        var csrf = await Context("withToken"); var timer = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Rotate("withToken","Client.A-01",csrf.Token,csrf.Cookie);
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That((int)response.StatusCode, Is.EqualTo(status));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(status == 204 ? "" : body));
        Assert.That(response.Headers.CacheControl, Is.Null);
        RotationForwarded(count,"/openidc/api/clients/Client.A-01/secret");
    }
    [TestCase("Client A+01:xy","/openidc/api/clients/Client%20A%2B01%3Axy/secret"),
     TestCase("é😀","/openidc/api/clients/%C3%A9%F0%9F%98%80/secret"), Category("OAuthClientsBffRotateHttp")]
    public async Task RotationEscapesClientIdentifierWithoutLosingCase(string id, string expectedPath)
    {
        var csrf = await Context("withToken");
        using var response = await Rotate("withToken", id, csrf.Token, csrf.Cookie);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        RotationForwarded(1,expectedPath);
    }
    [TestCase("Client%2FA", "Client%252FA"), TestCase("Client%2fA", "Client%252fA"),
     TestCase("Client%252FA", "Client%252FA"), TestCase("Client%25A", "Client%25A"),
     TestCase("Bad%FF", "Bad%25FF"), TestCase("Bad%C0%AF", "Bad%25C0%25AF"),
     TestCase("Bad%C3%28", "Bad%25C3%28"), TestCase("Bad%ED%A0%80", "Bad%25ED%25A0%2580"),
     TestCase("Bad%F4%90%80%80", "Bad%25F4%2590%2580%2580"),
     TestCase("Bad%FF%C3%A9", "Bad%25FF%C3%A9"), TestCase("Bad%E2%82%C3%A9", "Bad%25E2%2582%C3%A9"), TestCase("Bad%E2%82", "Bad%25E2%2582"),
     Category("OAuthClientsBffRotateHttp")]
    public async Task RotationPreservesEncodedSlashAndInvalidUtf8Escapes(string encoded, string forwarded)
    {
        var csrf = await Context("withToken");
        using var response = await Rotate("withToken", "unused", csrf.Token, csrf.Cookie, encodedClientId: encoded);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), raw);
        Assert.That(raw, Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        RotationForwarded(1,"/openidc/api/clients/" + forwarded + "/secret");
    }
    [TestCase("{broken","application/json"), TestCase("not-json","text/plain"), Category("OAuthClientsBffRotateHttp")]
    public async Task RotationDoesNotBindOrForwardIncomingBody(string body, string contentType)
    {
        var csrf = await Context("withToken");
        using var response = await Rotate("withToken","Client.A-01",csrf.Token,csrf.Cookie,new StringContent(body,Encoding.UTF8,contentType));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("[]"));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        RotationForwarded(1,"/openidc/api/clients/Client.A-01/secret");
    }
    [Test, Category("OAuthClientsBffRotateHttp")]
    public async Task RotationTransportFailureHasTenBoundedAttemptsAndExactGatewayError()
    {
        plan = new([200],"",abort:true); var csrf = await Context("withToken"); var timer = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Rotate("withToken","Client.A-01",csrf.Token,csrf.Cookie);
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()),new JsonObject { ["errors"]="Identity service unavailable" }), Is.True);
        RotationForwarded(10,"/openidc/api/clients/Client.A-01/secret");
    }
}
