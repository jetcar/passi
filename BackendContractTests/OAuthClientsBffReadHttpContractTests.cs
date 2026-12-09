using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationManager;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Services;
using WebApp;
using WebApp.Controllers;
using WebApp.News;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("OAuthClientsBffReadHttp")]
public sealed partial class OAuthClientsBffReadHttpContractTests
{
    private NewsContractEnvironment env = null!;
    private JsonObject settings = null!;
    private string snapshot = null!, csrfCookieName = null!, authCookieName = null!;
    private IWebHost? host, upstream, redirectUpstream;
    private string upstreamUrl = null!;
    private string redirectOrigin = null!;
    private Func<HttpContext, Task>? redirect;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Seen> seen = new();
    private Plan plan = new([200], "[]");
    private HttpClient client = null!;
    private ServiceProvider verifier = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        env = new NewsContractEnvironment(); settings = env.Config["context"]!.AsObject();
        Assert.That(settings["applicationName"]!.GetValue<string>(), Is.EqualTo("WebApp"));
        Assert.That(settings["keySource"]!.GetValue<string>(), Is.EqualTo("database"));
        Assert.That(settings["scheme"]!.GetValue<string>(), Is.EqualTo("Cookies"));
        Assert.That(settings["adminEmails"]!.GetValue<string>(), Is.EqualTo(NewsContextServices.AdminEmail));
        snapshot = env.Config["baselineSnapshot"]!.GetValue<string>();
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        csrfCookieName = settings["csrfCookieName"]!.GetValue<string>(); authCookieName = settings["authCookieName"]!.GetValue<string>();
        Assert.That(authCookieName, Is.EqualTo(".AspNetCore.Cookies"));
        Assert.That(csrfCookieName, Does.StartWith(".AspNetCore.Antiforgery."));
        var registrations = new ServiceCollection(); NewsContextServices.Add(registrations, env);
        verifier = registrations.BuildServiceProvider();
        Assert.That(verifier.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name, Is.EqualTo(csrfCookieName));
        upstreamUrl = env.Config["oauthBff"]!["upstreamUrl"]!.GetValue<string>().TrimEnd('/');
        var upstreamUri = new Uri(upstreamUrl);
        Assert.That(upstreamUri.Scheme, Is.EqualTo("http")); Assert.That(upstreamUri.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(upstreamUri.Port, Is.GreaterThan(1024)); Assert.That(upstreamUri.AbsolutePath, Is.EqualTo("/openidc"));
        Assert.That(Environment.GetEnvironmentVariable("openIdcUrl"), Is.Null.Or.Empty);
        Assert.That(Environment.GetEnvironmentVariable("PassiUrl"), Is.Null.Or.Empty);
        upstream = new WebHostBuilder().UseKestrel().UseUrls(upstreamUri.GetLeftPart(UriPartial.Authority))
            .Configure(app => app.Run(Respond)).Build(); await upstream.StartAsync();
        redirectOrigin = env.Config["oauthBff"]!["redirectOrigin"]!.GetValue<string>();
        var redirectUri = new Uri(redirectOrigin);
        Assert.That(redirectUri.Scheme, Is.EqualTo("http")); Assert.That(redirectUri.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(redirectUri.Port, Is.GreaterThan(1024)); Assert.That(redirectUri.Port, Is.Not.EqualTo(upstreamUri.Port));
        Assert.That(redirectUri.AbsolutePath, Is.EqualTo("/"));
        redirectUpstream = new WebHostBuilder().UseKestrel().UseUrls(redirectOrigin).Configure(app => app.Run(Respond)).Build();
        await redirectUpstream.StartAsync();
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var appSettings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["NewsAdminEmails"] = NewsContextServices.AdminEmail, ["openIdcUrl"] = upstreamUrl + "///", ["PassiUrl"] = upstreamUri.GetLeftPart(UriPartial.Authority) }).Build()) { PrefferAppsettingFile = true };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services => {
                NewsContextServices.Add(services, env);
                services.AddSingleton(appSettings); services.AddScoped<NewsService>(); services.AddSingleton<NewsAdmins>();
                services.AddSingleton<NewsReactionRateLimiter>(); services.AddSingleton<Google.Cloud.Diagnostics.Common.IManagedTracer>(Google.Cloud.Diagnostics.Common.NullManagedTracer.Instance); services.AddSingleton<IMyRestClient, MyRestClient>();
                services.AddMvc(o => { o.EnableEndpointRouting = false; o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()); })
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(NewsController).Assembly)); parts.FeatureProviders.Add(new OnlyNews()); });
            }).Configure(app => {
                app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
                app.UseAuthentication(); app.UseMiddleware<CorrelationIdMiddleware>(); app.UseMvc();
            }).Build();
            await host.StartAsync(); address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(40) };
    }
    private sealed class OnlyNews : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(t => t != typeof(OAuthClientsController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    private sealed record Seen(string Method, string Path, string Authorization, string Cookie, string Csrf, string Trace, string Body, int Port, string ContentType, byte[] Bytes);
    private sealed class Plan(int[] statuses, string body, bool abort = false, string? contentType = "application/json")
    {
        public readonly int[] Statuses = statuses;
        public readonly string Body = body;
        public readonly bool Abort = abort;
        public readonly string? ContentType = contentType;
        public byte[]? RawBytes { get; init; }
        public int Count;
    }
    private async Task Respond(HttpContext context)
    {
        var current = plan;
        var index = Interlocked.Increment(ref current.Count) - 1;
        using var captured = new MemoryStream(); await context.Request.Body.CopyToAsync(captured); captured.Position = 0;
        using var reader = new StreamReader(captured);
        seen.Enqueue(new(context.Request.Method, context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget!,
            context.Request.Headers.Authorization.ToString(), context.Request.Headers.Cookie.ToString(),
            context.Request.Headers["RequestVerificationToken"].ToString(), context.Request.Headers["custom_trace_id"].ToString(), await reader.ReadToEndAsync(), context.Connection.LocalPort, context.Request.ContentType ?? "", captured.ToArray()));
        if (redirect != null) { await redirect(context); return; }
        if (current.Abort) { context.Abort(); return; }
        context.Response.StatusCode = current.Statuses[Math.Min(index, current.Statuses.Length - 1)];
        if (current.ContentType != null) context.Response.ContentType = current.ContentType;
        if (context.Response.StatusCode != 204)
        {
            if (current.RawBytes is { } bytes) await context.Response.Body.WriteAsync(bytes);
            else await context.Response.WriteAsync(current.Body);
        }
    }
    [SetUp] public void Reset() { seen.Clear(); plan = new([200], "[]"); redirect = null; }
    private string? Auth(string? variant) => variant == null ? null : variant == "malformed" ? "not-a-cookie" :
        settings["cookies"]![variant]?.GetValue<string>() ?? env.Config["oauthBff"]!["cookies"]![variant]!.GetValue<string>();
    private async Task<HttpResponseMessage> Get(string path, string? variant, string? csrfCookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var cookies = new List<string>(); if (Auth(variant) is { } auth) cookies.Add(authCookieName + "=" + auth);
        if (csrfCookie != null) cookies.Add(csrfCookieName + "=" + csrfCookie);
        if (cookies.Count != 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer incoming-header-must-not-forward");
        request.Headers.TryAddWithoutValidation("RequestVerificationToken", "incoming-csrf-must-not-forward");
        request.Headers.TryAddWithoutValidation("custom_trace_id", "incoming-trace-must-not-forward");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "oauth-bff-" + env.Run);
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("oauth-bff-" + env.Run));
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return response;
    }
    private static async Task Unauthorized(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), raw);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var node = JsonNode.Parse(raw)!.AsObject(); Assert.That(node["traceId"]!.GetValue<string>(), Is.Not.Empty); node.Remove("traceId");
        Assert.That(JsonNode.DeepEquals(node, new JsonObject { ["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.2", ["title"]="Unauthorized", ["status"]=401 }), Is.True, raw);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.CacheControl, Is.Null);
    }
    [TestCase(null), TestCase("malformed"), TestCase("expired"), TestCase("unauthenticated"), TestCase("expiredToken"), TestCase("unauthenticatedToken")]
    public async Task DeniedIdentityDoesNotContactUpstream(string? variant)
    {
        foreach (var path in new[] { "/api/oauthclients/context", "/api/oauthclients?access_token=query-must-not-authorize" })
        { using var response = await Get(path, variant); await Unauthorized(response); Assert.That(seen, Is.Empty); }
    }
    [TestCase("admin"), TestCase("member"), TestCase("emptyToken"), TestCase("onlyRefresh")]
    public async Task MissingSavedAccessTokenDoesNotForward(string variant)
    { using var response = await Get("/api/oauthclients", variant); await Unauthorized(response); Assert.That(seen, Is.Empty); }

    private async Task<bool> Validate(string token, string cookie, string variant)
    {
        using var scope = verifier.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = "POST"; context.Request.Headers.Cookie = csrfCookieName + "=" + cookie;
        context.Request.Headers["RequestVerificationToken"] = token;
        context.User = NewsContextServices.Format(verifier).Unprotect(Auth(variant)!)!.Principal;
        return await scope.ServiceProvider.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context);
    }
    private async Task<(string Token,string Cookie)> Context(string variant, string? cookie = null, bool replace = true)
    {
        using var response = await Get("/api/oauthclients/context", variant, cookie);
        var raw = await response.Content.ReadAsStringAsync(); Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), raw);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-store, no-cache"));
        Assert.That(response.Headers.Pragma.ToString(), Is.EqualTo("no-cache"));
        var body = JsonNode.Parse(raw)!.AsObject();
        Assert.That(body.Select(x=>x.Key), Is.EquivalentTo(new[] { "csrfToken", "csrfHeaderName", "discoveryUrl" }));
        Assert.That(body["csrfHeaderName"]!.GetValue<string>(), Is.EqualTo("RequestVerificationToken"));
        Assert.That(body["discoveryUrl"]!.GetValue<string>(), Is.EqualTo(upstreamUrl + "/.well-known/openid-configuration"));
        var token = body["csrfToken"]!.GetValue<string>(); Assert.That(token, Does.Match("\\A[A-Za-z0-9_-]+\\z"));
        if (replace)
        {
            Assert.That(response.Headers.GetValues("X-Frame-Options").Single(), Is.EqualTo("SAMEORIGIN"));
            var value = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(response.Headers.GetValues("Set-Cookie").Single());
            Assert.That(value.Name.Value, Is.EqualTo(csrfCookieName)); Assert.That(value.Path.Value, Is.EqualTo("/"));
            Assert.That(value.Secure && value.HttpOnly, Is.True); Assert.That(value.SameSite, Is.EqualTo(Microsoft.Net.Http.Headers.SameSiteMode.Strict));
            Assert.That(value.Expires, Is.Null); Assert.That(value.MaxAge, Is.Null); Assert.That(value.Domain.HasValue, Is.False);
            cookie = value.Value.Value!; Assert.That(cookie, Is.Not.EqualTo(token));
        }
        else { Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.Contains("X-Frame-Options"), Is.False); }
        Assert.That(await Validate(token, cookie!, variant), Is.True, "Independent real .NET antiforgery validates each target's token");
        Assert.That(seen, Is.Empty);
        return (token,cookie!);
    }
    [TestCase("admin"), TestCase("member"), TestCase("withToken"), TestCase("emptyToken"), TestCase("onlyRefresh")]
    public async Task ContextRequiresIdentityButNotAccessToken(string variant) => await Context(variant);
    [Test]
    public async Task ContextReusesCookieRebindsIdentityAndRepairsMalformedCookies()
    {
        var member = await Context("member"); var again = await Context("member", member.Cookie, false);
        Assert.That(again.Token, Is.Not.EqualTo(member.Token)); Assert.That(await Validate(member.Token, again.Cookie, "member"), Is.True);
        var admin = await Context("admin", member.Cookie, false);
        Assert.That(await Validate(member.Token, admin.Cookie, "admin"), Is.False);
        Assert.That(await Validate(admin.Token, admin.Cookie, "member"), Is.False);
        var repaired = await Context("admin", "not-a-token"); Assert.That(repaired.Cookie, Is.Not.EqualTo("not-a-token"));
        await Context("admin", admin.Token);
    }

    [TestCase(200, 1), TestCase(201, 1), TestCase(204, 1), TestCase(400, 1), TestCase(401, 10), TestCase(403, 10), TestCase(500, 10)]
    public async Task ListForwardsSavedTokenAndPreservesUpstreamResponse(int status, int attempts)
    {
        const string body = " {\n \"synthetic\": [1, \"é😀\"], \"status\": \"verbatim\"\n} ";
        plan = new([status], body, contentType: "text/plain");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Get("/api/oauthclients?ignored=not-forwarded", "withToken");
        Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(35)));
        if (attempts > 1) Assert.That(elapsed.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds((attempts - 1) * 0.9)));
        Assert.That((int)response.StatusCode, Is.EqualTo(status)); Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(status == 204 ? "" : body));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.CacheControl, Is.Null);
        Forwarded(attempts);
    }
    [Test]
    public async Task TransientUpstreamFailuresRetryThenSucceed()
    {
        plan = new([503,503,200], "not-json-but-preserved");
        using var response = await Get("/API/OAUTHCLIENTS/", "withToken");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK)); Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(plan.Body));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json")); Forwarded(3);
    }
    [Test]
    public async Task TransportFailureRetriesAndReturnsExactBadGateway()
    {
        plan = new([200], "", abort:true);
        using var response = await Get("/api/oauthclients", "withToken");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), new JsonObject { ["errors"]="Identity service unavailable" }), Is.True);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Forwarded(10);
    }
    private void Forwarded(int count)
    {
        var requests = seen.ToArray(); Assert.That(requests.Length, Is.EqualTo(count));
        foreach (var request in requests)
        {
            Assert.That(request.Method, Is.EqualTo("GET")); Assert.That(request.Path, Is.EqualTo("/openidc/api/clients"));
            Assert.That(request.Authorization, Is.EqualTo("Bearer " + OAuthClientsBffPreparationTests.AccessToken));
            Assert.That(request.Cookie, Is.Empty); Assert.That(request.Csrf, Is.Empty); Assert.That(request.Body, Is.Empty);
            Assert.That(Guid.TryParse(request.Trace, out _), Is.True); Assert.That(request.Trace, Is.EqualTo(requests[0].Trace));
        }
    }
    private static async Task RedirectReply(HttpContext context, int status, string body, string? location = null)
    {
        context.Response.StatusCode = status; context.Response.ContentType = "text/plain";
        if (location != null) context.Response.Headers.Location = location;
        await context.Response.WriteAsync(body);
    }
    public static IEnumerable<TestCaseData> DecodingCases()
    {
        static TestCaseData Case(string name,string hex,string? contentType,string expected) => new TestCaseData(hex,contentType,expected).SetName("UpstreamDecoding_"+name);
        yield return Case("MissingContentType","C3A9F09F9880",null,"é😀");
        yield return Case("AbsentCharset","C3A9F09F9880","text/plain","é😀");
        yield return Case("Utf8Bom","EFBBBFC3A9","text/plain; charset=utf-8","é");
        yield return Case("Utf8BomOverridesLatin1","EFBBBFC3A9","text/plain; charset=iso-8859-1","é");
        yield return Case("Utf16LeBom","FFFE41003DD800DE",null,"A😀");
        yield return Case("Utf16BeBom","FEFF0041D83DDE00","text/plain; charset=utf-8","A😀");
        yield return Case("Utf32LeBom","FFFE00004100000000F60100",null,"A😀");
        yield return Case("Utf32BeBom","0000FEFF000000410001F600","text/plain; charset=utf-8","A😀");
        yield return Case("SelectedUtf16PreamblePrecedesUtf32Detection","FFFE000041000000","text/plain; charset=utf-16","\0A\0");
        yield return Case("Utf16LeNoBom","41003DD800DE","text/plain; charset=utf-16","A😀");
        yield return Case("Utf16BeNoBom","0041D83DDE00","text/plain; charset=utf-16BE","A😀");
        yield return Case("Utf32LeNoBom","4100000000F60100","text/plain; charset=utf-32","A😀");
        yield return Case("Latin1NotWindows1252","41E9809F","text/plain; charset=iso-8859-1","Aé\u0080\u009f");
        yield return Case("AsciiReplacement","41E9809F","text/plain; charset=us-ascii","A???");
        yield return Case("UnknownCharsetFallsBackUtf8","C3A9","text/plain; charset=not-a-real-encoding","é");
        yield return Case("QuotedCharsetFallsBackUtf8","E9","text/plain; charset=\"iso-8859-1\"","\ufffd");
        yield return Case("UnavailableCodePageFallsBackUtf8","E980","text/plain; charset=windows-1252","\ufffd");
        yield return Case("MalformedUtf8ReplacementGrouping","C0AFE28241FF","text/plain; charset=utf-8","\ufffd\ufffd\ufffdA\ufffd");
        yield return Case("PartialUtf8Bom","EFBB",null,"\ufffd");
        yield return Case("BomOnly","EFBBBF",null,"");
        yield return Case("InteriorBomPreserved","41EFBBBF42",null,"A\ufeffB");
        yield return Case("EmptyBody","",null,"");
        yield return Case("QuotedSemicolonBait","E9","text/plain; note=\"a;charset=utf-8\"; charset=iso-8859-1","é");
        yield return Case("EscapedQuoteBait","E9","text/plain; note=\"a\\\";charset=utf-8\"; charset=iso-8859-1","é");
        yield return Case("QuotedBaitWithoutCharset","C3A9","text/plain; note=\"a;charset=iso-8859-1\"","é");
        yield return Case("FirstDuplicateCharsetWins","E9","text/plain; charset=iso-8859-1; charset=utf-8","é");
        yield return Case("FirstDuplicateUtf8Wins","E9","text/plain; charset=utf-8; charset=iso-8859-1","\ufffd");
        yield return Case("CharsetCaseAndWhitespace","E9","text/plain; CHARSET = ISO-8859-1","é");
        yield return Case("Latin1Alias","E9","text/plain; charset=latin1","é");
        yield return Case("NameOnlyParameter","E9","text/plain; flag; charset=iso-8859-1","é");
        yield return Case("NameOnlyFirstCharsetWins","E9","text/plain; charset; charset=iso-8859-1","\ufffd");
        yield return Case("EmptyQuotedFirstCharsetWins","E9","text/plain; charset=\"\"; charset=iso-8859-1","\ufffd");
        yield return Case("AsciiAlias","E9","text/plain; charset=ascii","?");
        yield return Case("UnicodeAlias","4100","text/plain; charset=unicode","A");
        yield return Case("Utf16BeAlias","0041","text/plain; charset=unicodeFFFE","A");
    }
    [TestCaseSource(nameof(DecodingCases)), Category("OAuthClientsBffDecodingHttp")]
    public async Task RawUpstreamBytesUseReferenceEncodingAndReturnExactUtf8(string hex,string? contentType,string expected)
    {
        plan = new([200],"",contentType:contentType) { RawBytes = Convert.FromHexString(hex) };
        using var response = await Get("/api/oauthclients","withToken");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(System.Text.Encoding.UTF8.GetBytes(expected)), "Exact output bytes: do not let HttpClient strip a leading BOM from the oracle");
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False); Assert.That(response.Headers.CacheControl, Is.Null);
        Forwarded(1);
    }
    private async Task AssertRedirectResult(int status, string body, (int Port, string Path, bool Auth)[] expected)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Get("/api/oauthclients?browser-query=not-forwarded", "withToken");
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(35)));
        Assert.That((int)response.StatusCode, Is.EqualTo(status)); Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(body));
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json"));
        Assert.That(response.Headers.Location, Is.Null); Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl, Is.Null);
        var requests = seen.ToArray(); Assert.That(requests.Length, Is.EqualTo(expected.Length));
        for (var i = 0; i < expected.Length; i++)
        {
            var actual = requests[i]; var item = expected[i];
            Assert.That(actual.Port, Is.EqualTo(item.Port), $"hop {i}"); Assert.That(actual.Path, Is.EqualTo(item.Path), $"hop {i}");
            Assert.That(actual.Method, Is.EqualTo("GET")); Assert.That(actual.Authorization, Is.EqualTo(item.Auth ? "Bearer " + OAuthClientsBffPreparationTests.AccessToken : ""));
            Assert.That(actual.Cookie, Is.Empty); Assert.That(actual.Csrf, Is.Empty); Assert.That(actual.Body, Is.Empty);
            Assert.That(Guid.TryParse(actual.Trace, out _), Is.True); Assert.That(actual.Trace, Is.EqualTo(requests[0].Trace));
        }
    }
    [TestCase(301), TestCase(302), TestCase(303), TestCase(307), TestCase(308), Category("OAuthClientsBffRedirectHttp")]
    public async Task RelativeRedirectsStripAuthorizationAndKeepGet(int status)
    {
        redirect = ctx => ctx.Request.Path == "/openidc/api/clients"
            ? RedirectReply(ctx, status, "intermediate", "../redirected?hop=1") : RedirectReply(ctx, 200, "redirected é😀");
        var port = new Uri(upstreamUrl).Port;
        await AssertRedirectResult(200, "redirected é😀", [(port,"/openidc/api/clients",true),(port,"/openidc/redirected?hop=1",false)]);
    }
    [TestCase(false), TestCase(true), Category("OAuthClientsBffRedirectHttp")]
    public async Task AbsoluteRedirectsStayOnOwnedServersAndStripAuthorization(bool alternate)
    {
        var origin = alternate ? redirectOrigin : new Uri(upstreamUrl).GetLeftPart(UriPartial.Authority);
        redirect = ctx => ctx.Request.Path == "/openidc/api/clients"
            ? RedirectReply(ctx, 302, "intermediate", origin + "/target?from=owned") : RedirectReply(ctx, 200, "owned destination");
        await AssertRedirectResult(200, "owned destination", [(new Uri(upstreamUrl).Port,"/openidc/api/clients",true),(new Uri(origin).Port,"/target?from=owned",false)]);
    }
    [Test, Category("OAuthClientsBffRedirectHttp")]
    public async Task RedirectQueryIsInheritedFromCurrentHopAndExplicitQueryReplacesIt()
    {
        redirect = ctx => ctx.Request.Path.Value switch {
            "/openidc/api/clients" => RedirectReply(ctx,302,"first","/hop-one?first=1"),
            "/hop-one" => RedirectReply(ctx,307,"second","/hop-two"),
            "/hop-two" => RedirectReply(ctx,308,"third","/hop-three?next=2"),
            "/hop-three" => RedirectReply(ctx,303,"fourth","/final"),
            _ => RedirectReply(ctx,200,"query chain") };
        var port = new Uri(upstreamUrl).Port;
        await AssertRedirectResult(200,"query chain",[(port,"/openidc/api/clients",true),(port,"/hop-one?first=1",false),(port,"/hop-two?first=1",false),(port,"/hop-three?next=2",false),(port,"/final?next=2",false)]);
    }
    [Test, Category("OAuthClientsBffRedirectHttp")]
    public async Task ExplicitEmptyRedirectQueryDoesNotInheritCurrentQuery()
    {
        redirect = ctx => ctx.Request.Path.Value switch {
            "/openidc/api/clients" => RedirectReply(ctx,302,"first","/with-query?keep=1"),
            "/with-query" => RedirectReply(ctx,302,"second","/empty-query?"),
            _ => RedirectReply(ctx,200,"empty query") };
        var port = new Uri(upstreamUrl).Port;
        await AssertRedirectResult(200,"empty query",[(port,"/openidc/api/clients",true),(port,"/with-query?keep=1",false),(port,"/empty-query?",false)]);
    }
    [TestCase(400,1), TestCase(503,10), Category("OAuthClientsBffRedirectHttp")]
    public async Task OuterRetriesRestartOriginalAuthenticatedRequestAfterRedirect(int terminal, int attempts)
    {
        redirect = ctx => ctx.Request.Path == "/openidc/api/clients"
            ? RedirectReply(ctx,302,"intermediate","/terminal") : RedirectReply(ctx,terminal,"terminal body");
        var port = new Uri(upstreamUrl).Port;
        await AssertRedirectResult(terminal,"terminal body",Enumerable.Range(0,attempts).SelectMany(_ => new[] {(port,"/openidc/api/clients",true),(port,"/terminal",false)}).ToArray());
    }
    [TestCase(300,"/not-followed"), TestCase(302,null), Category("OAuthClientsBffRedirectHttp")]
    public async Task UnsupportedStatusOrMissingLocationReturnsTerminalBodyAfterRetries(int status,string? location)
    {
        redirect = ctx => RedirectReply(ctx,status,"unfollowed body",location);
        await AssertRedirectResult(status,"unfollowed body",Enumerable.Range(0,10).Select(_ => (new Uri(upstreamUrl).Port,"/openidc/api/clients",true)).ToArray());
    }
    [Test, Category("OAuthClientsBffRedirectHttp")]
    public async Task FiftyRedirectLimitReturnsLastBodyAndRestartsEachOuterAttempt()
    {
        redirect = ctx => {
            var hop = ctx.Request.Path == "/openidc/api/clients" ? 0 : int.Parse(ctx.Request.Path.Value!["/hop/".Length..],System.Globalization.CultureInfo.InvariantCulture);
            return RedirectReply(ctx,302,$"hop {hop}",$"/hop/{hop+1}"); };
        var port = new Uri(upstreamUrl).Port;
        await AssertRedirectResult(302,"hop 50",Enumerable.Range(0,10).SelectMany(_ => Enumerable.Range(0,51).Select(hop => (port,hop == 0 ? "/openidc/api/clients" : $"/hop/{hop}",hop == 0))).ToArray());
    }
    [TearDown] public async Task Unchanged() => Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}if(upstream!=null){await upstream.StopAsync();upstream.Dispose();}if(redirectUpstream!=null){await redirectUpstream.StopAsync();redirectUpstream.Dispose();}verifier?.Dispose();}
}

