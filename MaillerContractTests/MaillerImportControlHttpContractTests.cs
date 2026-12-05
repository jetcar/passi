// Shared real-IMAP control reference; expectations require the first .NET gate.
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailler.Api.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;

namespace BackendContractTests;

// Reuses only guarded environment/services from the read staging. Do not edit that fixture.
[TestFixture,NonParallelizable,Category("MaillerImportControlPreparation")]
public sealed class MaillerImportControlPreparationTests
{
    [Test] public async Task AppendFreshOwnedMutationFixtureAndSaveRealCookies()
    {
        
        var env=new MaillerReadEnvironment();
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMPORT_CONFIG")!;
        Assert.That(Path.IsPathFullyQualified(path),Is.True);Assert.That(File.Exists(path),Is.False);
        // Existing read preparation must have initialized the fresh database outside coverage.
        Assert.That(File.Exists(env.ConfigPath),Is.True);
        var initial=env.Snapshot();var prefix=env.Run+":import-control:";
        using var db=new NpgsqlConnection(env.Connection);db.Open();
        int Insert(string sql,params (string,object)[] values){using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in values)cmd.Parameters.AddWithValue(key,value);return (int)cmd.ExecuteScalar()!;}
        var owner=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic owner','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"owner"),("email",prefix+"owner@example.test"));
        var foreign=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic sentinel','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"foreign"),("email",prefix+"foreign@example.test"));
        int Account(int user,string email,bool preferred)=>Insert("INSERT INTO email_accounts(user_id,email_address,is_default,created_at,updated_at) VALUES(@user,@email,@preferred,'2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("user",user),("email",email),("preferred",preferred));
        var a=Account(owner,env.Run+"-import-owner@example.test",true);var b=Account(owner,env.Run+"-import-recipient@example.test",false);var c=Account(foreign,env.Run+"-import-sentinel@example.test",true);
        var children=new JsonArray();var ordinal=0;
        foreach(var account in new[]{a,a,b,c}){
            var id=Insert("INSERT INTO messages(account_id,message_id,from_address,to_addresses,subject,body_text,body_html,received_date,is_read,is_starred,folder,raw_headers,created_at) VALUES(@account,@message,'sender@example.test','receiver@example.test','synthetic','text','<b>synthetic</b>','2026-01-02 03:04:05',true,false,'INBOX','{\"fixture\":true}'::jsonb,'2026-01-02 03:04:05') RETURNING id",("account",account),("message",prefix+Guid.NewGuid().ToString("N")));
            ordinal++;using(var tune=new NpgsqlCommand("UPDATE messages SET received_date=timestamp '2026-01-02 03:04:05'+@n*interval '1 minute',is_read=false,subject=@subject,body_text=@body,folder=@folder WHERE id=@id",db)){tune.Parameters.AddWithValue("n",ordinal);tune.Parameters.AddWithValue("id",id);tune.Parameters.AddWithValue("subject",ordinal==2?"Beta":"Alpha "+ordinal);tune.Parameters.AddWithValue("body",ordinal==3?"Needle body":"plain");tune.Parameters.AddWithValue("folder",ordinal==2?"Archive":"INBOX");tune.ExecuteNonQuery();} children.Add(new JsonObject{["id"]=id,["account_id"]=account});
        }
        foreach(var user in new[]{owner,foreign})Insert("INSERT INTO settings(user_id,key,value,updated_at) VALUES(@user,'fixture-preserved','{\"keep\":true}'::jsonb,'2026-01-02 03:04:05') RETURNING id",("user",user));
        var registrations=new ServiceCollection();env.Services(registrations);using var provider=registrations.BuildServiceProvider();var cookies=new JsonObject();
        foreach(var identity in new[]{"owner","foreign","unresolved","expired"}){
            using var scope=provider.CreateScope();var context=new DefaultHttpContext{RequestServices=scope.ServiceProvider};context.Request.Scheme="http";context.Request.Host=new HostString("127.0.0.1");
            var subject=prefix+(identity=="foreign"?"foreign":identity=="unresolved"?"absent":"owner");
            await context.SignInAsync("Cookies",new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim("sub",subject)},"Cookies")),new AuthenticationProperties{IssuedUtc=DateTimeOffset.UtcNow.AddMinutes(-1),ExpiresUtc=identity=="expired"?DateTimeOffset.UtcNow.AddMinutes(-1):DateTimeOffset.UtcNow.AddDays(30),AllowRefresh=false});
            cookies[identity]=context.Response.Headers.SetCookie.Single()!.Split(';')[0];
        }
        var baseline=env.Snapshot();
        // Preparation is append-only, including preserved prior read fixtures and keys.
        foreach(var table in initial)foreach(var row in table.Value!.AsArray())Assert.That(baseline[table.Key]!.AsArray().Any(x=>JsonNode.DeepEquals(x,row)),Is.True);
        using(var absent=new NpgsqlCommand("SELECT (SELECT count(*) FROM email_accounts WHERE id=2147483647)+(SELECT count(*) FROM messages WHERE id=2147483647)",db))Assert.That((long)absent.ExecuteScalar()!,Is.Zero);
        var imapPort=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMAP_PORT")!);Assert.That(imapPort,Is.InRange(1025,65535));var config=new JsonObject{["run"]=env.Run,["scope"]="owned-import-control-only",["imapHost"]="127.0.0.1",["imapPort"]=imapPort,["owner"]=owner,["foreign"]=foreign,["a"]=a,["b"]=b,["foreignAccount"]=c,["ownedAccounts"]=new JsonArray(a,b,c),["ownedChildren"]=children,["cookies"]=cookies,["snapshot"]=baseline};
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);await JsonSerializer.SerializeAsync(file,config);
    }
}



