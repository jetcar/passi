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

[TestFixture, NonParallelizable, Category("NewsAdminPublicationHttp")]
public sealed class NewsAdminPublicationHttpContractTests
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
                ["NewsAdminEmails"] = NewsContextServices.AdminEmail, ["PublicUrlBase"] = env.Config["publicUrlBase"]?.GetValue<string>(), ["IdentityUrlBase"] = env.Config["identityUrlBase"]?.GetValue<string>() }).Build()) { PrefferAppsettingFile = true };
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
        { foreach (var type in feature.Controllers.Where(t => t != typeof(NewsController).GetTypeInfo() && t != typeof(NewsAdminController).GetTypeInfo() && t != typeof(NewsFeedController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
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
    private async Task<HttpResponseMessage> Transition(string? variant, string? body, string? type = "application/json", string csrf = "valid", string? accept = null, string slug = "post-59", bool publish = true)
    {
        var pair = await Pair(csrf == "identityMismatch" ? null : variant);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/news/admin/posts/" + Uri.EscapeDataString(slug) + (publish ? "/publish" : "/unpublish"));
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-publication-" + env.Run);
        var cookies = new List<string>();
        if (Auth(variant) is { } auth) cookies.Add(authCookieName + "=" + auth);
        if (csrf != "missingCookie") cookies.Add(pair.Cookie);
        request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (csrf != "missingHeader") request.Headers.TryAddWithoutValidation("RequestVerificationToken", csrf == "tampered" ? "not-a-token" : csrf == "emptyHeader" ? "" : pair.Token);
        if (csrf == "form") { body = "__RequestVerificationToken=" + Uri.EscapeDataString(pair.Token); type = "application/x-www-form-urlencoded"; request.Headers.Remove("RequestVerificationToken"); }
        if (body != null) {
            request.Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
            if (type != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(), Is.EqualTo("news-publication-" + env.Run));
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
    public async Task PublicationTransitionsPreserveRowsAndDriveVisibility()
    {
        await using var db=env.Database();
        var expected=(await db.NewsPosts.AsNoTracking().ToListAsync()).ToDictionary(p=>p.Id,p=>Node(p));
        var reactionRows=await db.NewsReactions.AsNoTracking().OrderBy(p=>p.PostId).ThenBy(p=>p.VisitorId).ThenBy(p=>p.Reaction).ToListAsync();
        var reactions=JsonSerializer.Serialize(reactionRows);var keys=JsonSerializer.Serialize(await db.DataProtectionKeys.AsNoTracking().OrderBy(p=>p.Id).ToListAsync());
        Assert.That(reactionRows.Any(p=>p.PostId==env.Id(59))&&reactionRows.Any(p=>p.PostId==env.Id(62)),Is.True);
        async Task State()
        {
            await using var read=env.Database();var rows=await read.NewsPosts.AsNoTracking().ToListAsync();Assert.That(rows.Count,Is.EqualTo(expected.Count));
            foreach(var row in rows) Equal(Node(row),expected[row.Id]);
            Assert.That(JsonSerializer.Serialize(await read.NewsReactions.AsNoTracking().OrderBy(p=>p.PostId).ThenBy(p=>p.VisitorId).ThenBy(p=>p.Reaction).ToListAsync()),Is.EqualTo(reactions));
            Assert.That(JsonSerializer.Serialize(await read.DataProtectionKeys.AsNoTracking().OrderBy(p=>p.Id).ToListAsync()),Is.EqualTo(keys));
        }
        JsonNode Summary(JsonNode row)
        {
            var id=Guid.Parse(row["id"]!.GetValue<string>());
            return Node(new{slug=row["slug"]!.GetValue<string>(),title=row["title"]!.GetValue<string>(),summary=row["summary"]!.GetValue<string>(),publishedAt=row["publishedAt"]!.GetValue<DateTime>(),
                reactions=new{counts=new[]{"like","love","celebrate","rocket","eyes"}.ToDictionary(k=>k,k=>reactionRows.Count(r=>r.PostId==id&&r.Reaction==k)),mine=Array.Empty<string>()}});
        }
        async Task<JsonNode> Read(string path,bool admin,int status=200)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,path);if(admin)request.Headers.TryAddWithoutValidation("Cookie",authCookieName+"="+Auth("admin"));
            using var response=await client.SendAsync(request);var raw=await response.Content.ReadAsStringAsync();Assert.That((int)response.StatusCode,Is.EqualTo(status),raw);
            Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);Assert.That(response.Headers.Location,Is.Null);
            Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo(status==404&&!admin?"application/problem+json; charset=utf-8":"application/json; charset=utf-8"));await State();return JsonNode.Parse(raw)!;
        }
        async Task Visibility(int index)
        {
            var row=expected[env.Id(index)];var slug=row["slug"]!.GetValue<string>();Equal(await Read("/api/news/admin/posts/"+slug,true),row);
            if(row["publishedAt"]==null)await Read("/api/news/"+slug,false,404);
            else {var detail=Summary(row);detail["html"]=$"<p>private-body-{index}</p>\n";Equal(await Read("/api/news/"+slug,false),detail);}
            var visible=expected.Values.Where(p=>p["publishedAt"]!=null).OrderByDescending(p=>p["publishedAt"]!.GetValue<DateTime>()).ToList();
            for(var skip=0;skip<100;skip+=50) Equal(await Read($"/api/news?skip={skip}&take=50",false),new JsonArray(visible.Skip(skip).Take(50).Select(Summary).ToArray()));
            using var rss=await client.GetAsync("/news/rss.xml");Assert.That(rss.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(rss.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/rss+xml; charset=utf-8"));Assert.That(rss.Headers.Contains("Set-Cookie"),Is.False);
            var channel=new System.Xml.Linq.XElement("channel",new System.Xml.Linq.XElement("title","Passi News"),new System.Xml.Linq.XElement("link",env.ExpectedPublicBase+"/news"),new System.Xml.Linq.XElement("description","Updates and releases from Passi, passwordless login approved on your phone."),
                visible.Take(20).Select(p=>new System.Xml.Linq.XElement("item",new System.Xml.Linq.XElement("title",p["title"]!.GetValue<string>()),new System.Xml.Linq.XElement("link",env.ExpectedPublicBase+"/news/"+p["slug"]!.GetValue<string>()),new System.Xml.Linq.XElement("guid",new System.Xml.Linq.XAttribute("isPermaLink","true"),env.ExpectedPublicBase+"/news/"+p["slug"]!.GetValue<string>()),new System.Xml.Linq.XElement("pubDate",p["publishedAt"]!.GetValue<DateTime>().ToString("R",System.Globalization.CultureInfo.InvariantCulture)),new System.Xml.Linq.XElement("description",p["summary"]!.GetValue<string>()))));
            var document=new System.Xml.Linq.XDocument(new System.Xml.Linq.XDeclaration("1.0","utf-8",null),new System.Xml.Linq.XElement("rss",new System.Xml.Linq.XAttribute("version","2.0"),channel));
            Assert.That(await rss.Content.ReadAsStringAsync(),Is.EqualTo(document.Declaration+"\n"+document.Root));await State();
        }
        async Task Changed(int index,bool publish,string? body=null,string? type=null,string csrf="valid",string variant="admin")
        {
            var id=env.Id(index);var prior=expected[id];var oldUpdated=prior["updatedAt"]!.GetValue<DateTime>();var before=DateTime.UtcNow;
            using var response=await Transition(variant,body,type,csrf,slug:prior["slug"]!.GetValue<string>(),publish:publish);var after=DateTime.UtcNow;var raw=await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK),raw);Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
            var actual=JsonNode.Parse(raw)!;var updated=actual["updatedAt"]!.GetValue<DateTime>();Assert.That(updated.Kind,Is.EqualTo(DateTimeKind.Utc));Assert.That(updated,Is.InRange(before,after));
            if(oldUpdated<before)Assert.That(updated,Is.GreaterThan(oldUpdated));
            var wanted=prior.DeepClone();wanted["updatedAt"]=JsonValue.Create(updated);
            if(!publish)wanted["publishedAt"]=null;
            else if(prior["publishedAt"]==null) {var published=actual["publishedAt"]!.GetValue<DateTime>();Assert.That(published.Kind,Is.EqualTo(DateTimeKind.Utc));Assert.That(published,Is.InRange(before,updated));wanted["publishedAt"]=JsonValue.Create(published);}
            Equal(actual,wanted);
            wanted["updatedAt"]=JsonValue.Create(new DateTime(updated.Ticks-updated.Ticks%10,DateTimeKind.Utc));
            if(wanted["publishedAt"]!=null){var p=wanted["publishedAt"]!.GetValue<DateTime>();wanted["publishedAt"]=JsonValue.Create(new DateTime(p.Ticks-p.Ticks%10,DateTimeKind.Utc));}
            expected[id]=wanted;await State();snapshot=await env.Snapshot();await Visibility(index);
        }
        await Visibility(59);await Visibility(62);
        foreach(var publish in new[]{true,false}) {
            foreach(var variant in new string?[]{null,"malformed","expired","unauthenticated"}) {using var response=await Transition(variant,"{",publish:publish);await Problem(response,401);await State();}
            foreach(var variant in new[]{"member","noEmail","emailPrecedence"}) {
                using var response=await Transition(variant,"{",publish:publish);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);
                Assert.That(response.Headers.Location?.ToString(),Is.EqualTo(new Uri(client.BaseAddress!,"/Account/AccessDenied?ReturnUrl=%2Fapi%2Fnews%2Fadmin%2Fposts%2Fpost-59%2F"+(publish?"publish":"unpublish")).ToString()));await State();
            }
            foreach(var csrf in new[]{"missingHeader","missingCookie","tampered","identityMismatch","emptyHeader"}) {using var response=await Transition("admin","{",csrf:csrf,publish:publish);await Problem(response,400);await State();}
            foreach(var slug in new[]{"missing","POST-59"}) {
                using var response=await Transition("admin","{",slug:slug,publish:publish);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NotFound));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Equal(JsonNode.Parse(await response.Content.ReadAsStringAsync()),new JsonObject{["errors"]=$"News post '{slug}' not found"});await State();
            }
        }
        // These actions bind only the route slug; JSON is not a request DTO.
        await Changed(59,true);await Changed(59,true,"{","application/json",variant:"upperAdmin");
        await Changed(62,false);await Changed(62,false,"[]","application/json",variant:"rawAdmin");
        await Changed(62,true,"{\"published\":false,\"title\":\"forged\",\"authorEmail\":\"forged@example.test\"}","application/json");
        var firstPublication=expected[env.Id(62)]["publishedAt"]!.GetValue<DateTime>();
        await Changed(62,true,"not-json","text/plain");await Changed(62,true,"null","application/json");
        await Changed(62,false,"<ignored/>","application/xml");await Changed(62,false,"true","application/json");
        await Changed(62,true,csrf:"form");Assert.That(expected[env.Id(62)]["publishedAt"]!.GetValue<DateTime>(),Is.GreaterThan(firstPublication));
        await Changed(59,false,csrf:"form");await Changed(59,false,"ignored",null);
        await Changed(59,true);await Changed(59,true,"{","application/json");
        var all=(await Read("/api/news/admin/posts",true)).AsArray();Assert.That(all.Count,Is.EqualTo(expected.Count));foreach(var row in all)Equal(row,expected[Guid.Parse(row!["id"]!.GetValue<string>())]);await State();
    }
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}verifier?.Dispose();}
}