[TestFixture, NonParallelizable, Category("OAuthClientsBffPreparation")]
public sealed class OAuthClientsBffPreparationTests
{
    internal const string AccessToken = "synthetic-saved-access-token.only-local";
    [Test]
    public async Task PrepareRealSavedTokenCookies()
    {
        var env = new NewsContractEnvironment(); var before = await env.Snapshot();
        var services = new ServiceCollection(); NewsContextServices.Add(services, env);
        using var provider = services.BuildServiceProvider(); var format = NewsContextServices.Format(provider); var cookies = new JsonObject();
        foreach (var variant in new[] { "withToken", "emptyToken", "onlyRefresh", "expiredToken", "unauthenticatedToken" })
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "oauth-bff-" + variant)], variant == "unauthenticatedToken" ? null : "Cookies"));
            var properties = new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = variant == "expiredToken" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddDays(1), AllowRefresh = false };
            properties.StoreTokens([new AuthenticationToken { Name = variant == "onlyRefresh" ? "refresh_token" : "access_token", Value = variant == "emptyToken" ? "" : AccessToken }]);
            cookies[variant] = format.Protect(new AuthenticationTicket(principal, properties, "Cookies"));
        }
        Assert.That(await env.Snapshot(), Is.EqualTo(before)); env.Config["oauthBff"]!["cookies"] = cookies;
        File.WriteAllText(env.ConfigPath, env.Config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

