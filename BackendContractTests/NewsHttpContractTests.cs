using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ConfigurationManager;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using Services;
using WebApp;
using WebApp.Controllers;
using WebApp.News;

namespace BackendContractTests;

internal sealed class NewsContractEnvironment
{
    internal readonly string Run, ConfigPath, Connection;
    internal readonly JsonObject Config;
    internal readonly string ExpectedPublicBase;
    internal static readonly DateTime Epoch = new(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    internal const string Visitor = "abcdef0123456789abcdef0123456789";

    internal NewsContractEnvironment()
    {
        var run = Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_RUN_ID");
        var url = Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_POSTGRES_URL");
        var path = Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_CONFIG");
        if (string.IsNullOrEmpty(run) && string.IsNullOrEmpty(url) && string.IsNullOrEmpty(path))
            Assert.Ignore("Explicit isolated News runner required.");
        Assert.That(run, Does.Match("\\A[a-f0-9]{32}\\z"));
        Assert.That(path, Is.Not.Null.And.Not.Empty);
        Run = run!; ConfigPath = path!;
        Config = JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();
        Assert.That(Config["run"]!.GetValue<string>(), Is.EqualTo(Run));
        Assert.That(Config["postgresUrl"]!.GetValue<string>(), Is.EqualTo(url));
        Assert.That(Config["container"]!.GetValue<string>(), Is.EqualTo("passi-news-contract-" + Run));
        var mode = Config["publicBaseMode"]?.GetValue<string>();
        Assert.That(mode, Is.AnyOf("configured", "fallback", "empty", "missing"));
        var expectedPublic = mode switch { "configured" => "https://news.example.test///", "empty" => "", _ => null };
        var expectedIdentity = mode switch { "fallback" => "https://identity.example.test///", "missing" => null, _ => "https://identity.example.test" };
        Assert.That(Config.ContainsKey("publicUrlBase") && Config.ContainsKey("identityUrlBase"), Is.True);
        Assert.That(Config["publicUrlBase"]?.GetValue<string>(), Is.EqualTo(expectedPublic));
        Assert.That(Config["identityUrlBase"]?.GetValue<string>(), Is.EqualTo(expectedIdentity));
        ExpectedPublicBase = mode switch { "configured" => "https://news.example.test", "fallback" => "https://identity.example.test", _ => "" };
        var pg = new Uri(url!);
        Assert.That(pg.Scheme, Is.EqualTo("postgresql"));
        Assert.That(pg.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(pg.Port, Is.GreaterThan(1024).And.Not.EqualTo(5432));
        Assert.That(pg.AbsolutePath, Is.EqualTo("/passi_news_contract_" + Run));
        Assert.That(pg.UserInfo, Does.Match("\\Apassi_contract:[a-f0-9]{32}\\z"));
        Assert.That(pg.Query + pg.Fragment, Is.Empty);
        Connection = new NpgsqlConnectionStringBuilder { Host = pg.Host, Port = pg.Port,
            Database = pg.AbsolutePath[1..], Username = "passi_contract", Password = pg.UserInfo.Split(':')[1],
            SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 30 }.ConnectionString;
    }

    internal WebAppDbContext Database() => new(new DbContextOptionsBuilder<WebAppDbContext>().UseNpgsql(Connection).Options);
    internal Guid Id(int index) => new(SHA256.HashData(Encoding.UTF8.GetBytes(Run + ":news:" + index))[..16]);
    internal static string Slug(int index) => "post-" + index.ToString("D2", CultureInfo.InvariantCulture);
    internal static string Title(int index) => $"News {index:D2} <&> \"é😀\"";
    internal static string Summary(int index) => $"Summary {index:D2} & <tag> 'quoted'\nsecond line";
    internal static DateTime Published(int index) => Epoch.AddMinutes(index).AddTicks(1234560);

    internal async Task<string> Snapshot()
    {
        await using var db = Database();
        var posts = await db.NewsPosts.AsNoTracking().OrderBy(x => x.Slug).ToArrayAsync();
        var reactions = await db.NewsReactions.AsNoTracking().OrderBy(x => x.PostId).ThenBy(x => x.VisitorId).ThenBy(x => x.Reaction).ToArrayAsync();
        var keys = await db.DataProtectionKeys.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { posts, reactions, keys }))));
    }
}

