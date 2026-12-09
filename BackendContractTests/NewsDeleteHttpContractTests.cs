// Frozen .NET reference: news-delete-parity-0dfba9f0dcae41a78402fd3a16abd0ee (17 cases).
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

[TestFixture, NonParallelizable, Category("NewsDeleteHttp")]
public sealed class NewsDeleteHttpContractTests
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
        // Integration runner must opt in explicitly; this guard precedes resources.
        if (Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION") != "fixture-owned-only") Assert.Ignore("Fresh fixture-owned deletion opt-in required");
        env = new NewsContractEnvironment(); settings = env.Config["context"]!.AsObject();
        Assert.That(settings["applicationName"]!.GetValue<string>(), Is.EqualTo("WebApp"));
        Assert.That(settings["keySource"]!.GetValue<string>(), Is.EqualTo("database"));
        Assert.That(settings["scheme"]!.GetValue<string>(), Is.EqualTo("Cookies"));
        Assert.That(settings["adminEmails"]!.GetValue<string>(), Is.EqualTo(NewsContextServices.AdminEmail));
        snapshot = env.Config["baselineSnapshot"]!.GetValue<string>(); // Each target starts from the same retained binary baseline.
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
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot)); expected = await State();
    }
    private sealed class OnlyNews : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(t => t != typeof(NewsController).GetTypeInfo() && t != typeof(NewsAdminController).GetTypeInfo() && t != typeof(NewsFeedController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Owned(Guid Id, string Slug, Guid Sentinel, string Visitor, string Other);
    private readonly Dictionary<string, Owned> owned = new(StringComparer.Ordinal);
    private readonly HashSet<string> absent = new(StringComparer.Ordinal);
    private JsonObject expected = null!;
    private string? Auth(string? variant) => variant == null ? null : settings["cookies"]![variant]!.GetValue<string>();
    private async Task<JsonObject> State()
    {
        await using var db = env.Database();
        return JsonSerializer.SerializeToNode(new {
            posts = await db.NewsPosts.AsNoTracking().OrderBy(x=>x.Slug).ToArrayAsync(),
            reactions = await db.NewsReactions.AsNoTracking().OrderBy(x=>x.PostId).ThenBy(x=>x.VisitorId).ThenBy(x=>x.Reaction).ToArrayAsync(),
            keys = await db.DataProtectionKeys.AsNoTracking().OrderBy(x=>x.Id).ToArrayAsync()
        }, Json)!.AsObject();
    }
    private async Task Unchanged() => Assert.That(JsonNode.DeepEquals(await State(), expected), Is.True, "Exact full persisted snapshot differs");
    private async Task<Owned> Seed(bool published = true)
    {
        if(expected != null) await Unchanged(); // Never absorb drift from the previous case into a fresh baseline.
        var id=Guid.NewGuid();var sentinel=Guid.NewGuid();var slug="delete-"+id.ToString("N");
        var item=new Owned(id,slug,sentinel,Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"));
        var prior=await State();
        await using var db=env.Database();
        Assert.That(await db.NewsPosts.AnyAsync(x=>x.Id==id||x.Id==sentinel||x.Slug==slug||x.Slug==slug+"-sentinel"),Is.False);
        var now=DateTime.UtcNow;
        foreach(var pair in new[]{(id,slug),(sentinel,slug+"-sentinel")})
            db.NewsPosts.Add(new NewsPost {Id=pair.Item1,Slug=pair.Item2,Title="Owned delete fixture",Summary="synthetic",BodyMarkdown="retained sentinel",AuthorEmail="another-author@example.test",CreatedAt=now,UpdatedAt=now,PublishedAt=published?now:null});
        foreach(var row in new[]{(id,item.Visitor,"like"),(id,item.Visitor,"love"),(id,item.Other,"like"),(sentinel,item.Visitor,"like")})
            db.NewsReactions.Add(new NewsReaction {PostId=row.Item1,VisitorId=row.Item2,Reaction=row.Item3,CreatedAt=now});
        await db.SaveChangesAsync();owned.Add(slug,item);expected=await State();
        // Every pre-existing row and key must survive fixture creation unchanged.
        foreach(var table in new[]{"posts","reactions","keys"}) foreach(var row in prior[table]!.AsArray())
            Assert.That(expected[table]!.AsArray().Any(x=>JsonNode.DeepEquals(x,row)),Is.True);
        var manifest=new {run=env.Run,fixture=GetType().Name,postId=id,slug,sentinel,visitor=item.Visitor,other=item.Other};
        TestContext.AddTestAttachment(await WriteManifest(manifest,id),"Fresh deletion ownership manifest");
        return item;
    }
    private static async Task<string> WriteManifest(object manifest,Guid id)
    {
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"news-delete-owned-"+id.ToString("N")+".json");
        await using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
        await JsonSerializer.SerializeAsync(file,manifest,Json);return path;
    }
    private async Task<string> Missing()
    {
        var slug="delete-absent-"+Guid.NewGuid().ToString("N");
        await using var db=env.Database();Assert.That(await db.NewsPosts.AnyAsync(x=>x.Slug==slug),Is.False);absent.Add(slug);return slug;
    }
    private async Task<HttpResponseMessage> Delete(string slug,string? reaction=null,string? identity=null,string csrf="valid",string? visitor=null,string? body=null)
    {
        // Check the whole DB before every potentially destructive request, including replay.
        await Unchanged();Assert.That(owned.ContainsKey(slug)||absent.Contains(slug),Is.True,"Target is not this fixture's manifest-owned/verified-absent slug");
        if(owned.TryGetValue(slug,out var item)) {
            await using var db=env.Database();var row=await db.NewsPosts.AsNoTracking().SingleOrDefaultAsync(x=>x.Slug==slug);
            if(row!=null)Assert.That(row.Id,Is.EqualTo(item.Id));
            Assert.That(item.Id,Is.Not.EqualTo(item.Sentinel));
        }
        using var context=new HttpRequestMessage(HttpMethod.Get,"/api/news/context");
        if(Auth(identity) is {} auth)context.Headers.TryAddWithoutValidation("Cookie",authCookieName+"="+auth);
        using var tokens=await client.SendAsync(context);Assert.That(tokens.StatusCode,Is.EqualTo(HttpStatusCode.OK));
        var token=JsonNode.Parse(await tokens.Content.ReadAsStringAsync())!["csrfToken"]!.GetValue<string>();
        var cookie=tokens.Headers.GetValues("Set-Cookie").Single().Split(';')[0];await Unchanged();
        var path=reaction==null?"/api/news/admin/posts/"+Uri.EscapeDataString(slug):"/api/news/"+Uri.EscapeDataString(slug)+"/reactions/"+Uri.EscapeDataString(reaction);
        if(absent.Contains(slug)) { await using var absentDb=env.Database(); Assert.That(await absentDb.NewsPosts.AnyAsync(x=>x.Slug==slug),Is.False,"Absent target changed before DELETE"); }
        using var request=new HttpRequestMessage(HttpMethod.Delete,path);
        var cookies=new List<string>();if(Auth(identity) is {} a)cookies.Add(authCookieName+"="+a);
        if(csrf!="missingCookie")cookies.Add(cookie);
        if(visitor!=null)cookies.Add(NewsController.VisitorCookieName+"="+visitor);
        request.Headers.TryAddWithoutValidation("Cookie",string.Join("; ",cookies));
        if(csrf!="missingHeader")request.Headers.TryAddWithoutValidation("RequestVerificationToken",csrf=="tampered"?"invalid":token);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For","2001:db8:"+Guid.NewGuid().ToString("N")[..4]+"::1");
        if(body!=null)request.Content=new StringContent(body,System.Text.Encoding.UTF8,"application/json");
        return await client.SendAsync(request);
    }
    private void RemoveExpected(Owned item,bool post,string? visitor=null,string? reaction=null)
    {
        var reactions=expected["reactions"]!.AsArray();
        foreach(var row in reactions.Where(x=>x!["postId"]!.GetValue<Guid>()==item.Id && (post || (x["visitorId"]!.GetValue<string>()==visitor && x["reaction"]!.GetValue<string>()==reaction))).ToArray())reactions.Remove(row);
        if(post){var rows=expected["posts"]!.AsArray();rows.Remove(rows.Single(x=>x!["id"]!.GetValue<Guid>()==item.Id));}
    }
    private static async Task JsonResponse(HttpResponseMessage response,int status,JsonNode expectedBody)
    {
        Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()),expectedBody),Is.True);
        Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);
    }
    private static async Task Problem(HttpResponseMessage response,int status)
    {
        Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
        var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();Assert.That(body["traceId"]!.GetValue<string>(),Is.Not.Empty);body.Remove("traceId");
        var title=status==404?"Not Found":status==401?"Unauthorized":"Bad Request";
        var section=status==404?"15.5.5":status==401?"15.5.2":"15.5.1";
        Assert.That(JsonNode.DeepEquals(body,new JsonObject { ["type"]="https://tools.ietf.org/html/rfc9110#section-"+section,["title"]=title,["status"]=status}),Is.True);
    }
    private async Task ReactionResult(HttpResponseMessage response,Owned item,string visitor)
    {
        var rows=expected["reactions"]!.AsArray().Where(x=>x!["postId"]!.GetValue<Guid>()==item.Id).ToArray();
        var counts=new JsonObject();foreach(var reaction in NewsReactions.Allowed)counts[reaction]=rows.Count(x=>x!["reaction"]!.GetValue<string>()==reaction);
        var mine=rows.Where(x=>x!["visitorId"]!.GetValue<string>()==visitor).Select(x=>x!["reaction"]!.GetValue<string>()).ToArray();
        // Existing fixture gives at most one remaining mine value: no SQL-order assumption.
        await JsonResponse(response,200,new JsonObject { ["counts"]=counts,["mine"]=JsonSerializer.SerializeToNode(mine)});await Unchanged();
    }
    [Test,Category("NewsReactionDeleteHttp")]
    public async Task ReactionDeleteAndReplayOnlyRemoveExactOwnedTuple()
    {
        var item=await Seed();
        for(var i=0;i<2;i++){using var response=await Delete(item.Slug,"like",visitor:item.Visitor,body:"{");RemoveExpected(item,false,item.Visitor,"like");await ReactionResult(response,item,item.Visitor);}
    }
    [Test,Category("NewsReactionDeleteHttp")]
    public async Task DifferentVisitorCannotRemoveAnotherVisitorsReaction()
    {
        var item=await Seed();var visitor=Guid.NewGuid().ToString("N");using var response=await Delete(item.Slug,"like",visitor:visitor);await ReactionResult(response,item,visitor);
    }
    [TestCase("missingHeader"),TestCase("missingCookie"),TestCase("tampered"),Category("NewsReactionDeleteHttp")]
    public async Task ReactionCsrfRejectsWithoutMutation(string csrf)
    {var item=await Seed();using var response=await Delete(item.Slug,"like",csrf:csrf,visitor:item.Visitor);await Problem(response,400);await Unchanged();}
    [TestCase("LIKE"),TestCase("unknown"),Category("NewsReactionDeleteHttp")]
    public async Task InvalidReactionDoesNotMutate(string reaction)
    {var item=await Seed();using var response=await Delete(item.Slug,reaction,visitor:item.Visitor);await JsonResponse(response,400,new JsonObject {["errors"]=$"Unknown reaction '{reaction}'"});await Unchanged();}
    [TestCase(false),TestCase(true),Category("NewsReactionDeleteHttp")]
    public async Task DraftOrAbsentPostCannotBeUnreacted(bool missing)
    {var item=await Seed(false);using var response=await Delete(missing?await Missing():item.Slug,"like",visitor:item.Visitor);await Problem(response,404);await Unchanged();}
    [TestCase(false),TestCase(true),Category("NewsAdminDeleteHttp")]
    public async Task AdminDeleteRemovesOnlyOwnedPostAndChildrenAndReplayIsNotFound(bool published)
    {
        var item=await Seed(published);using(var response=await Delete(item.Slug,identity:"admin",body:"{")) {
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NoContent));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);
            RemoveExpected(item,true);await Unchanged();
        }
        using var replay=await Delete(item.Slug,identity:"admin");await JsonResponse(replay,404,new JsonObject {["errors"]=$"News post '{item.Slug}' not found"});await Unchanged();
    }
    [TestCase("missingHeader"),TestCase("missingCookie"),TestCase("tampered"),Category("NewsAdminDeleteHttp")]
    public async Task AdminCsrfRejectsWithoutMutation(string csrf)
    {var item=await Seed();using var response=await Delete(item.Slug,identity:"admin",csrf:csrf);await Problem(response,400);await Unchanged();}
    [Test,Category("NewsAdminDeleteHttp")]
    public async Task AnonymousAdminDeleteIsUnauthorized()
    {var item=await Seed();using var response=await Delete(item.Slug);await Problem(response,401);await Unchanged();}
    [Test,Category("NewsAdminDeleteHttp")]
    public async Task NonAdminDeleteUsesLegacyAccessDeniedRedirect()
    {
        var item=await Seed();using var response=await Delete(item.Slug,identity:"member");Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.ToString(),Is.EqualTo(new Uri(client.BaseAddress!,"/Account/AccessDenied?ReturnUrl=%2Fapi%2Fnews%2Fadmin%2Fposts%2F"+item.Slug).ToString()));
        Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);await Unchanged();
    }
    [Test,Category("NewsAdminDeleteHttp")]
    public async Task AdminAbsentPostReturnsExactErrorWithoutMutation()
    {await Seed();var slug=await Missing();using var response=await Delete(slug,identity:"admin");await JsonResponse(response,404,new JsonObject {["errors"]=$"News post '{slug}' not found"});await Unchanged();}
    [OneTimeTearDown] public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}verifier?.Dispose();}
}
