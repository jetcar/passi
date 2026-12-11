// .NET-first reference gate for MCP mutation tools. Every tool call mutates only
// rows created by this fixture and deletes them again, so the frozen baseline
// snapshot must be restored by TearDown.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ConfigurationManager;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NUnit.Framework;
using WebApp;
using WebApp.News;

namespace BackendContractTests;

[TestFixture, NonParallelizable, Category("McpWriteHttp")]
public sealed class McpWriteHttpContractTests
{
    private const string Protocol = "2025-03-26";
    private NewsContractEnvironment env = null!; private JsonObject config = null!; private string hash = "", baseline = "";
    private IHost? host, peer; private HttpClient client = null!;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> receipts = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Exception> failures = new();

    private void Frozen() => Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(env.ConfigPath))), Is.EqualTo(hash));

    [OneTimeSetUp] public async Task Start()
    {
        env = new(); hash = Environment.GetEnvironmentVariable("PASSI_CONTRACT_NEWS_CONFIG_SHA256")!; Assert.That(hash, Does.Match("^[A-F0-9]{64}$")); Frozen(); config = env.Config["mcpRead"]!.AsObject();
        baseline = env.Config["baselineSnapshot"]!.GetValue<string>(); Assert.That(baseline, Does.Match("^[A-F0-9]{64}$")); Assert.That(await env.Snapshot(), Is.EqualTo(baseline));
        var origin = new Uri(config["origin"]!.GetValue<string>()); Assert.That(origin.Scheme, Is.EqualTo("http")); Assert.That(origin.Host, Is.EqualTo("127.0.0.1")); Assert.That(origin.Port, Is.InRange(1025, 65535)); Assert.That(origin.AbsolutePath, Is.EqualTo("/"));
        var clientIds = config["clientIds"]!.GetValue<string>().Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        peer = new HostBuilder().ConfigureWebHost(w => w.UseKestrel(k => k.Listen(IPAddress.Loopback, origin.Port)).Configure(a => a.Run(async c =>
        {
            try
            {
                Assert.That(c.Request.Method, Is.EqualTo("GET")); Assert.That(c.Request.QueryString.HasValue, Is.False); Assert.That(c.Request.Headers.Authorization.ToString() + c.Request.Headers.Cookie.ToString(), Is.Empty); var path = c.Request.Path.Value!; receipts.Enqueue(path);
                JsonNode document = path switch
                {
                    "/openidc/.well-known/openid-configuration" => new JsonObject { ["issuer"] = config["issuer"]!.DeepClone(), ["jwks_uri"] = origin + "openidc/.well-known/jwks", ["authorization_endpoint"] = origin + "unused-authorize", ["token_endpoint"] = origin + "unused-token", ["response_types_supported"] = new JsonArray("code"), ["subject_types_supported"] = new JsonArray("public"), ["id_token_signing_alg_values_supported"] = new JsonArray("RS256") },
                    "/openidc/jwks" => config["jwks"]!.DeepClone(),
                    "/openidc/.well-known/jwks" => config["jwks"]!.DeepClone(),
                    _ => throw new InvalidOperationException("Only synthetic metadata/JWKS allowed")
                };
                c.Response.ContentType = "application/json"; await c.Response.WriteAsync(document.ToJsonString());
            }
            catch (Exception e) { failures.Enqueue(e); throw; }
        }))).Build(); await peer.StartAsync();
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if (string.IsNullOrEmpty(target))
        {
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["IdentityUrlBase"] = origin.ToString().TrimEnd('/'), ["PublicUrlBase"] = "https://news.example.test", ["openIdcUrl"] = origin + "openidc", ["NewsMcpClientIds"] = string.Join(';', clientIds), ["NewsAdminEmails"] = config["adminEmails"]!.GetValue<string>() }).Build();
            Assert.That(Environment.GetEnvironmentVariable("openIdcUrl"), Is.Null.Or.Empty, "Clear ambient override before startup");
            host = new HostBuilder().ConfigureWebHost(w => w.UseKestrel(k => k.Listen(IPAddress.Loopback, 0)).ConfigureServices(s =>
            {
                s.AddRouting(); s.AddDbContext<WebAppDbContext>(o => o.UseNpgsql(env.Connection)); s.AddScoped<NewsService>(); s.AddHttpContextAccessor(); var app = new AppSetting(settings); s.AddSingleton(new NewsAdmins(app));
                s.AddDataProtection().UseEphemeralDataProtectionProvider();
                s.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
                s.AddNewsMcp(app, new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
            }).Configure(a => { a.UseRouting(); a.UseAuthentication(); a.UseAuthorization(); a.UseEndpoints(e => e.MapNewsMcp()); })).Build(); await host.StartAsync(); target = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        }
        var address = PublicHttpContractTests.ValidateBaseUrl(target!); client = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
    }
    [TearDown] public async Task Preserved() { Frozen(); Assert.That(await env.Snapshot(), Is.EqualTo(baseline), "MCP write fixture must delete every row it creates"); }
    [OneTimeTearDown] public async Task Stop() { client?.Dispose(); if (host != null) { await host.StopAsync(); host.Dispose(); } if (peer != null) { await peer.StopAsync(); peer.Dispose(); } }

    private async Task<HttpResponseMessage> Send(string method, JsonNode? parameters, string token = "admin", int? id = 1)
    {
        Frozen();
        if (method == "tools/call") Assert.That(parameters!["name"]!.GetValue<string>(), Is.AnyOf("create_post", "update_post", "publish_post", "unpublish_post", "delete_post", "get_post", "list_posts"));
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters?.DeepClone() }; if (id.HasValue) body["id"] = id.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json"); request.Headers.Accept.ParseAdd("text/event-stream"); request.Headers.Add("MCP-Protocol-Version", Protocol);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config["tokens"]![token]!.GetValue<string>());
        return await client.SendAsync(request);
    }
    private static async Task<JsonObject> Rpc(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var text = await response.Content.ReadAsStringAsync(); var media = response.Content.Headers.ContentType?.MediaType; Assert.That(media, Is.EqualTo("text/event-stream"));
        var data = text.Split('\n').Where(x => x.StartsWith("data: ", StringComparison.Ordinal)).Select(x => x[6..].TrimEnd('\r')).ToArray(); Assert.That(data, Has.Length.EqualTo(1)); text = data[0];
        var rpc = JsonNode.Parse(text)!.AsObject(); Assert.That(rpc["jsonrpc"]!.GetValue<string>(), Is.EqualTo("2.0")); Assert.That(rpc["id"]!.GetValue<int>(), Is.EqualTo(1)); Assert.That(rpc["error"], Is.Null); return rpc["result"]!.AsObject();
    }
    private JsonObject Init() => new() { ["protocolVersion"] = Protocol, ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "synthetic-contract", ["version"] = "1" } };
    private async Task Initialize(string token = "admin") { using var response = await Send("initialize", Init(), token); var result = await Rpc(response); Assert.That(result["protocolVersion"]!.GetValue<string>(), Is.EqualTo(Protocol)); using var initialized = await Send("notifications/initialized", new JsonObject(), token, null); Assert.That((int)initialized.StatusCode, Is.EqualTo(202)); }
    private async Task<JsonObject> Call(string name, JsonNode arguments, string token = "admin")
    {
        await Initialize(token);
        using var response = await Send("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }, token);
        return await Rpc(response);
    }
    private static string Micros(string value) => DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal).Ticks / 10 + "";
    private static string Text(JsonObject result)
    {
        var content = result["content"]?.AsArray(); Assert.That(content, Is.Not.Null); Assert.That(content!, Has.Count.EqualTo(1)); Assert.That(content![0]!["type"]!.GetValue<string>(), Is.EqualTo("text"));
        return content[0]!["text"]!.GetValue<string>();
    }
    private static void AssertToolError(JsonObject result, string tool, string message)
    {
        Assert.That(result.Select(x => x.Key), Is.EquivalentTo(new[] { "content", "isError" }), result.ToJsonString());
        Assert.That(result["isError"]?.GetValue<bool>(), Is.True, result.ToJsonString());
        Assert.That(Text(result), Is.EqualTo($"An error occurred invoking '{tool}': {message}"));
    }
    private async Task Cleanup(string slug)
    {
        using var response = await Send("tools/call", new JsonObject { ["name"] = "delete_post", ["arguments"] = new JsonObject { ["slug"] = slug } });
        var result = await Rpc(response); Assert.That(Text(result), Is.EqualTo($"Deleted '{slug}'"));
    }

    [Test] public async Task CreateGeneratedDraftPersistsAuthorAndReadsBack()
    {
        var result = await Call("create_post", new JsonObject { ["title"] = "Agent integration post", ["summary"] = "From MCP", ["body_markdown"] = "Hello **agents**" });
        var created = JsonNode.Parse(Text(result))!.AsObject(); Assert.That(created["slug"]!.GetValue<string>(), Is.EqualTo("agent-integration-post"));
        Assert.That(created["published"]!.GetValue<bool>(), Is.False); Assert.That(created.ContainsKey("publishedAt"), Is.False);
        Assert.That(created["bodyMarkdown"]!.GetValue<string>(), Is.EqualTo("Hello **agents**"));
        await using (var db = env.Database())
        {
            var post = await db.NewsPosts.AsNoTracking().SingleAsync(x => x.Slug == "agent-integration-post");
            Assert.That(post.Title, Is.EqualTo("Agent integration post")); Assert.That(post.Summary, Is.EqualTo("From MCP")); Assert.That(post.AuthorEmail, Is.EqualTo("admin@example.test")); Assert.That(post.PublishedAt, Is.Null); Assert.That(post.UpdatedAt, Is.EqualTo(post.CreatedAt));
        }
        var listed = await Call("list_posts", new JsonObject());
        Assert.That(Text(listed), Does.Contain("agent-integration-post"));
        await Cleanup("agent-integration-post");
    }

    [Test] public async Task ExplicitSlugPublishUpdateAndDeleteRoundTrip()
    {
        var create = await Call("create_post", new JsonObject { ["title"] = "Temporary MCP post", ["slug"] = "mcp-write-owned", ["body_markdown"] = "Body", ["publish"] = true });
        var created = JsonNode.Parse(Text(create))!.AsObject(); Assert.That(created["published"]!.GetValue<bool>(), Is.True); Assert.That(created["publishedAt"], Is.Not.Null);
        var publish = await Call("publish_post", new JsonObject { ["slug"] = "mcp-write-owned" });
        var published = JsonNode.Parse(Text(publish))!.AsObject(); Assert.That(published.ContainsKey("bodyMarkdown"), Is.False); Assert.That(Micros(published["publishedAt"]!.GetValue<string>()), Is.EqualTo(Micros(created["publishedAt"]!.GetValue<string>())), "Publishing an already published post keeps the original date");
        var unpublish = await Call("unpublish_post", new JsonObject { ["slug"] = "mcp-write-owned" });
        Assert.That(JsonNode.Parse(Text(unpublish))!.AsObject()["published"]!.GetValue<bool>(), Is.False);
        var update = await Call("update_post", new JsonObject { ["slug"] = "mcp-write-owned", ["new_slug"] = "mcp-write-owned-2", ["title"] = "Renamed", ["summary"] = "Edited", ["body_markdown"] = "New body" });
        var updated = JsonNode.Parse(Text(update))!.AsObject(); Assert.That(updated["slug"]!.GetValue<string>(), Is.EqualTo("mcp-write-owned-2")); Assert.That(updated["published"]!.GetValue<bool>(), Is.False);
        var get = await Call("get_post", new JsonObject { ["slug"] = "mcp-write-owned-2" }); var fetched = JsonNode.Parse(Text(get))!.AsObject(); Assert.That(fetched["bodyMarkdown"]!.GetValue<string>(), Is.EqualTo("New body"));
        await Cleanup("mcp-write-owned-2");
        await using var db = env.Database(); Assert.That(await db.NewsPosts.AnyAsync(x => x.Slug.StartsWith("mcp-write-owned")), Is.False);
    }

    [Test] public async Task UpdateOnlyProvidedFieldsAndKeepPublishState()
    {
        var create = await Call("create_post", new JsonObject { ["title"] = "Partial update", ["slug"] = "mcp-write-partial", ["summary"] = "Original", ["body_markdown"] = "Original body", ["publish"] = true });
        var created = JsonNode.Parse(Text(create))!.AsObject();
        var update = await Call("update_post", new JsonObject { ["slug"] = "mcp-write-partial", ["summary"] = "Changed only" });
        var updated = JsonNode.Parse(Text(update))!.AsObject();
        Assert.That(updated["title"]!.GetValue<string>(), Is.EqualTo("Partial update")); Assert.That(updated["summary"]!.GetValue<string>(), Is.EqualTo("Changed only")); Assert.That(updated["bodyMarkdown"]!.GetValue<string>(), Is.EqualTo("Original body"));
        Assert.That(updated["published"]!.GetValue<bool>(), Is.True); Assert.That(Micros(updated["publishedAt"]!.GetValue<string>()), Is.EqualTo(Micros(created["publishedAt"]!.GetValue<string>())), "Publishing again keeps the stored date to microsecond precision");
        await Cleanup("mcp-write-partial");
    }

    [Test] public async Task ValidationAndMissingPostsAreToolErrors()
    {
        AssertToolError(await Call("create_post", new JsonObject { ["title"] = "   ", ["body_markdown"] = "b" }), "create_post", "Title is required");
        AssertToolError(await Call("create_post", new JsonObject { ["title"] = "Reserved", ["slug"] = "admin", ["body_markdown"] = "b" }), "create_post", "Slug 'admin' is reserved");
        AssertToolError(await Call("update_post", new JsonObject { ["slug"] = "missing-owned-post" }), "update_post", "News post 'missing-owned-post' not found");
        AssertToolError(await Call("publish_post", new JsonObject { ["slug"] = "missing-owned-post" }), "publish_post", "News post 'missing-owned-post' not found");
        AssertToolError(await Call("unpublish_post", new JsonObject { ["slug"] = "missing-owned-post" }), "unpublish_post", "News post 'missing-owned-post' not found");
        AssertToolError(await Call("delete_post", new JsonObject { ["slug"] = "missing-owned-post" }), "delete_post", "News post 'missing-owned-post' not found");
    }

    [Test] public async Task SecondaryConfiguredAudienceCanMutate()
    {
        var result = await Call("create_post", new JsonObject { ["title"] = "Secondary audience", ["slug"] = "mcp-write-secondary", ["body_markdown"] = "b" }, "secondary");
        Assert.That(JsonNode.Parse(Text(result))!.AsObject()["slug"]!.GetValue<string>(), Is.EqualTo("mcp-write-secondary"));
        await Cleanup("mcp-write-secondary");
    }
    [Test] public async Task InvalidArgumentTypesNeverMutate()
    {
        var snapshot = await env.Snapshot();
        var cases = new[] {
            ("create_post", "{\"title\":\"Invalid binding\",\"body_markdown\":42}"),
            ("create_post", "{\"title\":\"Invalid binding\"}"),
            ("create_post", "{\"title\":\"Invalid binding\",\"body_markdown\":\"b\",\"publish\":\"yes\"}"),
            ("create_post", "{\"title\":\"Invalid binding\",\"body_markdown\":\"b\",\"summary\":{}}"),
            ("update_post", "{\"slug\":\"missing-owned-post\",\"body_markdown\":[]}"),
            ("delete_post", "{\"slug\":42}")
        };
        foreach (var (tool, arguments) in cases)
        {
            var result = await Call(tool, JsonNode.Parse(arguments)!);
            Assert.That(result.ToJsonString(), Is.EqualTo(new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"An error occurred invoking '{tool}'." }), ["isError"] = true }.ToJsonString()));
            Assert.That(result["isError"]?.GetValue<bool>(), Is.True);
            Assert.That(await env.Snapshot(), Is.EqualTo(snapshot));
        }
    }

}
