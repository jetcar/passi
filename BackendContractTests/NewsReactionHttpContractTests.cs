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
using Npgsql;
using Services;
using WebApp;
using WebApp.Controllers;
using WebApp.News;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("NewsReactionHttp")]
public sealed class NewsReactionHttpContractTests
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
        { foreach (var type in feature.Controllers.Where(t => t != typeof(NewsController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }
    [Test]
    public async Task PutReactionsPreservesRowsAndEnforcesAntiforgeryAndRateBoundary()
    {
        await using var db = env.Database();
        var posts = JsonSerializer.Serialize(await db.NewsPosts.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync());
        var keys = JsonSerializer.Serialize(await db.DataProtectionKeys.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync());
        var expected = (await db.NewsReactions.AsNoTracking().ToArrayAsync()).ToList();
        async Task State()
        {
            await using var read = env.Database();
            Assert.That(JsonSerializer.Serialize(await read.NewsPosts.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync()), Is.EqualTo(posts));
            Assert.That(JsonSerializer.Serialize(await read.DataProtectionKeys.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync()), Is.EqualTo(keys));
            string Rows(IEnumerable<NewsReaction> rows) => JsonSerializer.Serialize(rows.OrderBy(x => x.PostId).ThenBy(x => x.VisitorId).ThenBy(x => x.Reaction));
            Assert.That(Rows(await read.NewsReactions.AsNoTracking().ToArrayAsync()), Is.EqualTo(Rows(expected)));
        }
        async Task<(string Cookie,string Token)> Pair(string? auth = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,"/api/news/context");
            if(auth != null) request.Headers.Add("Cookie",authCookieName+"="+settings["cookies"]![auth]!.GetValue<string>());
            using var response = await client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            var cookie=response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            await State(); return(cookie,body["csrfToken"]!.GetValue<string>());
        }
        var pair=await Pair(); var other=await Pair(); var admin=await Pair("admin");
        var fixedVisitor = new string('a',32);
        async Task Put(string slug="post-01",string reaction="like",string? visitor=null,int status=200,
            string? csrf="valid",string? form=null,string? body=null,string? accept=null,string? auth=null,
            string ip="198.51.100.10",string method="PUT",bool issueVisitor=false,HttpContent? content=null,bool bindingFailure=false)
        {
            var before=DateTime.UtcNow;
            using var request=new HttpRequestMessage(new HttpMethod(method),$"/api/news/{slug}/reactions/{reaction}");
            var cookie=csrf=="cross" ? other.Cookie : pair.Cookie;
            if(csrf=="admin") cookie=admin.Cookie;
            if(csrf!="missingCookie") request.Headers.TryAddWithoutValidation("Cookie",cookie+(visitor==null?"":"; passi_news_visitor="+visitor)+(auth==null?"":"; "+authCookieName+"="+settings["cookies"]![auth]!.GetValue<string>()));
            if(csrf is not (null or "form")) request.Headers.TryAddWithoutValidation("RequestVerificationToken",csrf switch {"bad"=>"invalid", "empty"=>"", "admin"=>admin.Token,_=>pair.Token});
            request.Headers.Add("X-Forwarded-For",ip); request.Headers.Add("X-Correlation-ID","news-reaction-contract");
            if(accept!=null)request.Headers.Add("Accept",accept);
            if(content!=null)request.Content=content;
            else if(form!=null)request.Content=new FormUrlEncodedContent(new Dictionary<string,string>{{"__RequestVerificationToken",form=="valid"?pair.Token:form}});
            else if(body!=null)request.Content=new StringContent(body,System.Text.Encoding.UTF8,"application/json");
            using var response=await client.SendAsync(request); var after=DateTime.UtcNow;
            var text=await response.Content.ReadAsStringAsync();
            Assert.That((int)response.StatusCode,Is.EqualTo(status),text);
            Assert.That(response.Headers.GetValues("X-Correlation-ID").Single(),Is.EqualTo("news-reaction-contract"));
            Assert.That(response.Headers.Location,Is.Null);
            Assert.That(response.Headers.CacheControl,Is.Null);
            var cookies=response.Headers.TryGetValues("Set-Cookie",out var values)?values.ToArray():[];
            var actualVisitor=visitor;
            if(issueVisitor)
            {
                Assert.That(cookies,Has.Length.EqualTo(1));
                var segments=cookies[0].Split(';',StringSplitOptions.TrimEntries);
                actualVisitor=segments[0].Split('=')[1];
                Assert.That(actualVisitor,Does.Match("\\A[0-9a-f]{32}\\z"));
                Assert.That(segments[0].Split('=')[0],Is.EqualTo("passi_news_visitor"));
                Assert.That(segments.Skip(1),Is.EquivalentTo(new[]{"max-age=31536000","path=/","secure","samesite=lax","httponly"}));
            }
            else Assert.That(cookies,Is.Empty);
            if(status==200)
            {
                Assert.That(response.Content.Headers.ContentType!.ToString(),Is.EqualTo("application/json; charset=utf-8"));
                var post=await db.NewsPosts.AsNoTracking().SingleAsync(x=>x.Slug==slug);
                var old=expected.SingleOrDefault(x=>x.PostId==post.Id&&x.VisitorId==actualVisitor&&x.Reaction==reaction);
                if(old==null)
                {
                    await using var read=env.Database();
                    var added=await read.NewsReactions.AsNoTracking().SingleAsync(x=>x.PostId==post.Id&&x.VisitorId==actualVisitor&&x.Reaction==reaction);
                    Assert.That(added.CreatedAt,Is.InRange(before.AddTicks(-10),after)); expected.Add(added);
                }
                var projected=new { counts=NewsReactions.Allowed.ToDictionary(k=>k,k=>expected.Count(x=>x.PostId==post.Id&&x.Reaction==k)),mine=expected.Where(x=>x.PostId==post.Id&&x.VisitorId==actualVisitor).Select(x=>x.Reaction).ToArray() };
                var actual=JsonNode.Parse(text)!; var wanted=JsonSerializer.SerializeToNode(projected)!;
                Assert.That(actual.AsObject().Select(x=>x.Key),Is.EquivalentTo(new[]{"counts","mine"}));
                Assert.That(JsonNode.DeepEquals(actual["counts"],wanted["counts"]),Is.True,text);
                Assert.That(actual["mine"]!.AsArray().Select(x=>x!.GetValue<string>()),Is.EquivalentTo(projected.mine));
            }
            else if(status==429) Assert.That(JsonNode.DeepEquals(JsonNode.Parse(text),JsonNode.Parse("{\"errors\":\"Too many reactions, try again in a minute\"}")),Is.True,text);
            else if(status==400 && reaction is "unknown" or "LIKE") Assert.That(JsonNode.Parse(text)!["errors"]!.GetValue<string>(),Is.EqualTo($"Unknown reaction '{reaction}'"));
            else if(bindingFailure)
            {
                var problem=JsonNode.Parse(text)!.AsObject();
                Assert.That(problem.Select(x=>x.Key),Is.EquivalentTo(new[]{"type","title","status","errors","traceId"}));
                Assert.That(problem["type"]!.GetValue<string>(),Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
                Assert.That(problem["title"]!.GetValue<string>(),Is.EqualTo("One or more validation errors occurred."));
                Assert.That(problem["status"]!.GetValue<int>(),Is.EqualTo(400));Assert.That(problem["traceId"]!.GetValue<string>(),Is.Not.Empty);
                Assert.That(JsonNode.DeepEquals(problem["errors"],JsonNode.Parse("{\"\":[\"Failed to read the request form. Missing content-type boundary.\"]}")),Is.True,text);
            }            else if(status==400 || status==404 && method=="PUT")
            {
                var problem=JsonNode.Parse(text)!.AsObject(); Assert.That(problem.Select(x=>x.Key),Is.EquivalentTo(new[]{"type","title","status","traceId"}));
                Assert.That(problem["status"]!.GetValue<int>(),Is.EqualTo(status)); Assert.That(problem["title"]!.GetValue<string>(),Is.EqualTo(status==400?"Bad Request":"Not Found"));
                Assert.That(problem["type"]!.GetValue<string>(),Is.EqualTo(status==400?"https://tools.ietf.org/html/rfc9110#section-15.5.1":"https://tools.ietf.org/html/rfc9110#section-15.5.5")); Assert.That(problem["traceId"]!.GetValue<string>(),Is.Not.Empty);
            }
            else Assert.That(text,Is.Empty);
            if(status!=200 && (method=="PUT")) Assert.That(response.Content.Headers.ContentType!.ToString(),Is.EqualTo(status==429 || (status==400 && reaction is "unknown" or "LIKE") ? "application/json; charset=utf-8" : "application/problem+json; charset=utf-8"));
            await State();
        }
        // Antiforgery is evaluated before rate acquisition or visitor creation.
        foreach(var mode in new string?[]{null,"bad","cross","missingCookie","empty"}) await Put(csrf:mode,status:400);
        await Put(csrf:"admin",status:400); await Put(auth:"admin",status:400);
        await Put(csrf:"form",form:"valid",visitor:fixedVisitor);
        await Put(csrf:"bad",form:"valid",visitor:fixedVisitor,status:400);
        await Put(csrf:"admin",auth:"admin",visitor:fixedVisitor);
        await Put(form:"invalid",visitor:fixedVisitor); // header wins
        await Put(visitor:fixedVisitor,body:"{not-json",accept:"application/xml"); // no body binding
        await Put(visitor:fixedVisitor);
        foreach(var kind in NewsReactions.Allowed.Skip(1)) await Put(reaction:kind,visitor:fixedVisitor);
        await Put(slug:"post-00",reaction:"love",visitor:NewsContractEnvironment.Visitor);
        await Put(visitor:null,issueVisitor:true);
        await Put(visitor:"UPPERCASE",issueVisitor:true);
        await Put(visitor:"",issueVisitor:true);
        await Put(reaction:"unknown",status:400,issueVisitor:true);
        await Put(reaction:"LIKE",visitor:fixedVisitor,status:400);
        await Put(slug:"post-62",visitor:fixedVisitor,status:404);
        await Put(slug:"missing",status:404,issueVisitor:true);
        await Put(method:"POST",status:404,csrf:null);
        await Put(method:"GET",status:404,csrf:null);
        MultipartFormDataContent Multipart(string mode)
        {
            var multipart=new MultipartFormDataContent("news-synthetic-boundary");
            if(mode=="file") multipart.Add(new StringContent(pair.Token),"__RequestVerificationToken","token.txt");
            else if(mode!="missing") multipart.Add(new StringContent(mode=="bad"?"invalid":pair.Token),"__RequestVerificationToken");
            if(mode=="duplicate")multipart.Add(new StringContent(pair.Token),"__RequestVerificationToken");
            multipart.Add(new StringContent("synthetic padding"),"padding");
            return multipart;
        }
        foreach(var mode in new[]{"valid","missing","bad","file","duplicate"})
            await Put(visitor:fixedVisitor,csrf:"form",content:Multipart(mode),status:mode=="valid"?200:400,ip:"198.51.100.40");
        await Put(visitor:fixedVisitor,content:Multipart("bad"),ip:"198.51.100.40");
        await Put(visitor:fixedVisitor,csrf:"bad",content:Multipart("valid"),status:400,ip:"198.51.100.40");
        HttpContent MalformedMultipart()
        {
            var content=new StringContent("malformed synthetic multipart");
            content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("multipart/form-data");return content;
        }
        await Put(visitor:fixedVisitor,content:MalformedMultipart(),status:400,bindingFailure:true,ip:"198.51.100.40");
        await Put(visitor:fixedVisitor,csrf:"form",content:MalformedMultipart(),status:400,ip:"198.51.100.40");

        // SHARE allows the existence reads but blocks INSERT's RowExclusive lock.
        // Both HTTP operations are in flight; one observed DB waiter does not prove two
        // simultaneously executing INSERTs (Rust may pipeline on one connection).
        var concurrentVisitor=new string('b',32);
        HttpRequestMessage ConcurrentRequest()
        {
            var request=new HttpRequestMessage(HttpMethod.Put,"/api/news/post-02/reactions/rocket");
            request.Headers.Add("Cookie",pair.Cookie+"; passi_news_visitor="+concurrentVisitor);
            request.Headers.Add("RequestVerificationToken",pair.Token);
            request.Headers.Add("X-Forwarded-For","198.51.100.41");
            request.Headers.Add("X-Correlation-ID","news-reaction-concurrent");return request;
        }
        using var requestA=ConcurrentRequest();using var requestB=ConcurrentRequest();
        await using var blocker=new NpgsqlConnection(env.Connection);await blocker.OpenAsync();
        await using var transaction=await blocker.BeginTransactionAsync();
        await using(var command=new NpgsqlCommand("LOCK TABLE \"NewsReactions\" IN SHARE MODE",blocker,transaction))await command.ExecuteNonQueryAsync();
        var concurrentBefore=DateTime.UtcNow;
        var first=client.SendAsync(requestA);var second=client.SendAsync(requestB);
        try
        {
            await using var observer=new NpgsqlConnection(env.Connection);await observer.OpenAsync();
            var wait=System.Diagnostics.Stopwatch.StartNew();var blocked=false;
            while(wait.Elapsed<TimeSpan.FromSeconds(5))
            {
                await using var command=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock' AND query LIKE '%INSERT INTO%NewsReactions%')",observer);
                blocked=(bool)(await command.ExecuteScalarAsync())!;
                if(blocked)break;await Task.Delay(25);
            }
            Assert.That(blocked,Is.True,"Host INSERT must be observed waiting on the fixture-owned SHARE lock.");
            Assert.That(first.IsCompleted || second.IsCompleted,Is.False,"Both started HTTP requests must still be in flight before release.");
        }
        finally {await transaction.RollbackAsync();}
        var replies=await Task.WhenAll(first,second).WaitAsync(TimeSpan.FromSeconds(10));
        var concurrentAfter=DateTime.UtcNow;
        await using(var read=env.Database())
        {
            var added=await read.NewsReactions.AsNoTracking().SingleAsync(x=>x.PostId==env.Id(2)&&x.VisitorId==concurrentVisitor&&x.Reaction=="rocket");
            Assert.That(added.CreatedAt,Is.InRange(concurrentBefore.AddTicks(-10),concurrentAfter));expected.Add(added);
        }
        foreach(var reply in replies)
        {
            using(reply)
            {
                Assert.That(reply.StatusCode,Is.EqualTo(HttpStatusCode.OK));
                Assert.That(reply.Content.Headers.ContentType!.ToString(),Is.EqualTo("application/json; charset=utf-8"));
                Assert.That(reply.Headers.Contains("Set-Cookie"),Is.False);Assert.That(reply.Headers.Location,Is.Null);Assert.That(reply.Headers.CacheControl,Is.Null);
                Assert.That(reply.Headers.GetValues("X-Correlation-ID").Single(),Is.EqualTo("news-reaction-concurrent"));
                var actual=JsonNode.Parse(await reply.Content.ReadAsStringAsync());
                var projected=JsonSerializer.SerializeToNode(new{counts=NewsReactions.Allowed.ToDictionary(k=>k,k=>k=="rocket"?1:0),mine=new[]{"rocket"}});
                Assert.That(JsonNode.DeepEquals(actual,projected),Is.True,actual?.ToJsonString());
            }
        }
        await State();
        await Put(slug:"post-02",reaction:"rocket",visitor:concurrentVisitor,ip:"198.51.100.41");
        // Separate production IP window: failed CSRF does not consume, first30 domain invocations do.
        const string window="203.0.113.1, 198.51.100.99";
        var rateClock=System.Diagnostics.Stopwatch.StartNew();
        await Put(ip:window,csrf:"bad",status:400);
        for(var i=0;i<30;i++) await Put(ip:window,visitor:fixedVisitor);
        await Put(ip:"203.0.113.2, 198.51.100.99",status:429);
        await Put(ip:"198.51.100.100",visitor:fixedVisitor);
        Assert.That(rateClock.Elapsed,Is.LessThan(TimeSpan.FromSeconds(50)),"Rate boundary must stay inside one real minute.");
        await State();
    }
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if(host!=null){await host.StopAsync();host.Dispose();} verifier?.Dispose(); }
}
