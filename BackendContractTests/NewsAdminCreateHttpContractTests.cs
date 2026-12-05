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

[TestFixture, NonParallelizable, Category("NewsAdminCreateHttp")]
public sealed class NewsAdminCreateHttpContractTests
{
    private NewsContractEnvironment env = null!;
    private JsonObject settings = null!;
    private string snapshot = null!, csrfCookieName = null!, authCookieName = null!;
    private IWebHost? host;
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
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var appSettings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["NewsAdminEmails"] = NewsContextServices.AdminEmail }).Build()) { PrefferAppsettingFile = true };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services => {
                NewsContextServices.Add(services, env);
                services.AddSingleton(appSettings); services.AddScoped<NewsService>(); services.AddSingleton<NewsAdmins>();
                services.AddSingleton<NewsReactionRateLimiter>();
                services.AddMvc(o => { o.EnableEndpointRouting = false; o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()); })
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear(); parts.ApplicationParts.Add(new AssemblyPart(typeof(NewsController).Assembly)); parts.FeatureProviders.Add(new OnlyNews()); });
            }).Configure(app => {
                app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
                app.UseAuthentication(); app.UseMiddleware<CorrelationIdMiddleware>(); app.UseMvc();
            }).Build();
            await host.StartAsync(); address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
    }
    private sealed class OnlyNews : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(t => t != typeof(NewsController).GetTypeInfo() && t != typeof(NewsAdminController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    private string? Auth(string? variant) => variant == null ? null : variant == "malformed" ? "not-a-cookie" : settings["cookies"]![variant]!.GetValue<string>();



    private async Task<(string Token, string Cookie)> Pair(string? variant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/news/context");
        if (Auth(variant) is { } auth) request.Headers.TryAddWithoutValidation("Cookie", authCookieName + "=" + auth);
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        Assert.That(cookie, Does.StartWith(csrfCookieName + "="));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        return (body["csrfToken"]!.GetValue<string>(), cookie);
    }
    private async Task<HttpResponseMessage> Create(string? variant, string? body, string? type = "application/json", string csrf = "valid", string? accept = null)
    {
        var pair = await Pair(csrf == "identityMismatch" ? null : variant);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/news/admin/posts");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-create-" + env.Run);
        var cookies = new List<string>();
        if (Auth(variant) is { } auth) cookies.Add(authCookieName + "=" + auth);
        if (csrf != "missingCookie") cookies.Add(pair.Cookie);
        request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (csrf != "missingHeader") request.Headers.TryAddWithoutValidation("RequestVerificationToken", csrf == "tampered" ? "not-a-token" : pair.Token);
        if (body != null) {
            request.Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
            if (type != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-create-" + env.Run));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.CacheControl, Is.Null);
        return response;
    }
    private static async Task Problem(HttpResponseMessage response, int status, JsonObject? errors = null)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.That((int)response.StatusCode, Is.EqualTo(status), raw);
        Assert.That(response.Headers.Location, Is.Null);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var body = JsonNode.Parse(raw)!.AsObject();
        Assert.That(body["traceId"]!.GetValue<string>(), Is.Not.Empty);
        body.Remove("traceId");
        var title = errors != null ? "One or more validation errors occurred." : status switch { 401 => "Unauthorized", 415 => "Unsupported Media Type", _ => "Bad Request" };
        var section = status switch { 401 => "15.5.2", 415 => "15.5.16", _ => "15.5.1" };
        var expected = new JsonObject { ["type"] = "https://tools.ietf.org/html/rfc9110#section-" + section, ["title"] = title, ["status"] = status };
        if (errors != null) expected["errors"] = errors.DeepClone();
        Assert.That(JsonNode.DeepEquals(body, expected), Is.True, "Actual: " + raw + " Expected: " + expected);
    }
    private static JsonObject Errors(string field, string message) => new() { [field] = new JsonArray(message) };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, Json)!;
    private static void Equal(JsonNode? actual, JsonNode expected) => Assert.That(JsonNode.DeepEquals(actual, expected), Is.True, "Actual: " + actual + " Expected: " + expected);
    [Test]
    public async Task DraftCreationValidationSlugsAndPersistence()
    {
        await using var db = env.Database();
        var expected = (await db.NewsPosts.AsNoTracking().ToListAsync()).ToDictionary(p => p.Id, p => Node(p));
        var reactions = JsonSerializer.Serialize(await db.NewsReactions.AsNoTracking().OrderBy(p => p.PostId).ThenBy(p => p.VisitorId).ThenBy(p => p.Reaction).ToListAsync());
        var keys = JsonSerializer.Serialize(await db.DataProtectionKeys.AsNoTracking().OrderBy(p => p.Id).ToListAsync());
        async Task State()
        {
            await using var read = env.Database();
            var actual = await read.NewsPosts.AsNoTracking().ToListAsync();
            Assert.That(actual.Count, Is.EqualTo(expected.Count));
            foreach(var row in actual) { Assert.That(expected.ContainsKey(row.Id), Is.True); Equal(Node(row), expected[row.Id]); }
            Assert.That(JsonSerializer.Serialize(await read.NewsReactions.AsNoTracking().OrderBy(p=>p.PostId).ThenBy(p=>p.VisitorId).ThenBy(p=>p.Reaction).ToListAsync()), Is.EqualTo(reactions));
            Assert.That(JsonSerializer.Serialize(await read.DataProtectionKeys.AsNoTracking().OrderBy(p=>p.Id).ToListAsync()), Is.EqualTo(keys));
        }
        async Task<JsonNode> Read(string path, bool admin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,path);
            if(admin) request.Headers.TryAddWithoutValidation("Cookie",authCookieName+"="+Auth("admin"));
            using var response = await client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
            Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("application/json; charset=utf-8"));
            await State(); return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }
        var published = await Read("/api/news?take=50",false);
        async Task Bad(string body, string message)
        {
            using var response=await Create("admin",body);
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest),await response.Content.ReadAsStringAsync());
            Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
            Assert.That(response.Headers.Location,Is.Null);
            Equal(JsonNode.Parse(await response.Content.ReadAsStringAsync()),new JsonObject{["errors"]=message}); await State();
        }
        string Input(string? title,string? slug=null,string? summary=null,string? body=null) => JsonSerializer.Serialize(new{title,slug,summary,bodyMarkdown=body});
        async Task Added(string input,string slug,string title,string summary="",string body="",string variant="admin",string type="application/json")
        {
            var before=DateTime.UtcNow;
            using var response=await Create(variant,input,type,accept:"application/xml");
            var after=DateTime.UtcNow; var raw=await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK),raw);
            Assert.That(response.Headers.Location,Is.Null);
            Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
            var actual=JsonNode.Parse(raw)!;
            var idText=actual["id"]!.GetValue<string>(); Assert.That(Guid.TryParseExact(idText,"D",out var id),Is.True);
            Assert.That(idText[14],Is.EqualTo('4')); Assert.That("89ab".Contains(idText[19]),Is.True); Assert.That(expected.ContainsKey(id),Is.False);
            var created=actual["createdAt"]!.GetValue<DateTime>();
            Assert.That(created.Kind,Is.EqualTo(DateTimeKind.Utc)); Assert.That(created,Is.InRange(before,after));
            var author=variant=="upperAdmin"?NewsContextServices.AdminEmail.ToUpperInvariant():NewsContextServices.AdminEmail;
            var wanted=Node(new{id,slug,title,summary,bodyMarkdown=body,publishedAt=(DateTime?)null,createdAt=created,updatedAt=created,authorEmail=author});
            Equal(actual,wanted);
            var stored=new DateTime(created.Ticks-created.Ticks%10,DateTimeKind.Utc);
            wanted["createdAt"]=JsonValue.Create(stored); wanted["updatedAt"]=JsonValue.Create(stored);
            expected.Add(id,wanted); await State(); snapshot=await env.Snapshot();
            Equal(await Read("/api/news/admin/posts/"+slug,true),wanted);
            using var hidden=await client.GetAsync("/api/news/"+slug);
            Assert.That(hidden.StatusCode,Is.EqualTo(HttpStatusCode.NotFound)); await State();
            Equal(await Read("/api/news?take=50",false),published);
        }
        foreach(var variant in new string?[]{null,"malformed","expired","unauthenticated"}) {
            using var response=await Create(variant,"{}"); await Problem(response,401); await State();
        }
        foreach(var variant in new[]{"member","noEmail","emailPrecedence"}) {
            using var response=await Create(variant,"{}"); Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty); Assert.That(response.Content.Headers.ContentType,Is.Null);
            Assert.That(response.Headers.Location?.ToString(),Is.EqualTo(new Uri(client.BaseAddress!,"/Account/AccessDenied?ReturnUrl=%2Fapi%2Fnews%2Fadmin%2Fposts").ToString())); await State();
        }
        foreach(var csrf in new[]{"missingHeader","missingCookie","tampered","identityMismatch"}) {
            using var response=await Create("admin","{",csrf:csrf); await Problem(response,400); await State();
        }
        foreach(var variant in new string?[]{"admin","member",null}) {
            using var response=await Create(variant,"{"); await Problem(response,400,Errors("$","Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 1.")); await State();
        }
        foreach(var body in new[]{"","null"}) { using var response=await Create("admin",body); await Problem(response,400,Errors("","A non-empty request body is required.")); await State(); }
        foreach(var type in new string?[]{null,"text/plain","application/xml"}) { using var response=await Create("admin","{}",type); await Problem(response,415); await State(); }
        using(var response=await Create("admin",null)) { await Problem(response,415); await State(); }
        using(var response=await Create("admin","{\"title\":123}")) { await Problem(response,400,Errors("$.title","The JSON value could not be converted to System.String. Path: $.title | LineNumber: 0 | BytePositionInLine: 12.")); await State(); }
        foreach(var body in new[]{"{}",Input(null),Input(" \u00a0\t")}) await Bad(body,"Title is required");
        await Bad(Input(new string('a',201)),"Title must be at most 200 characters");
        await Bad(Input(string.Concat(Enumerable.Repeat("😀",101))),"Title must be at most 200 characters");
        await Bad(Input("ok",summary:new string('a',501)),"Summary must be at most 500 characters");
        await Bad(Input("ok",summary:string.Concat(Enumerable.Repeat("😀",251))),"Summary must be at most 500 characters");
        await Bad(Input("ok",body:string.Concat(Enumerable.Repeat("😀",50000))+"a"),"Body must be at most 100000 characters");
        await Bad(Input("ok",body:new string(' ',100000)+"a"),"Body must be at most 100000 characters");
        await Bad(Input(" ","ADMIN",new string('a',501),new string('b',100001)),"Title is required");
        await Bad(Input("ok","ADMIN",new string('a',501),new string('b',100001)),"Summary must be at most 500 characters");
        await Bad(Input("ok","ADMIN",body:new string('b',100001)),"Body must be at most 100000 characters");
        foreach(var slug in new[]{"UPPER","a_b","a--b","-a","a-","é",new string('a',81)}) await Bad(Input("ok",slug),"Slug must be lowercase letters, digits and single dashes (max 80 characters)");
        foreach(var slug in new[]{"admin","context","rss"}) await Bad(Input("ok",slug),$"Slug '{slug}' is reserved");
        foreach(var slug in new[]{"post-00","post-60"}) await Bad(Input("ok",slug),$"Slug '{slug}' is already used");
        await Added(Input(" \u00a0Trim title\u00a0 "," trimmed-slug "," \u00a0Summary\u00a0 "," \n# Body\n "),"trimmed-slug","Trim title","Summary"," \n# Body\n ");
        await Bad(Input("duplicate","trimmed-slug"),"Slug 'trimmed-slug' is already used");
        await Added("{\"title\":\"Unknown fields\",\"slug\":\"unknown-fields\",\"id\":\"00000000-0000-0000-0000-000000000001\",\"authorEmail\":\"forged@example.test\",\"publishedAt\":\"2025-01-01T00:00:00Z\"}","unknown-fields","Unknown fields");
        await Added(Input("upper author","upper-author"),"upper-author","upper author",variant:"upperAdmin");
        await Added(Input("raw author","raw-author"),"raw-author","raw author",variant:"rawAdmin",type:"text/json");
        await Added("{\"Title\":\"old\",\"title\":\"new\",\"slug\":\"duplicate-binding\"}","duplicate-binding","new",type:"application/vnd.example+json");
        var maxTitle=string.Concat(Enumerable.Repeat("😀",100));var maxSummary=string.Concat(Enumerable.Repeat("😀",250));var maxBody=string.Concat(Enumerable.Repeat("😀",50000));
        await Added(Input(" "+maxTitle+" ",new string('x',80)," "+maxSummary+" ",maxBody),new string('x',80),maxTitle,maxSummary,maxBody);
        await Added(Input("Héllo  WORLD 😀 42!"," \t"),"h-llo-world-42","Héllo  WORLD 😀 42!");
        foreach(var pair in new[]{("Context","post-context"),("ADMIN","post-admin"),("rss","post-rss"),("😀","post"),("é","post-2"),("post 00","post-00-2"),("post 00","post-00-3")}) await Added(Input(pair.Item1),pair.Item2,pair.Item1);
        await Added(Input("explicit","collision-2"),"collision-2","explicit");
        await Added(Input("Collision"),"collision","Collision"); await Added(Input("Collision"),"collision-3","Collision");
        await Added(Input(new string('a',200)),new string('a',76),new string('a',200));
        await Added(Input(new string('a',200)),new string('a',76)+"-2",new string('a',200));
        var trimDash=new string('a',75)+" "+new string('b',124); await Added(Input(trimDash),new string('a',75),trimDash);
        var all=(await Read("/api/news/admin/posts",true)).AsArray(); Assert.That(all.Count,Is.EqualTo(expected.Count));
        foreach(var row in all) Equal(row,expected[Guid.Parse(row!["id"]!.GetValue<string>())]);
        Assert.That(all.Take(expected.Count-60).All(row=>row!["publishedAt"]==null),Is.True);
        await State();
    }
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if(host!=null) { await host.StopAsync();host.Dispose(); } verifier?.Dispose(); }
}