[TestFixture,NonParallelizable,Category("MaillerImportControlHttp")]
public sealed class MaillerImportControlHttpContractTests
{
    private MaillerReadEnvironment env=null!;private JsonObject config=null!,baseline=null!;private HttpClient client=null!;private IWebHost? host;private MaillerOwnedImapControlPeer peer=null!;
    private string configPath=null!,configHash=null!,session=null!;private int port,forbidden;private bool jobStarted;
    private int Id(string name)=>config[name]!.GetValue<int>();
    [OneTimeSetUp]public async Task Start(){
        env=new();configPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMPORT_CONFIG")!;configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMPORT_CONFIG_SHA256")!;Frozen();config=JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));baseline=config["snapshot"]!.DeepClone().AsObject();
        session=env.Run+"-owned-import-control";port=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMAP_PORT")!);Assert.That(port,Is.InRange(1025,65535));Assert.That(config["scope"]!.GetValue<string>(),Is.EqualTo("owned-import-control-only"));Assert.That(config["imapHost"]!.GetValue<string>(),Is.EqualTo("127.0.0.1"));Assert.That(config["imapPort"]!.GetValue<int>(),Is.EqualTo(port));peer=new(port);State();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(s=>{
                env.Services(s);s.AddSingleton(new Mailler.Api.Configuration.RuntimeOptions{DisableSmtpListener=true,AutoMigrate=false,AllowInsecureOidcTls=false});s.AddSingleton<Mailler.Api.Services.ImportWorkflowService>();s.AddScoped<Mailler.Api.Services.LocalSmtpSendService>();
                s.AddControllers(o=>o.Conventions.Add(new SafeActions())).AddJsonOptions(o=>o.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower).ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(MessagesController).Assembly));p.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{
                app.Use(async(context,next)=>{var path=context.Request.Path.Value!;if(path!="/api/messages/import/folders"&&path!="/api/messages/import/multi"&&path!="/api/messages/import/progress/"+session&&path!="/api/messages/import/stop/"+session){Interlocked.Increment(ref forbidden);throw new InvalidOperationException("Only owned import-control paths permitted");}await next(context);});
                app.UseRouting();app.UseAuthentication();app.UseAuthorization();app.UseEndpoints(e=>e.MapControllers());
            }).Build();await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{UseCookies=false,UseProxy=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(30)};
    }
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>{public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature f){foreach(var t in f.Controllers.Where(t=>t!=typeof(MessagesController).GetTypeInfo()).ToArray())f.Controllers.Remove(t);}}
    private sealed class SafeActions:Microsoft.AspNetCore.Mvc.ApplicationModels.IApplicationModelConvention{public void Apply(Microsoft.AspNetCore.Mvc.ApplicationModels.ApplicationModel m){foreach(var c in m.Controllers)foreach(var a in c.Actions.Where(a=>!new[]{"FetchFolders","Progress","ImportMulti","StopImport"}.Contains(a.ActionMethod.Name,StringComparer.Ordinal)).ToArray())c.Actions.Remove(a);}}
    private void Frozen()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(configPath))),Is.EqualTo(configHash));
    private static JsonNode Normalize(JsonNode source){var clone=source.DeepClone().AsObject();foreach(var table in clone.Select(x=>x.Key).ToArray())clone[table]=new JsonArray(clone[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());return clone;}
    private void State(){Frozen();Assert.That(JsonNode.DeepEquals(Normalize(env.Snapshot()),Normalize(baseline)),Is.True,"Every persisted row/column must remain unchanged");Assert.That(forbidden,Is.Zero);Assert.That(peer.Errors,Is.Empty);}
    private JsonObject Input(bool multi)=>new(){["imap_host"]="127.0.0.1",["imap_port"]=port,["imap_username"]="fixture-user",["imap_password"]="fixture-password",["account_id"]=multi?Id("a"):null,["folders"]=multi?new JsonArray("INBOX"):null,["session_id"]=multi?session:null};
    private async Task<HttpResponseMessage> Send(string operation,JsonObject? input=null,string? identity="owner",bool streaming=false){
        State();Assert.That(new[]{"folders","multi","progress","stop"}.Contains(operation,StringComparer.Ordinal),Is.True);
        // Missing required fields are allowed for validation; any present destination
        // must still be the owned local peer, even on requests expected to fail.
        if(input!=null){if(input["imap_host"]!=null)Assert.That(input["imap_host"]!.GetValue<string>(),Is.EqualTo("127.0.0.1"));if(input["imap_port"]!=null)Assert.That(input["imap_port"]!.GetValue<int>(),Is.EqualTo(port));if(input["session_id"]!=null)Assert.That(input["session_id"]!.GetValue<string>(),Is.EqualTo(session));}
        var path="/api/messages/import/"+operation+(operation is "progress" or "stop"?"/"+session:"");using var request=new HttpRequestMessage(operation=="progress"?HttpMethod.Get:HttpMethod.Post,path);
        if(identity!=null)request.Headers.TryAddWithoutValidation("Cookie",identity=="tampered"?".AspNetCore.Cookies=invalid":config["cookies"]![identity]!.GetValue<string>());if(input!=null)request.Content=new StringContent(input.ToJsonString(),Encoding.UTF8,"application/json");return await client.SendAsync(request,streaming?HttpCompletionOption.ResponseHeadersRead:HttpCompletionOption.ResponseContentRead);
    }
    private static async Task<JsonNode> Body(HttpResponseMessage response,int status){Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(response.Headers.Location,Is.Null);return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;}
    private async Task Exact(string operation,JsonObject? input,int status,JsonNode expected,string? identity="owner"){
        var accepted=peer.Accepted;using var response=await Send(operation,input,identity);Assert.That(JsonNode.DeepEquals(await Body(response,status),expected),Is.True);State();Assert.That(peer.Accepted,Is.EqualTo(accepted));
    }
    private static JsonObject Error(string text)=>new(){["error"]=text};
    private static JsonObject NoActive()=>new(){["success"]=false,["message"]="No active import found with this session ID"};
    private static async Task<JsonObject?> Event(StreamReader reader,CancellationToken token){var data=new StringBuilder();while(await reader.ReadLineAsync(token) is {} line){if(line.Length>65536)throw new InvalidOperationException("Oversized synthetic SSE line");if(line.Length==0){if(data.Length==0)continue;return JsonNode.Parse(data.ToString())!.AsObject();}Assert.That(line.StartsWith("data: ",StringComparison.Ordinal),Is.True);data.Append(line[6..]);}return null;}
    [Test]public async Task OwnedImportControlUsesRealBackgroundJobAndCancellationWithoutImportingMail()
    {
        foreach(var identity in new string?[]{null,"tampered","expired","unresolved"})foreach(var operation in new[]{"folders","multi","progress","stop"}){
            var before=peer.Accepted;using var denied=await Send(operation,operation is "folders" or "multi"?Input(operation=="multi"):null,identity);Assert.That((int)denied.StatusCode,Is.EqualTo(401));
            if(identity=="unresolved"&&operation!="progress")Assert.That(JsonNode.DeepEquals(await Body(denied,401),Error("Authentication required")),Is.True);else Assert.That(await denied.Content.ReadAsByteArrayAsync(),Is.Empty);
            State();Assert.That(peer.Accepted,Is.EqualTo(before));
        }
        foreach(var field in new[]{"imap_host","imap_username","imap_password"}){var bad=Input(false);bad.Remove(field);await Exact("folders",bad,400,Error("Missing required fields: imap_host, imap_username, imap_password"));}
        foreach(var field in new[]{"account_id","imap_host","imap_username","imap_password","folders","session_id"}){var bad=Input(true);bad.Remove(field);await Exact("multi",bad,400,Error("Missing required fields: account_id, imap_host, imap_username, imap_password, folders (array)"));}
        var empty=Input(true);empty["folders"]=new JsonArray();await Exact("multi",empty,400,Error("Missing required fields: account_id, imap_host, imap_username, imap_password, folders (array)"));
        foreach(var account in new[]{Id("foreignAccount"),int.MaxValue}){var bad=Input(true);bad["account_id"]=account;await Exact("multi",bad,403,Error("Invalid account"));}
        await Exact("stop",null,404,NoActive());
        peer.Mode="reject-auth";var initial=peer.Accepted;using(var folders=await Send("folders",Input(false))){Assert.That(JsonNode.DeepEquals(await Body(folders,400),Error("synthetic authentication rejected")),Is.True);await peer.WaitAccepted(initial+1);await peer.WaitClosed(initial+1);State();}
        peer.Mode="hold";
        using var progress=await Send("progress",streaming:true);Assert.That(progress.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(progress.Content.Headers.ContentType?.ToString(),Is.EqualTo("text/event-stream"));Assert.That(progress.Headers.CacheControl?.ToString(),Is.EqualTo("no-cache"));
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));using var reader=new StreamReader(await progress.Content.ReadAsStreamAsync(deadline.Token),Encoding.UTF8);
        Assert.That(JsonNode.DeepEquals(await Event(reader,deadline.Token),new JsonObject{["type"]="connected",["session_id"]=session}),Is.True);State();
        using(var foreignProgress=await Send("progress",identity:"foreign")){Assert.That((int)foreignProgress.StatusCode,Is.EqualTo(500));Assert.That(await foreignProgress.Content.ReadAsByteArrayAsync(),Is.Empty);State();}
        var startedAt=DateTimeOffset.UtcNow;var beforeStart=peer.Accepted;
        using(var started=await Send("multi",Input(true))){Assert.That(JsonNode.DeepEquals(await Body(started,202),new JsonObject{["message"]="Import started",["session_id"]=session,["folders"]=1}),Is.True);}
        jobStarted=true;await peer.WaitAccepted(beforeStart+1); // Actual held socket proves the real job remains running.
        foreach(var message in new[]{"Starting import from 1 folders (processing in batches of 10)","[1/1] Processing folder: INBOX","Connecting to 127.0.0.1..."}){
            var log=(await Event(reader,deadline.Token))!;Assert.That(log.Select(x=>x.Key),Is.EquivalentTo(new[]{"session_id","type","level","message","timestamp","results","error"}));Assert.That(log["type"]!.GetValue<string>(),Is.EqualTo("log"));Assert.That(log["session_id"]!.GetValue<string>(),Is.EqualTo(session));Assert.That(log["level"]!.GetValue<string>(),Is.EqualTo("info"));Assert.That(log["message"]!.GetValue<string>(),Is.EqualTo(message));Assert.That(log["results"],Is.Null);Assert.That(log["error"],Is.Null);
        }
        await Exact("multi",Input(true),400,Error("An import is already running for this session."));
        var foreign=Input(true);foreign["account_id"]=Id("foreignAccount");await Exact("multi",foreign,400,Error("Import session belongs to another user."),"foreign");
        await Exact("stop",null,404,NoActive(),"foreign");
        // Only this fresh owned session is cancelled. No globally enumerated jobs are touched.
        using(var stopped=await Send("stop")){Assert.That(JsonNode.DeepEquals(await Body(stopped,200),new JsonObject{["success"]=true,["message"]="Stop request sent. Import will stop after current batch."}),Is.True);}
        JsonObject? terminal=null;while(await Event(reader,deadline.Token) is {} item){
            Assert.That(item.Select(x=>x.Key),Is.EquivalentTo(new[]{"session_id","type","level","message","timestamp","results","error"}));Assert.That(item["session_id"]!.GetValue<string>(),Is.EqualTo(session));Assert.That(DateTimeOffset.Parse(item["timestamp"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture),Is.InRange(startedAt,DateTimeOffset.UtcNow));
            if(item["type"]!.GetValue<string>()=="complete"){terminal=item;break;}
            Assert.That(item["type"]!.GetValue<string>(),Is.EqualTo("log"));Assert.That(item["results"],Is.Null);Assert.That(item["error"],Is.Null);
        }
        Assert.That(terminal,Is.Not.Null);Assert.That(terminal!["level"],Is.Null);Assert.That(terminal["message"],Is.Null);Assert.That(terminal["error"],Is.Null);
        Assert.That(JsonNode.DeepEquals(terminal["results"],new JsonObject{["total_imported"]=0,["total_skipped"]=0,["folders"]=new JsonArray(),["cancelled"]=true}),Is.True);
        Assert.That(await Event(reader,deadline.Token),Is.Null,"Completed channel must close SSE response");jobStarted=false;await peer.WaitClosed(beforeStart+1);State();await Exact("stop",null,404,NoActive());
    }
    [OneTimeTearDown]public async Task Stop(){try{if(baseline!=null&&peer!=null)State();}finally{
        // Failure cleanup cancels only the one fixture-owned job, never enumerates jobs.
        try{if(jobStarted&&client!=null){using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));using var request=new HttpRequestMessage(HttpMethod.Post,"/api/messages/import/stop/"+session);request.Headers.TryAddWithoutValidation("Cookie",config["cookies"]!["owner"]!.GetValue<string>());using var response=await client.SendAsync(request,timeout.Token);}}finally{client?.Dispose();if(peer!=null)await peer.DisposeAsync();if(host!=null){await host.StopAsync();host.Dispose();}}
    }}
}


