// Frozen .NET read15 reference: mailler-read-parity-96198c1539a74d5f943cd6185234687b.
using System.Net;
using System.Security.Cryptography;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailler.Api.Controllers;
using Mailler.Api.Data;
using Mailler.Api.Models;
using Mailler.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NUnit.Framework;

namespace BackendContractTests;
internal sealed class MaillerReadEnvironment
{
    internal readonly string Run,Connection,ConfigPath;
    internal MaillerReadEnvironment()
    {
        Run=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_RUN_ID")??"";
        if(!System.Text.RegularExpressions.Regex.IsMatch(Run,"\\A[a-f0-9]{32}\\z"))Assert.Ignore("Explicit isolated Mailler contract required");
        var uri=new Uri(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_POSTGRES_URL")!);
        Assert.That(uri.Scheme,Is.EqualTo("postgresql"));Assert.That(uri.Host,Is.EqualTo("127.0.0.1"));Assert.That(uri.Port,Is.GreaterThan(1024).And.Not.EqualTo(5432));
        Assert.That(uri.AbsolutePath,Is.EqualTo("/passi_mailler_contract_"+Run));Assert.That(uri.Query+uri.Fragment,Is.Empty);
        Assert.That(uri.UserInfo,Does.Match("^passi_contract:[a-f0-9]{32}$"));var credentials=uri.UserInfo.Split(':');
        Connection=new NpgsqlConnectionStringBuilder{Host=uri.Host,Port=uri.Port,Database=uri.AbsolutePath[1..],Username=credentials[0],Password=credentials[1],SslMode=SslMode.Disable,Timeout=5,CommandTimeout=30}.ConnectionString;
        ConfigPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_CONFIG")!;Assert.That(Path.IsPathFullyQualified(ConfigPath),Is.True);
    }
    internal string GuardPreparation()
    {
        var root=new DirectoryInfo(Directory.GetCurrentDirectory());
        while(root!=null&&!File.Exists(Path.Combine(root.FullName,"AGENTS.md")))root=root.Parent;
        Assert.That(root,Is.Not.Null,"Run from the canonical workspace");
        var expected=Path.GetFullPath(Path.Combine(root!.FullName,"mailler","backend-dotnet","Mailler.Api"));
        var source=Path.GetFullPath(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_SOURCE_ROOT")!);
        Assert.That(source,Is.EqualTo(expected).IgnoreCase);
        var migrations=Path.GetFullPath(Path.Combine(source,"..","..","database","migrations"));
        Assert.That(migrations,Is.EqualTo(Path.Combine(root.FullName,"mailler","database","migrations")).IgnoreCase);
        foreach(var path in new[]{source,migrations})for(var item=new DirectoryInfo(path);item!=null;item=item.Parent)
            Assert.That((item.Attributes&FileAttributes.ReparsePoint)==0,Is.True,"No junction/symlink workspace source");
        Assert.That(File.Exists(Path.Combine(source,"Mailler.Api.csproj")),Is.True);
        Assert.That(Directory.Exists(Path.Combine(source,"database","migrations")),Is.False,"Initializer must select only canonical workspace migration directory");
        Assert.That(Directory.GetFiles(migrations,"*.sql"),Is.Not.Empty);
        var record=JsonNode.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_RESOURCE_RECORD")!))!;
        Assert.That(record["run"]!.GetValue<string>(),Is.EqualTo(Run));Assert.That(record["postgresUrl"]!.GetValue<string>(),Is.EqualTo(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_POSTGRES_URL")));
        Assert.That(record["containerName"]!.GetValue<string>(),Is.EqualTo("passi-mailler-contract-"+Run));
        Assert.That(record["containerId"]!.GetValue<string>(),Does.Match("^[a-f0-9]{64}$"));
        Assert.That(record["purpose"]!.GetValue<string>(),Is.EqualTo("fresh-mailler-contract"));
        Assert.That(record["freshlyCreated"]!.GetValue<bool>(),Is.True);
        Assert.That(DateTimeOffset.Parse(record["createdUtc"]!.GetValue<string>()),Is.InRange(DateTimeOffset.UtcNow.AddMinutes(-10),DateTimeOffset.UtcNow));
        return source;
    }
    internal MaillerDbContext Database()=>new(new DbContextOptionsBuilder<MaillerDbContext>().UseNpgsql(Connection).Options);
    internal void Services(IServiceCollection services)
    {
        services.AddLogging();services.AddScoped(_=>Database());services.AddHttpContextAccessor();services.AddScoped<CurrentUserAccessor>();
        services.AddDataProtection().SetApplicationName("Mailler.Api").PersistKeysToDbContext<MaillerDbContext>();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options=>{
            options.ExpireTimeSpan=TimeSpan.FromDays(30);options.SlidingExpiration=true;options.Cookie.HttpOnly=true;options.Cookie.SameSite=SameSiteMode.Lax;
            options.Cookie.SecurePolicy=CookieSecurePolicy.SameAsRequest; // Explicit selected nonproduction/nonproxy host.
            options.LoginPath="/auth/login";options.LogoutPath="/auth/logout";
            options.Events=new CookieAuthenticationEvents{
                OnRedirectToLogin=context=>{if((context.Request.Path.StartsWithSegments("/api",StringComparison.OrdinalIgnoreCase)||context.Request.Path.StartsWithSegments("/auth/me",StringComparison.OrdinalIgnoreCase)))context.Response.StatusCode=401;else context.Response.Redirect(context.RedirectUri);return Task.CompletedTask;},
                OnRedirectToAccessDenied=context=>{if((context.Request.Path.StartsWithSegments("/api",StringComparison.OrdinalIgnoreCase)||context.Request.Path.StartsWithSegments("/auth/me",StringComparison.OrdinalIgnoreCase)))context.Response.StatusCode=403;else context.Response.Redirect(context.RedirectUri);return Task.CompletedTask;}
            };
        });services.AddAuthorization();
    }
    internal JsonObject Snapshot()
    {
        using var db=new NpgsqlConnection(Connection);db.Open();var tables=new List<string>();
        using(var command=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))using(var reader=command.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
        var result=new JsonObject();foreach(var table in tables){var name="\""+table.Replace("\"","\"\"")+"\"";using var command=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM public."+name+" t",db);result[table]=JsonNode.Parse((string)command.ExecuteScalar()!);}return result;
    }
}

[TestFixture,NonParallelizable,Category("MaillerReadPreparation")]
public sealed class MaillerReadPreparationTests
{
    [Test] public async Task PrepareRealSchemaAndProtectedCookies()
    {
        var env=new MaillerReadEnvironment();Assert.That(File.Exists(env.ConfigPath),Is.False,"Never overwrite existing preparation");
        var sourceRoot=env.GuardPreparation(); // Must precede initializer and any schema operations.
        using(var connection=new NpgsqlConnection(env.Connection)){connection.Open();using var count=new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname='public'",connection);Assert.That((long)count.ExecuteScalar()!,Is.Zero,"Only fresh empty isolated database may initialize");}
        var services=new ServiceCollection();env.Services(services);using var provider=services.BuildServiceProvider();

        Assert.That(File.Exists(Path.Combine(sourceRoot,"Mailler.Api.csproj")),Is.True);
        // Actual initialization, outside measured HTTP run. Audit its current SQL migrations before integration.
        await DatabaseInitializationService.InitializeAsync(provider,env.Connection,sourceRoot,provider.GetRequiredService<ILoggerFactory>().CreateLogger("MaillerContract"),CancellationToken.None);
        using var db=env.Database();var when=new DateTime(2026,1,2,3,4,5,DateTimeKind.Utc);
        var owner=new User{OidcSub=env.Run+":owner",Email="owner@example.test",CreatedAt=when,UpdatedAt=when};
        var foreign=new User{OidcSub=env.Run+":foreign",Email="foreign@example.test",CreatedAt=when,UpdatedAt=when};
        var empty=new User{OidcSub=env.Run+":empty",Email="empty@example.test",CreatedAt=when,UpdatedAt=when};db.Users.AddRange(owner,foreign,empty);await db.SaveChangesAsync();
        var accounts=new[]{new EmailAccount{UserId=owner.Id,EmailAddress="a@example.test",IsDefault=false,CreatedAt=when,UpdatedAt=when},new EmailAccount{UserId=owner.Id,EmailAddress="z@example.test",IsDefault=true,CreatedAt=when.AddTicks(1234560),UpdatedAt=when},new EmailAccount{UserId=foreign.Id,EmailAddress="sentinel@example.test",IsDefault=true,CreatedAt=when,UpdatedAt=when}};
        db.EmailAccounts.AddRange(accounts);await db.SaveChangesAsync();
        provider.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(90));
        var cookies=new JsonObject();
        var claims=new Dictionary<string,Claim[]>{
            ["owner"]=[new("local_user_id",owner.Id.ToString())], ["foreign"]=[new("sub",foreign.OidcSub)], ["empty"]=[new("sub",empty.OidcSub)],
            ["sub"]=[new("sub",owner.OidcSub)], ["nameidentifier"]=[new(ClaimTypes.NameIdentifier,owner.OidcSub)],
            ["bad-local-fallback"]=[new("local_user_id","bad"),new("sub",owner.OidcSub)],
            ["missing-local-no-fallback"]=[new("local_user_id",int.MaxValue.ToString()),new("sub",owner.OidcSub)],
            ["local-precedence"]=[new("local_user_id",foreign.Id.ToString()),new("sub",owner.OidcSub)],
            ["unresolved"]=[new("sub",env.Run+":missing")], ["expired"]=[new("sub",owner.OidcSub)]};
        Assert.That(db.Users.Any(x=>x.Id==int.MaxValue),Is.False);
        foreach(var pair in claims){using var scope=provider.CreateScope();var context=new DefaultHttpContext{RequestServices=scope.ServiceProvider};context.Request.Scheme="http";context.Request.Host=new HostString("127.0.0.1");
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,new ClaimsPrincipal(new ClaimsIdentity(pair.Value,CookieAuthenticationDefaults.AuthenticationScheme)),new AuthenticationProperties{IssuedUtc=DateTimeOffset.UtcNow.AddMinutes(-1),ExpiresUtc=pair.Key=="expired"?DateTimeOffset.UtcNow.AddSeconds(-1):DateTimeOffset.UtcNow.AddDays(30),IsPersistent=true});
            cookies[pair.Key]=context.Response.Headers.SetCookie.Single()!.Split(';')[0];
        }
        var config=new JsonObject{["run"]=env.Run,["applicationName"]="Mailler.Api",["basePath"]="",["cookieName"]=provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies").Cookie.Name,["cookies"]=cookies,["ownerId"]=owner.Id,["foreignId"]=foreign.Id,["ownedAccountId"]=accounts[0].Id,["foreignAccountId"]=accounts[2].Id,["snapshot"]=env.Snapshot()};
        using var output=new FileStream(env.ConfigPath,FileMode.CreateNew,FileAccess.Write,FileShare.Read);await JsonSerializer.SerializeAsync(output,config);
    }
}

[TestFixture,NonParallelizable,Category("MaillerReadHttp")]
public sealed class MaillerReadHttpContractTests
{
    private MaillerReadEnvironment env=null!;private JsonObject config=null!;private IWebHost? host;private HttpClient client=null!;private string configHash=null!;
    [OneTimeSetUp] public async Task Start()
    {
        env=new();configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_CONFIG_SHA256")!;Assert.That(configHash,Does.Match("^[A-F0-9]{64}$"));ConfigUnchanged();config=JsonNode.Parse(File.ReadAllText(env.ConfigPath))!.AsObject();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));Assert.That(config["applicationName"]!.GetValue<string>(),Is.EqualTo("Mailler.Api"));Unchanged();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(services=>{
                env.Services(services);services.AddControllers().AddJsonOptions(options=>options.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower)
                    .ConfigureApplicationPartManager(parts=>{parts.ApplicationParts.Clear();parts.ApplicationParts.Add(new AssemblyPart(typeof(AccountsController).Assembly));parts.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{app.UseRouting();app.UseAuthentication();app.UseAuthorization();app.UseEndpoints(endpoints=>endpoints.MapControllers());}).Build();
            await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false}){BaseAddress=address};
    }
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>{public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature feature){foreach(var type in feature.Controllers.Where(t=>t!=typeof(HealthController).GetTypeInfo()&&t!=typeof(AccountsController).GetTypeInfo()).ToArray())feature.Controllers.Remove(type);}}
    private void ConfigUnchanged()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(env.ConfigPath))),Is.EqualTo(configHash),"Frozen preparation changed");
    [SetUp]public void BeforeCase(){ConfigUnchanged();Unchanged();}
    [TearDown]public void AfterCase(){ConfigUnchanged();Unchanged();}
    private static JsonObject ProjectAccount(JsonNode row)=>new(){
        ["id"]=row["id"]!.GetValue<int>(),["user_id"]=row["user_id"]!.GetValue<int>(),
        ["email_address"]=row["email_address"]!.GetValue<string>(),["is_default"]=row["is_default"]!.GetValue<bool>(),
        ["created_at"]=JsonSerializer.SerializeToNode(DateTime.Parse(row["created_at"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind)),
        ["updated_at"]=JsonSerializer.SerializeToNode(DateTime.Parse(row["updated_at"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind))};
    private void Unchanged()=>Assert.That(JsonNode.DeepEquals(env.Snapshot(),config["snapshot"]),Is.True,"All schema/data/key rows must remain exact");
    private async Task<HttpResponseMessage> Get(string path,string? identity=null){using var request=new HttpRequestMessage(HttpMethod.Get,path);if(identity!=null)request.Headers.TryAddWithoutValidation("Cookie",identity=="tampered"?config["cookieName"]!.GetValue<string>()+"=bad":config["cookies"]![identity]!.GetValue<string>());return await client.SendAsync(request);}
    private static async Task<JsonObject> Body(HttpResponseMessage response,int status){Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();}
    [Test]public async Task HealthIsAnonymousAndReadOnly(){var before=DateTimeOffset.UtcNow;using var response=await Get("/health");var body=await Body(response,200);Assert.That(body.Select(x=>x.Key),Is.EquivalentTo(new[]{"status","timestamp"}));Assert.That(body["status"]!.GetValue<string>(),Is.EqualTo("ok"));Assert.That(DateTimeOffset.Parse(body["timestamp"]!.GetValue<string>()),Is.InRange(before.AddTicks(-10),DateTimeOffset.UtcNow));Unchanged();}
    [TestCase("owner"),TestCase("sub"),TestCase("nameidentifier"),TestCase("bad-local-fallback"),TestCase("local-precedence"),TestCase("empty")]
    public async Task AccountListUsesRealCookieClaimPrecedence(string identity){using var response=await Get("/api/accounts",identity);var body=await Body(response,200);var owner=identity=="local-precedence"?config["foreignId"]!.GetValue<int>():identity=="empty"?-1:config["ownerId"]!.GetValue<int>();
        var rows=config["snapshot"]!["email_accounts"]!.AsArray().Where(x=>x!["user_id"]!.GetValue<int>()==owner).OrderByDescending(x=>x!["is_default"]!.GetValue<bool>()).ThenBy(x=>x!["email_address"]!.GetValue<string>(),StringComparer.Ordinal).Select(x=>(JsonNode)ProjectAccount(x!)).ToArray();
        Assert.That(JsonNode.DeepEquals(body,new JsonObject{["accounts"]=new JsonArray(rows)}),Is.True);Unchanged();}
    [Test]public async Task OwnedAccountReadHasExactProjection(){var id=config["ownedAccountId"]!.GetValue<int>();var row=config["snapshot"]!["email_accounts"]!.AsArray().Single(x=>x!["id"]!.GetValue<int>()==id)!;using var response=await Get("/api/accounts/"+id,"owner");Assert.That(JsonNode.DeepEquals(await Body(response,200),new JsonObject{["account"]=ProjectAccount(row)}),Is.True);Unchanged();}
    [TestCase(null),TestCase("tampered"),TestCase("expired")]
    public async Task UnauthenticatedReadIsBare401(string? identity){using var response=await Get("/api/accounts",identity);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Unauthorized));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Content.Headers.ContentType,Is.Null);Unchanged();}
    [TestCase("unresolved"),TestCase("missing-local-no-fallback")]
    public async Task UnresolvedAuthenticatedReadHasControllerError(string identity){using var response=await Get("/api/accounts",identity);Assert.That(JsonNode.DeepEquals(await Body(response,401),new JsonObject{["error"]="Authentication required"}),Is.True);Unchanged();}
    [TestCase(false),TestCase(true)]public async Task ForeignAndAbsentReadAreIndistinguishable(bool foreign){var id=foreign?config["foreignAccountId"]!.GetValue<int>():int.MaxValue;using var response=await Get("/api/accounts/"+id,"owner");Assert.That(JsonNode.DeepEquals(await Body(response,404),new JsonObject{["error"]="Resource not found"}),Is.True);Unchanged();}
    [OneTimeTearDown]public async Task Stop(){client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}}
}

