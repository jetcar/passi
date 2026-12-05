// Shared real-IMAP reference contract; expectations require the first .NET gate.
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
[TestFixture,NonParallelizable,Category("MaillerImportSuccessPreparation")]
public sealed class MaillerImportSuccessPreparationTests
{
    [Test] public async Task AppendFreshOwnedMutationFixtureAndSaveRealCookies()
    {
        
        var env=new MaillerReadEnvironment();
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG")!;
        Assert.That(Path.IsPathFullyQualified(path),Is.True);Assert.That(File.Exists(path),Is.False);
        // Existing read preparation must have initialized the fresh database outside coverage.
        Assert.That(File.Exists(env.ConfigPath),Is.True);
        var imapPort=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMAP_PORT")!);Assert.That(imapPort,Is.InRange(1025,65535));var initial=env.Snapshot();var prefix=env.Run+":import-success:";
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
        // Only the just-created foreign child is changed before freezing the baseline.
        var foreignChild=children.Single(x=>x!["account_id"]!.GetValue<int>()==c)!["id"]!.GetValue<int>();
        using(var sameId=new NpgsqlCommand("UPDATE messages SET message_id=@message WHERE id=@id AND account_id=@account",db)){sameId.Parameters.AddWithValue("message",env.Run+"-imap-a@example.test");sameId.Parameters.AddWithValue("id",foreignChild);sameId.Parameters.AddWithValue("account",c);Assert.That(sameId.ExecuteNonQuery(),Is.EqualTo(1));}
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
        var config=new JsonObject{["run"]=env.Run,["imapHost"]="127.0.0.1",["imapPort"]=imapPort,["scope"]="owned-import-success-only",["owner"]=owner,["foreign"]=foreign,["a"]=a,["b"]=b,["foreignAccount"]=c,["ownedAccounts"]=new JsonArray(a,b,c),["ownedChildren"]=children,["cookies"]=cookies,["snapshot"]=baseline};
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);await JsonSerializer.SerializeAsync(file,config);
    }
}



