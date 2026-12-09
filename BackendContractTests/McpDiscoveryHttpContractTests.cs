// STAGED: actual discovery middleware only, not MCP authorization/tool parity.
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using WebApp.News;
namespace BackendContractTests;
[TestFixture, NonParallelizable, Category("McpDiscoveryHttp")]
public sealed class McpDiscoveryHttpContractTests
{
    private NewsContractEnvironment env=null!;
    private IHost? peer,host;
    private HttpClient client=null!;
    private string baseline="", mode="normal";
    private readonly ConcurrentQueue<string> receipts=new();
    private readonly ConcurrentQueue<Exception> failures=new();
    private const string Document="{\"issuer\":\"https://identity.example.test/openidc\",\"custom\":\"é😀\"}";
    private static readonly string[] Paths={"/.well-known/oauth-authorization-server","/.well-known/oauth-authorization-server/mcp","/.well-known/openid-configuration/mcp","/mcp/.well-known/oauth-authorization-server","/mcp/.well-known/openid-configuration"};
    public static IEnumerable<TestCaseData> DiscoveryPaths => Paths.SelectMany(p=>new[]{"GET","HEAD"}.Select(m=>new TestCaseData(m,p)));
    [OneTimeSetUp] public async Task Start()
    {
        env=new NewsContractEnvironment();
        var origin=new Uri(env.Config["mcpDiscovery"]!["origin"]!.GetValue<string>());
        Assert.That(origin.Scheme,Is.EqualTo("http"));Assert.That(origin.Host,Is.EqualTo("127.0.0.1"));
        Assert.That(origin.Port,Is.GreaterThan(1024));Assert.That(origin.UserInfo+origin.Query+origin.Fragment,Is.Empty);Assert.That(origin.AbsolutePath,Is.EqualTo("/"));
        baseline=await env.Snapshot();
        peer=new HostBuilder().ConfigureWebHost(w=>w.UseKestrel(k=>k.Listen(IPAddress.Loopback,origin.Port)).Configure(a=>a.Run(async context=>{
            try {
                receipts.Enqueue(context.Request.Method+" "+context.Request.Path);
                Assert.That(context.Request.Method,Is.EqualTo("GET"));
                Assert.That(context.Request.Path.Value,Is.EqualTo("/openidc/.well-known/openid-configuration"));
                Assert.That(context.Request.Headers.Authorization.ToString(),Is.Empty);
                context.Response.StatusCode=mode switch {"400"=>400,"500"=>500,_=>200};
                context.Response.ContentType=mode=="utf16"?"application/json; charset=utf-16":"application/json";
                var body=mode switch {"empty"=>"","malformed"=>"not-json <&>",_=>Document};
                var bytes=mode=="utf16"?Encoding.Unicode.GetBytes(body):Encoding.UTF8.GetBytes(body);
                await context.Response.Body.WriteAsync(bytes);
            } catch(Exception error){failures.Enqueue(error);throw;}
        }))).Build();await peer.StartAsync();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if(string.IsNullOrEmpty(target)){
            host=new HostBuilder().ConfigureWebHost(w=>w.UseKestrel(k=>k.Listen(IPAddress.Loopback,0)).ConfigureServices(s=>s.AddSingleton(new AuthorizationServerMetadataProxy(new Uri(origin,"openidc").ToString(),new SocketsHttpHandler{UseProxy=false}))).Configure(a=>{
                a.UseNewsMcpDiscovery();
                // Selected-host fallback is deliberately visible, not SPA/full-host parity.
                a.Run(c=>{c.Response.StatusCode=418;return Task.CompletedTask;});
            })).Build();await host.StartAsync();target=host.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        }
        var address=new Uri(target!);Assert.That(address.Host,Is.EqualTo("127.0.0.1"));Assert.That(address.Scheme,Is.EqualTo("http"));Assert.That(address.Port,Is.GreaterThan(1024));
        client=new HttpClient(new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(15)};
    }
    [SetUp]public void Before(){Assert.That(failures,Is.Empty);receipts.Clear();mode="normal";}
    [TearDown]public async Task After(){Assert.That(failures,Is.Empty);Assert.That(await env.Snapshot(),Is.EqualTo(baseline));}
    [OneTimeTearDown]public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}if(peer!=null){await peer.StopAsync();peer.Dispose();}}
    private async Task Check(string method,string path,int status,string body,int calls,bool json=false){
        using var request=new HttpRequestMessage(new HttpMethod(method),path);using var response=await client.SendAsync(request);
        Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo(body));
        Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo(json?"application/json":null));
        Assert.That(receipts.ToArray(),Is.EqualTo(Enumerable.Repeat("GET /openidc/.well-known/openid-configuration",calls).ToArray()));
    }
    [TestCaseSource(nameof(DiscoveryPaths))]public Task PathsProxyExactDocument(string method,string path)=>Check(method,path,200,method=="HEAD"?"":Document,1,true);
    [Test]public Task PathComparisonIsCaseInsensitive()=>Check("GET","/MCP/.WELL-KNOWN/OPENID-CONFIGURATION",200,Document,1,true);
    [TestCase("GET","/mcp/.well-known/unknown")][TestCase("HEAD","/mcp/.well-known/unknown")][TestCase("GET","/mcp/.well-known")]
    public Task UnknownDiscoveryIsEmpty404(string method,string path)=>Check(method,path,404,"",0);
    [TestCase("POST","/mcp/.well-known/openid-configuration")][TestCase("GET","/mcp/.well-knownish")][TestCase("GET","/.well-known/openid-configuration")]
    public Task OutsideDiscoveryPassesToSelectedFallback(string method,string path)=>Check(method,path,418,"",0);
    [TestCase("400")][TestCase("500")]public Task UpstreamFailureIsEmpty502(string value){mode=value;return Check("GET",Paths[0],502,"",1);}
    [TestCase("empty","")][TestCase("malformed","not-json <&>")][TestCase("utf16",Document)]
    public Task SuccessfulUpstreamTextIsForwardedWithoutJsonValidation(string value,string expected){mode=value;return Check("GET",Paths[0],200,expected,1,true);}
}
