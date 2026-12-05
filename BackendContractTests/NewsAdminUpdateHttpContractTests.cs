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

[TestFixture, NonParallelizable, Category("NewsAdminUpdateHttp")]
public sealed class NewsAdminUpdateHttpContractTests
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
    private async Task<HttpResponseMessage> Update(string? variant, string? body, string? type = "application/json", string csrf = "valid", string? accept = null, string slug = "post-00")
    {
        var pair = await Pair(csrf == "identityMismatch" ? null : variant);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/news/admin/posts/" + Uri.EscapeDataString(slug));
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-update-" + env.Run);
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
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-update-" + env.Run));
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
    public async Task UpdatesPreserveIdentityPublicationAndReactions()
    {
        await using var db=env.Database();
        var expected=(await db.NewsPosts.AsNoTracking().ToListAsync()).ToDictionary(p=>p.Id,p=>Node(p));
        var reactions=JsonSerializer.Serialize(await db.NewsReactions.AsNoTracking().OrderBy(p=>p.PostId).ThenBy(p=>p.VisitorId).ThenBy(p=>p.Reaction).ToListAsync());
        var keys=JsonSerializer.Serialize(await db.DataProtectionKeys.AsNoTracking().OrderBy(p=>p.Id).ToListAsync());
        Assert.That(await db.NewsReactions.AnyAsync(p=>p.PostId==env.Id(0)),Is.True,"Published target must have actual reaction foreign keys");
        async Task State()
        {
            await using var read=env.Database();var actual=await read.NewsPosts.AsNoTracking().ToListAsync();
            Assert.That(actual.Count,Is.EqualTo(expected.Count));
            foreach(var row in actual) Equal(Node(row),expected[row.Id]);
            Assert.That(JsonSerializer.Serialize(await read.NewsReactions.AsNoTracking().OrderBy(p=>p.PostId).ThenBy(p=>p.VisitorId).ThenBy(p=>p.Reaction).ToListAsync()),Is.EqualTo(reactions));
            Assert.That(JsonSerializer.Serialize(await read.DataProtectionKeys.AsNoTracking().OrderBy(p=>p.Id).ToListAsync()),Is.EqualTo(keys));
        }
        async Task<JsonNode> Read(string path,bool admin,int status=200)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,path);
            if(admin) request.Headers.TryAddWithoutValidation("Cookie",authCookieName+"="+Auth("admin"));
            using var response=await client.SendAsync(request);var raw=await response.Content.ReadAsStringAsync();
            Assert.That((int)response.StatusCode,Is.EqualTo(status),raw);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);
            Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo(status==404&&!admin?"application/problem+json; charset=utf-8":"application/json; charset=utf-8"));
            await State();return JsonNode.Parse(raw)!;
        }
        var originalPublic=(await Read("/api/news/post-00",false)).DeepClone();
        string Input(string? title,string? slug=null,string? summary=null,string? body=null)=>JsonSerializer.Serialize(new{title,slug,summary,bodyMarkdown=body});
        async Task Bad(string body,string message,string slug="post-00",int status=400)
        {
            using var response=await Update("admin",body,slug:slug);var raw=await response.Content.ReadAsStringAsync();
            Assert.That((int)response.StatusCode,Is.EqualTo(status),raw);Assert.That(response.Headers.Location,Is.Null);
            Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
            Equal(JsonNode.Parse(raw),new JsonObject{["errors"]=message});await State();
        }
        async Task Changed(Guid id,string current,string input,string slug,string title,string summary="",string body="",string html="",string variant="admin",string type="application/json")
        {
            var before=DateTime.UtcNow;using var response=await Update(variant,input,type,accept:"application/xml",slug:current);var after=DateTime.UtcNow;
            var raw=await response.Content.ReadAsStringAsync();Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK),raw);
            Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(response.Headers.Location,Is.Null);
            var actual=JsonNode.Parse(raw)!;var updated=actual["updatedAt"]!.GetValue<DateTime>();
            Assert.That(updated.Kind,Is.EqualTo(DateTimeKind.Utc));Assert.That(updated,Is.InRange(before,after));
            var wanted=expected[id].DeepClone();wanted["slug"]=slug;wanted["title"]=title;wanted["summary"]=summary;wanted["bodyMarkdown"]=body;wanted["updatedAt"]=JsonValue.Create(updated);
            Equal(actual,wanted);
            wanted["updatedAt"]=JsonValue.Create(new DateTime(updated.Ticks-updated.Ticks%10,DateTimeKind.Utc));expected[id]=wanted;
            await State();snapshot=await env.Snapshot();Equal(await Read("/api/news/admin/posts/"+slug,true),wanted);
            if(wanted["publishedAt"]==null) await Read("/api/news/"+slug,false,404);
            else {
                var publicExpected=originalPublic.DeepClone();publicExpected["slug"]=slug;publicExpected["title"]=title;publicExpected["summary"]=summary;publicExpected["html"]=html;
                Equal(await Read("/api/news/"+slug,false),publicExpected);
            }
            if(current!=slug) {
                Equal(await Read("/api/news/admin/posts/"+current,true,404),new JsonObject{["errors"]=$"News post '{current}' not found"});
                await Read("/api/news/"+current,false,404);
            }
        }
        foreach(var variant in new string?[]{null,"malformed","expired","unauthenticated"}) {using var response=await Update(variant,"{}");await Problem(response,401);await State();}
        foreach(var variant in new[]{"member","noEmail","emailPrecedence"}) {
            using var response=await Update(variant,"{}");Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);
            Assert.That(response.Headers.Location?.ToString(),Is.EqualTo(new Uri(client.BaseAddress!,"/Account/AccessDenied?ReturnUrl=%2Fapi%2Fnews%2Fadmin%2Fposts%2Fpost-00").ToString()));await State();
        }
        foreach(var csrf in new[]{"missingHeader","missingCookie","tampered","identityMismatch"}) {using var response=await Update("admin","{",csrf:csrf);await Problem(response,400);await State();}
        foreach(var variant in new string?[]{"admin","member",null}) {using var response=await Update(variant,"{");await Problem(response,400,Errors("$","Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 1."));await State();}
        foreach(var body in new[]{"","null"}) {using var response=await Update("admin",body);await Problem(response,400,Errors("","A non-empty request body is required."));await State();}
        foreach(var type in new string?[]{null,"text/plain","application/xml"}) {using var response=await Update("admin","{}",type);await Problem(response,415);await State();}
        using(var response=await Update("admin",null)) {await Problem(response,415);await State();}
        using(var response=await Update("admin","{\"title\":123}")) {await Problem(response,400,Errors("$.title","The JSON value could not be converted to System.String. Path: $.title | LineNumber: 0 | BytePositionInLine: 12."));await State();}
        foreach(var slug in new[]{"post-00","post-60","missing","POST-00"}) await Bad("{}","Title is required",slug);
        await Bad(Input("ok"),"News post 'missing' not found","missing",404);
        await Bad(Input("ok","ADMIN"),"News post 'missing' not found","missing",404);
        await Bad(Input("ok"),"News post 'POST-00' not found","POST-00",404);
        await Bad(Input(" \u00a0"),"Title is required");
        await Bad(Input(new string('a',201)),"Title must be at most 200 characters");
        await Bad(Input(string.Concat(Enumerable.Repeat("😀",101))),"Title must be at most 200 characters");
        await Bad(Input("ok",summary:new string('a',501)),"Summary must be at most 500 characters");
        await Bad(Input("ok",summary:string.Concat(Enumerable.Repeat("😀",251))),"Summary must be at most 500 characters");
        await Bad(Input("ok",body:string.Concat(Enumerable.Repeat("😀",50000))+"a"),"Body must be at most 100000 characters");
        await Bad(Input("ok",body:new string(' ',100000)+"a"),"Body must be at most 100000 characters");
        await Bad(Input(" ","ADMIN",new string('a',501),new string('b',100001)),"Title is required","missing");
        await Bad(Input("ok","ADMIN",new string('a',501),new string('b',100001)),"Summary must be at most 500 characters","missing");
        await Bad(Input("ok","ADMIN",body:new string('b',100001)),"Body must be at most 100000 characters","missing");
        foreach(var slug in new[]{"UPPER","a_b","a--b","-a","a-","é",new string('a',81)}) await Bad(Input("changed",slug,"changed","changed"),"Slug must be lowercase letters, digits and single dashes (max 80 characters)");
        foreach(var slug in new[]{"context","admin","rss"}) await Bad(Input("changed",slug),$"Slug '{slug}' is reserved");
        foreach(var slug in new[]{"post-01","post-60"}) await Bad(Input("changed",slug,"changed","changed"),$"Slug '{slug}' is already used");
        await Changed(env.Id(0),"post-00",Input(" \u00a0Trim title\u00a0 "," post-00 "," \u00a0Trim summary\u00a0 ","**ok**"),"post-00","Trim title","Trim summary","**ok**","<p><strong>ok</strong></p>\n",variant:"upperAdmin");
        await Changed(env.Id(0),"post-00",Input("Title changes without slug generation"," \t"),"post-00","Title changes without slug generation",variant:"rawAdmin",type:"text/json");
        await Changed(env.Id(0),"post-00","{\"Title\":\"old\",\"title\":\"new\",\"id\":\"00000000-0000-0000-0000-000000000001\",\"authorEmail\":\"forged@example.test\",\"createdAt\":\"2000-01-01T00:00:00Z\",\"publishedAt\":null}","post-00","new",type:"application/vnd.example+json");
        await Changed(env.Id(0),"post-00",Input("Renamed published","renamed-published","published summary","# Heading"),"renamed-published","Renamed published","published summary","# Heading","<h1>Heading</h1>\n");
        await Bad(Input("try old"),"News post 'post-00' not found","post-00",404);
        await Bad(Input("changed","renamed-published"),"Slug 'renamed-published' is already used","post-60");
        await Changed(env.Id(60),"post-60",Input("Draft title",null,"Draft summary"," \n# Draft\n "),"post-60","Draft title","Draft summary"," \n# Draft\n ");
        await Changed(env.Id(60),"post-60",Input("Draft rename","renamed-draft"),"renamed-draft","Draft rename");
        var maxTitle=string.Concat(Enumerable.Repeat("😀",100));var maxSummary=string.Concat(Enumerable.Repeat("😀",250));var maxBody=string.Concat(Enumerable.Repeat("😀",50000));var maxSlug=new string('x',80);
        await Changed(env.Id(60),"renamed-draft",Input(" "+maxTitle+" ",maxSlug," "+maxSummary+" ",maxBody),maxSlug,maxTitle,maxSummary,maxBody);
        await Bad(Input("bad","renamed-published"),"Slug 'renamed-published' is already used",maxSlug);
        await Changed(env.Id(60),maxSlug,Input("Final draft",maxSlug),maxSlug,"Final draft");
        var previousUpdate=expected[env.Id(60)]["updatedAt"]!.GetValue<DateTime>();
        await Changed(env.Id(60),maxSlug,Input("Final draft",maxSlug),maxSlug,"Final draft");
        Assert.That(expected[env.Id(60)]["updatedAt"]!.GetValue<DateTime>(),Is.GreaterThan(previousUpdate),"No-op update still refreshes UpdatedAt");
        var all=(await Read("/api/news/admin/posts",true)).AsArray();Assert.That(all.Count,Is.EqualTo(expected.Count));
        foreach(var row in all) Equal(row,expected[Guid.Parse(row!["id"]!.GetValue<string>())]);
        await State();
    }
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}verifier?.Dispose();}
}