[TestFixture,NonParallelizable,Category("MaillerImportSuccessHttp")]
public sealed class MaillerImportSuccessHttpContractTests
{
    private MaillerReadEnvironment env=null!;private JsonObject config=null!,baseline=null!;private HttpClient client=null!;private IWebHost? host;private MaillerOwnedImapSuccessPeer peer=null!;
    private string configPath=null!,configHash=null!,session=null!;private int port,forbidden;private bool jobStarted;
    private int Id(string name)=>config[name]!.GetValue<int>();
    [OneTimeSetUp]public async Task Start(){
        env=new();configPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG")!;configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG_SHA256")!;Frozen();config=JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));baseline=config["snapshot"]!.DeepClone().AsObject();
        session=env.Run+"-owned-import-success";port=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_IMAP_PORT")!);Assert.That(port,Is.InRange(1025,65535));Assert.That(config["imapPort"]!.GetValue<int>(),Is.EqualTo(port));Assert.That(config["imapHost"]!.GetValue<string>(),Is.EqualTo("127.0.0.1"));Assert.That(config["scope"]!.GetValue<string>(),Is.EqualTo("owned-import-success-only"));peer=new(port,env.Run);State();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(s=>{
                env.Services(s);s.AddSingleton(new Mailler.Api.Configuration.RuntimeOptions{DisableSmtpListener=true,AutoMigrate=false,AllowInsecureOidcTls=false});s.AddSingleton<Mailler.Api.Services.ImportWorkflowService>();s.AddScoped<Mailler.Api.Services.LocalSmtpSendService>();
                s.AddControllers(o=>o.Conventions.Add(new SafeActions())).AddJsonOptions(o=>o.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower).ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(MessagesController).Assembly));p.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{
                app.Use(async(context,next)=>{var path=context.Request.Path.Value!;if(path!="/api/messages/import/folders"&&path!="/api/messages/import/multi"&&path!="/api/messages/import/progress/"+session&&path!="/api/messages/import/stop/"+session){Interlocked.Increment(ref forbidden);throw new InvalidOperationException("Only owned import-success paths permitted");}await next(context);});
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
    private void OwnAccount(int account){Assert.That(new[]{Id("a"),Id("b")}.Contains(account),Is.True);using var db=new NpgsqlConnection(env.Connection);db.Open();using var cmd=new NpgsqlCommand("SELECT count(*) FROM email_accounts WHERE id=@id AND user_id=@owner",db);cmd.Parameters.AddWithValue("id",account);cmd.Parameters.AddWithValue("owner",Id("owner"));Assert.That((long)cmd.ExecuteScalar()!,Is.EqualTo(1));}
    private void Added(int account,DateTimeOffset before,DateTimeOffset after){
        var current=env.Snapshot();var priorIds=baseline["messages"]!.AsArray().Select(x=>x!["id"]!.GetValue<int>()).ToHashSet();var added=current["messages"]!.AsArray().Where(x=>!priorIds.Contains(x!["id"]!.GetValue<int>())).ToArray();Assert.That(added,Has.Length.EqualTo(2));
        foreach(var index in new[]{1,2}){
            var messageId=env.Run+"-imap-"+(index==1?"a":"b")+"@example.test";var row=added.Single(x=>x!["message_id"]!.GetValue<string>()==messageId)!;
            var created=DateTimeOffset.Parse(row["created_at"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal);Assert.That(created,Is.InRange(before.AddMilliseconds(-1),after.AddMilliseconds(1)));
            var expected=new JsonObject{["id"]=row["id"]!.DeepClone(),["account_id"]=account,["message_id"]=messageId,["from_address"]="sender@example.test",["to_addresses"]="recipient@example.test",["cc_addresses"]="",["subject"]=index==1?"Alpha":"(no subject)",["body_text"]=index==1?"plain alpha\r\n":"plain beta",["body_html"]=index==1?"":"<b>beta</b>",["received_date"]="2026-01-01T12:00:00",["is_read"]=false,["is_starred"]=false,["folder"]="INBOX",["raw_headers"]=new JsonObject(),["created_at"]=row["created_at"]!.DeepClone()};
            // MIME trailing-newline literals and timestamp lexical form are provisional .NET oracles.
            Assert.That(JsonNode.DeepEquals(row,expected),Is.True,row.ToJsonString());baseline["messages"]!.AsArray().Add(expected);
        }
        State(); // Whole SQL snapshot: no other row or column may have changed.
    }
    private async Task Import(int account,bool replay){
        OwnAccount(account);State();var connections=peer.Accepted;var receipts=peer.Receipts.Count;
        using var progress=await Send("progress",streaming:true);Assert.That(progress.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(progress.Content.Headers.ContentType?.ToString(),Is.EqualTo("text/event-stream"));
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(25));using var reader=new StreamReader(await progress.Content.ReadAsStreamAsync(deadline.Token),Encoding.UTF8);
        Assert.That(JsonNode.DeepEquals(await Event(reader,deadline.Token),new JsonObject{["type"]="connected",["session_id"]=session}),Is.True);
        var input=Input(true);input["account_id"]=account;input["folders"]=new JsonArray("INBOX","Archive");var before=DateTimeOffset.UtcNow;OwnAccount(account);jobStarted=true;
        using(var started=await Send("multi",input)){Assert.That(JsonNode.DeepEquals(await Body(started,202),new JsonObject{["message"]="Import started",["session_id"]=session,["folders"]=2}),Is.True);}
        JsonObject? terminal=null;var logs=new List<string>();while(await Event(reader,deadline.Token) is {} item){
            Assert.That(item.Select(x=>x.Key),Is.EquivalentTo(new[]{"session_id","type","level","message","timestamp","results","error"}));Assert.That(item["session_id"]!.GetValue<string>(),Is.EqualTo(session));Assert.That(DateTimeOffset.Parse(item["timestamp"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture),Is.InRange(before.AddMilliseconds(-1),DateTimeOffset.UtcNow));
            if(item["type"]!.GetValue<string>()=="complete"){terminal=item;break;}
            Assert.That(item["type"]!.GetValue<string>(),Is.EqualTo("log"));Assert.That(item["error"],Is.Null);Assert.That(item["results"],Is.Null);Assert.That(item["level"]!.GetValue<string>(),Is.AnyOf("info","success","warning","error"));logs.Add(item["message"]!.GetValue<string>());
        }
        Assert.That(terminal,Is.Not.Null);Assert.That(terminal!["level"],Is.Null);Assert.That(terminal["message"],Is.Null);Assert.That(terminal["error"],Is.Null);
        Assert.That(JsonNode.DeepEquals(terminal["results"],new JsonObject{["total_imported"]=replay?0:2,["total_skipped"]=replay?3:1,["cancelled"]=false,["folders"]=new JsonArray(new JsonObject{["name"]="INBOX",["imported"]=replay?0:2,["skipped"]=replay?2:0,["error"]=null,["cancelled"]=false},new JsonObject{["name"]="Archive",["imported"]=0,["skipped"]=1,["error"]=null,["cancelled"]=false})}),Is.True,terminal.ToJsonString());
        Assert.That(await Event(reader,deadline.Token),Is.Null);jobStarted=false;await peer.Drained(connections+2);var after=DateTimeOffset.UtcNow;
        Assert.That(peer.Receipts.Skip(receipts).SelectMany(x=>x.FetchedIds),Is.EqualTo(new[]{"INBOX:1","INBOX:2","Archive:1"}));Assert.That(logs,Does.Contain("[1/2] Processing folder: INBOX"));Assert.That(logs,Does.Contain("[2/2] Processing folder: Archive"));
        if(replay)State();else Added(account,before,after);await Exact("stop",null,404,NoActive());
    }
    [Test]public async Task EnumeratesImportsDeduplicatesAndKeepsAccountScopedMessages(){
        using(var folders=await Send("folders",Input(false))){Assert.That(JsonNode.DeepEquals(await Body(folders,200),new JsonObject{["folders"]=new JsonArray(new JsonObject{["name"]="Archive",["display_name"]="Archive",["has_children"]=false},new JsonObject{["name"]="INBOX",["display_name"]="INBOX",["has_children"]=false})}),Is.True);}
        await peer.Drained(1);Assert.That(peer.Receipts.Single().FetchedIds,Is.Empty);State();
        var foreign=Input(true);foreign["account_id"]=Id("foreignAccount");await Exact("multi",foreign,403,Error("Invalid account"));
        await Import(Id("a"),false);await Import(Id("a"),true);await Import(Id("b"),false);
        Assert.That(peer.Accepted,Is.EqualTo(7));State();
    }
    [OneTimeTearDown]public async Task Stop(){try{if(baseline!=null&&peer!=null)State();}finally{
        // Failure cleanup cancels only the one fixture-owned job, never enumerates jobs.
        try{if(jobStarted&&client!=null){using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));using var request=new HttpRequestMessage(HttpMethod.Post,"/api/messages/import/stop/"+session);request.Headers.TryAddWithoutValidation("Cookie",config["cookies"]!["owner"]!.GetValue<string>());using var response=await client.SendAsync(request,timeout.Token);}}finally{client?.Dispose();if(peer!=null)await peer.DisposeAsync();if(host!=null){await host.StopAsync();host.Dispose();}}
    }}
}