[TestFixture, NonParallelizable, Category("NewsPreparation")]
public sealed class NewsPreparationTests
{
    [Test]
    public async Task InitializeOnlyFreshIsolatedModelAndSeed()
    {
        var env = new NewsContractEnvironment();
        Assert.That(Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL"), Is.Null.Or.Empty);
        Assert.That(env.Config["baselineSnapshot"], Is.Null);
        await using var connection = new NpgsqlConnection(env.Connection);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema='public'", connection))
            Assert.That(Convert.ToInt64(await command.ExecuteScalarAsync()), Is.Zero, "Never initialize an existing schema.");
        await using var db = env.Database();
        // Historical migrations drop obsolete tables. Only initialize the current model in this fresh DB.
        Assert.That(await db.Database.EnsureCreatedAsync(), Is.True);
        for (var i = 0; i < 63; i++)
            db.NewsPosts.Add(new NewsPost { Id = env.Id(i), Slug = NewsContractEnvironment.Slug(i),
                Title = NewsContractEnvironment.Title(i), Summary = NewsContractEnvironment.Summary(i),
                BodyMarkdown = i < NewsDetailCorpus.Cases.Length ? NewsDetailCorpus.Cases[i].Markdown : "private-body-" + i, AuthorEmail = env.Run + "@author.example.test",
                CreatedAt = NewsContractEnvironment.Epoch.AddDays(-2).AddSeconds(i), UpdatedAt = NewsContractEnvironment.Epoch.AddDays(-1),
                PublishedAt = i < 60 ? NewsContractEnvironment.Published(i) : null });
        foreach (var i in new[] { 0, 59, 62 })
        {
            db.NewsReactions.Add(new NewsReaction { PostId = env.Id(i), VisitorId = NewsContractEnvironment.Visitor, Reaction = "love", CreatedAt = NewsContractEnvironment.Epoch });
            db.NewsReactions.Add(new NewsReaction { PostId = env.Id(i), VisitorId = new string('1', 32), Reaction = "love", CreatedAt = NewsContractEnvironment.Epoch });
            db.NewsReactions.Add(new NewsReaction { PostId = env.Id(i), VisitorId = new string('2', 32), Reaction = "like", CreatedAt = NewsContractEnvironment.Epoch });
            db.NewsReactions.Add(new NewsReaction { PostId = env.Id(i), VisitorId = new string('3', 32), Reaction = "unknown", CreatedAt = NewsContractEnvironment.Epoch });
        }
        await db.SaveChangesAsync();
        env.Config["baselineSnapshot"] = await env.Snapshot();
        File.WriteAllText(env.ConfigPath, env.Config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

// Real anonymous production controllers, EF and NewsService, legacy MVC and global CSRF filter.
// No full Startup, MCP/OAuth discovery, SPA fallback, static files or external services.
// The measured phase neither initializes schema nor invokes mutation/context actions.
[TestFixture, NonParallelizable, Category("NewsReadHttp")]
public sealed class NewsHttpContractTests
{
    private NewsContractEnvironment env = null!;
    private IWebHost? host;
    private HttpClient client = null!;
    private string snapshot = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        env = new NewsContractEnvironment();
        snapshot = env.Config["baselineSnapshot"]!.GetValue<string>();
        Assert.That(snapshot, Does.Match("\\A[A-F0-9]{64}\\z"));
        Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        await using (var db = env.Database())
        {
            Assert.That(await db.NewsPosts.CountAsync(), Is.EqualTo(63));
            Assert.That(await db.NewsReactions.CountAsync(), Is.EqualTo(12));
            Assert.That(await db.DataProtectionKeys.CountAsync(), Is.Zero);
        }
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        Uri address;
        if (string.IsNullOrEmpty(target))
        {
            var settings = new AppSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["PublicUrlBase"] = env.Config["publicUrlBase"]?.GetValue<string>(), ["IdentityUrlBase"] = env.Config["identityUrlBase"]?.GetValue<string>(),
                ["NewsAdminEmails"] = "" }).Build()) { PrefferAppsettingFile = true };
            host = new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services => {
                services.AddSingleton(settings); services.AddScoped(_ => env.Database());
                services.AddScoped<NewsService>(); services.AddSingleton<NewsAdmins>();
                services.AddSingleton<NewsReactionRateLimiter>(); services.AddDataProtection().UseEphemeralDataProtectionProvider(); services.AddAntiforgery();
                services.AddMvc(options => { options.EnableEndpointRouting = false; options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()); })
                    .ConfigureApplicationPartManager(parts => { parts.ApplicationParts.Clear();
                        parts.ApplicationParts.Add(new AssemblyPart(typeof(NewsController).Assembly)); parts.FeatureProviders.Add(new OnlyNews()); });
            }).Configure(app => { app.UseMiddleware<CorrelationIdMiddleware>(); app.UseMvc(); }).Build();
            await host.StartAsync();
            address = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }
        else address = PublicHttpContractTests.ValidateBaseUrl(target);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
            { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
    }

    private sealed class OnlyNews : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var type in feature.Controllers.Where(x => x != typeof(NewsController).GetTypeInfo() && x != typeof(NewsFeedController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(type); }
    }

    [TearDown] public async Task Unchanged() => Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } }

    private async Task<HttpResponseMessage> Send(string path, string? cookie = null, string? accept = null, string method = "GET", string? rawCookie = null, string? authorization = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", "news-contract-" + env.Run);
        if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", "passi_news_visitor=" + cookie);
        if (rawCookie != null) request.Headers.TryAddWithoutValidation("Cookie", rawCookie);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (authorization != null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Host = "untrusted.example.test";
        var response = await client.SendAsync(request);
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);
        Assert.That(response.Headers.GetValues("X-Correlation-ID"), Is.EqualTo(new[] { "news-contract-" + env.Run }));
        return response;
    }

    private static JsonNode Expected(int skip, int take, bool mine = false)
    {
        var rows = Enumerable.Range(0, 60).Reverse().Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 50)).Select(i => new {
            slug = NewsContractEnvironment.Slug(i), title = NewsContractEnvironment.Title(i), summary = NewsContractEnvironment.Summary(i),
            publishedAt = NewsContractEnvironment.Published(i), reactions = new {
                counts = new { like = i is 0 or 59 ? 1 : 0, love = i is 0 or 59 ? 2 : 0, celebrate = 0, rocket = 0, eyes = 0 },
                mine = mine && i is 0 or 59 ? new[] { "love" } : Array.Empty<string>() } });
        return JsonSerializer.SerializeToNode(rows)!;
    }

    private static JsonObject ExpectedDetail(int index, bool mine = false)
    {
        var result = Expected(59 - index, 1, mine).AsArray()[0]!.DeepClone().AsObject();
        result["html"] = index < NewsDetailCorpus.Cases.Length ? NewsDetailCorpus.Cases[index].Html : $"<p>private-body-{index}</p>\n";
        return result;
    }

    public static IEnumerable<TestCaseData> DetailBodies() => NewsDetailCorpus.Cases.Select((value, index) =>
        new TestCaseData(index).SetName("DetailMarkdown_" + value.Name));

    [TestCaseSource(nameof(DetailBodies)), Category("NewsDetailHttp")]
    public async Task DetailMarkdown(int index)
    {
        using var response = await Send("/api/news/" + NewsContractEnvironment.Slug(index));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        var actual = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(actual["html"]!.GetValue<string>(), Is.EqualTo(NewsDetailCorpus.Cases[index].Html),
            "Observed HTML JSON: " + JsonSerializer.Serialize(actual["html"]!.GetValue<string>()));
        Assert.That(JsonNode.DeepEquals(actual, ExpectedDetail(index)), Is.True, "Exact six-field detail response.");
    }

    [TestCase("/API/NEWS/post-00/", null, null, "application/json; charset=utf-8")]
    [TestCase("/api/news/%70ost-00?slug=post-62&take=0", null, "text/json", "text/json; charset=utf-8")]
    [TestCase("/api/news/post-00", "abcdef0123456789abcdef0123456789", "application/xml", "application/json; charset=utf-8")]
    [TestCase("/api/news/post-00", "ABCDEF0123456789ABCDEF0123456789", null, "application/json; charset=utf-8")]
    [TestCase("/api/news/post-00", "not-a-visitor", null, "application/json; charset=utf-8")]
    [Category("NewsDetailHttp")]
    public async Task DetailRouteCookieAndNegotiation(string path, string? cookie, string? accept, string contentType)
    {
        using var response = await Send(path, cookie, accept, authorization: "Bearer deliberately.invalid.token");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo(contentType));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), ExpectedDetail(0, cookie == NewsContractEnvironment.Visitor)), Is.True);
    }

    [TestCase("/api/news/post-62")]
    [TestCase("/api/news/no-such-post")]
    [TestCase("/api/news/POST-00")]
    [Category("NewsDetailHttp")]
    public async Task DetailMissingOrDraft(string path)
    {
        using var response = await Send(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(body.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "title", "status", "traceId" }));
        Assert.That(body["type"]!.GetValue<string>(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.5"));
        Assert.That(body["title"]!.GetValue<string>(), Is.EqualTo("Not Found"));
        Assert.That(body["status"]!.GetValue<int>(), Is.EqualTo(404));
        Assert.That(body["traceId"]!.GetValue<string>(), Is.Not.Empty);
    }

    [TestCase("HEAD"), TestCase("OPTIONS"), TestCase("POST"), Category("NewsDetailHttp")]
    public async Task DetailUnsupportedMethod(string method)
    {
        using var response = await Send("/api/news/post-00", method: method);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Content.Headers.Allow, Is.Empty);
    }

    [Test, Category("NewsDetailHttp")]
    public async Task ConcurrentDetailReadersRemainIsolated()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i => {
            using var response = await Send("/api/news/post-00", i % 2 == 0 ? NewsContractEnvironment.Visitor : null);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), ExpectedDetail(0, i % 2 == 0)), Is.True);
        }));
    }

    [TestCase("/api/news", 0, 10)]
    [TestCase("/API/NEWS/", 0, 10)]
    [TestCase("/api/news?skip=-1&take=0", 0, 1)]
    [TestCase("/api/news?skip=-2147483648&take=-2147483648", 0, 1)]
    [TestCase("/api/news?take=2147483647", 0, 50)]
    [TestCase("/api/news?skip=55&take=50", 55, 50)]
    [TestCase("/api/news?skip=60", 60, 10)]
    [TestCase("/api/news?skip=2147483647", int.MaxValue, 10)]
    [TestCase("/api/news?SKIP=2&TAKE=3&ignored=x", 2, 3)]
    [TestCase("/api/news?skip=2&skip=bad&take=1", 2, 1)]
    [TestCase("/api/news?take=2&TAKE=3", 0, 2)]
    [TestCase("/api/news?skip=%2B2&take=%203%20", 2, 3)]
    public async Task ListPagination(string path, int skip, int take)
    {
        using var response = await Send(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), Expected(skip, take)), Is.True);
    }

    [TestCase(null, false)]
    [TestCase("abcdef0123456789abcdef0123456789", true)]
    [TestCase("ABCDEF0123456789ABCDEF0123456789", false)]
    [TestCase("abcdef0123456789abcdef012345678", false)]
    [TestCase("abcdef0123456789abcdef01234567890", false)]
    [TestCase("not-a-visitor", false)]
    [TestCase("11111111111111111111111111111111", true)]
    public async Task VisitorCookieDoesNotCreateState(string? cookie, bool mine)
    {
        using var response = await Send("/api/news?take=1", cookie);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), Expected(0, 1, mine)), Is.True);
    }

    [TestCase("PASSI_NEWS_VISITOR=abcdef0123456789abcdef0123456789", true)]
    [TestCase("passi_news_visitor=not-a-visitor; passi_news_visitor=abcdef0123456789abcdef0123456789", true)]
    [TestCase("passi_news_visitor=abcdef0123456789abcdef0123456789; passi_news_visitor=not-a-visitor", false)]
    [TestCase("passi_news_visitor=abcdef0123456789abcdef0123456789; PASSI_NEWS_VISITOR=44444444444444444444444444444444", false)]
    public async Task VisitorCookieNamesAndDuplicatesFollowRequestCookieCollection(string rawCookie, bool mine)
    {
        using var response = await Send("/api/news?take=1", rawCookie: rawCookie);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), Expected(0, 1, mine)), Is.True);
    }

    [TestCase("skip=bad", "skip", "The value 'bad' is not valid.")]
    [TestCase("take=2147483648", "take", "The value '2147483648' is not valid.")]
    [TestCase("skip=1.5", "skip", "The value '1.5' is not valid.")]
    [TestCase("skip=", "skip", "The value '' is invalid.")]
    [TestCase("take=bad&take=2", "take", "The value 'bad,2' is not valid.")]
    public async Task InvalidPagination(string query, string key, string message)
    {
        using var response = await Send("/api/news?" + query);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/problem+json; charset=utf-8"));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.That(body.Select(x => x.Key), Is.EquivalentTo(new[] { "type", "title", "status", "errors", "traceId" }));
        Assert.That(body["type"]!.GetValue<string>(), Is.EqualTo("https://tools.ietf.org/html/rfc9110#section-15.5.1"));
        Assert.That(body["title"]!.GetValue<string>(), Is.EqualTo("One or more validation errors occurred."));
        Assert.That(body["status"]!.GetValue<int>(), Is.EqualTo(400));
        Assert.That(body["traceId"]!.GetValue<string>(), Is.Not.Empty);
        Assert.That(body["errors"]!.AsObject().Select(x => x.Key), Is.EqualTo(new[] { key }));
        Assert.That(body["errors"]![key]!.AsArray().Select(x => x!.GetValue<string>()), Is.EqualTo(new[] { message }));
    }

    [TestCase(null, "application/json; charset=utf-8")]
    [TestCase("text/json", "text/json; charset=utf-8")]
    [TestCase("application/xml", "application/json; charset=utf-8")]
    public async Task ListNegotiation(string? accept, string contentType)
    {
        using var response = await Send("/api/news?take=1", accept: accept);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo(contentType));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), Expected(0, 1)), Is.True);
    }

    [TestCase("/news/rss.xml", null)]
    [TestCase("/NEWS/RSS.XML/", "application/json")]
    [TestCase("/news/rss.xml?take=1&skip=40", "text/plain")]
    public async Task RssExactContent(string path, string? accept)
    {
        using var response = await Send(path, NewsContractEnvironment.Visitor, accept);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.ToString(), Is.EqualTo("application/rss+xml; charset=utf-8"));
        var items = Enumerable.Range(40, 20).Reverse().Select(i => {
            var link = env.ExpectedPublicBase + "/news/" + NewsContractEnvironment.Slug(i);
            return new XElement("item", new XElement("title", NewsContractEnvironment.Title(i)), new XElement("link", link),
                new XElement("guid", new XAttribute("isPermaLink", "true"), link),
                new XElement("pubDate", NewsContractEnvironment.Published(i).ToString("R", CultureInfo.InvariantCulture)),
                new XElement("description", NewsContractEnvironment.Summary(i))); });
        var root = new XElement("rss", new XAttribute("version", "2.0"), new XElement("channel",
            new XElement("title", "Passi News"), new XElement("link", env.ExpectedPublicBase + "/news"),
            new XElement("description", "Updates and releases from Passi, passwordless login approved on your phone."), items));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root));
    }

    [TestCase("/api/news", "HEAD")]
    [TestCase("/api/news", "OPTIONS")]
    [TestCase("/news/rss.xml", "HEAD")]
    [TestCase("/news/rss.xml", "POST")]
    public async Task LegacyMethodRouting(string path, string method)
    {
        using var response = await Send(path, method: method);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(response.Content.Headers.ContentType, Is.Null);
        Assert.That(response.Content.Headers.Allow, Is.Empty);
    }

    [Test]
    public async Task ConcurrentReadersKeepVisitorResultsIsolated()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i => {
            using var response = await Send("/api/news?take=1", i % 2 == 0 ? NewsContractEnvironment.Visitor : null);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), Expected(0, 1, i % 2 == 0)), Is.True);
        }));
    }
}
