// Frozen .NET reference: mailler-messages-parity-0c0672b77cee4dd28c47bd0d3d6d0e03.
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
[TestFixture,NonParallelizable,Category("MaillerMessagesPreparation")]
public sealed class MaillerMessagesPreparationTests
{
    [Test] public async Task AppendFreshOwnedMutationFixtureAndSaveRealCookies()
    {
        MaillerMessagesHttpContractTests.Permission();
        var env=new MaillerReadEnvironment();
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG")!;
        Assert.That(Path.IsPathFullyQualified(path),Is.True);Assert.That(File.Exists(path),Is.False);
        // Existing read preparation must have initialized the fresh database outside coverage.
        Assert.That(File.Exists(env.ConfigPath),Is.True);
        var initial=env.Snapshot();var prefix=env.Run+":messages:";
        using var db=new NpgsqlConnection(env.Connection);db.Open();
        int Insert(string sql,params (string,object)[] values){using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in values)cmd.Parameters.AddWithValue(key,value);return (int)cmd.ExecuteScalar()!;}
        var owner=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic owner','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"owner"),("email",prefix+"owner@example.test"));
        var foreign=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic sentinel','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"foreign"),("email",prefix+"foreign@example.test"));
        int Account(int user,string email,bool preferred)=>Insert("INSERT INTO email_accounts(user_id,email_address,is_default,created_at,updated_at) VALUES(@user,@email,@preferred,'2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("user",user),("email",email),("preferred",preferred));
        var a=Account(owner,"first@example.test",true);var b=Account(owner,"second@example.test",false);var c=Account(foreign,"sentinel@example.test",true);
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
        var config=new JsonObject{["run"]=env.Run,["owner"]=owner,["foreign"]=foreign,["a"]=a,["b"]=b,["foreignAccount"]=c,["ownedAccounts"]=new JsonArray(a,b,c),["ownedChildren"]=children,["cookies"]=cookies,["snapshot"]=baseline};
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);await JsonSerializer.SerializeAsync(file,config);
    }
}

[TestFixture,NonParallelizable,Category("MaillerMessagesHttp")]
public sealed class MaillerMessagesHttpContractTests
{
    private MaillerReadEnvironment env=null!;private JsonObject config=null!,expected=null!;private HttpClient client=null!;private IWebHost? host;
    private string configPath=null!,configHash=null!;private int forbiddenAttempts;
    internal static void Permission(){if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only")Assert.Ignore("Fresh fixture-owned message rows only");}
    [OneTimeSetUp]public async Task Start()
    {
        Permission();env=new();configPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG")!;configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG_SHA256")!;Frozen();
        config=JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));expected=config["snapshot"]!.DeepClone().AsObject();State();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureServices(s=>{
                env.Services(s);
                s.AddSingleton(new Mailler.Api.Configuration.RuntimeOptions{DisableSmtpListener=true,AutoMigrate=false,FrontendUrl="http://127.0.0.1:1"});
                s.AddSingleton<Mailler.Api.Services.AppUrlBuilder>();s.AddSingleton<Mailler.Api.Services.ImportWorkflowService>();s.AddScoped<Mailler.Api.Services.LocalSmtpSendService>();
                s.AddControllers(o=>o.Conventions.Add(new SafeActions())).AddJsonOptions(o=>o.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower)
                    .ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(MessagesController).Assembly));p.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{
                app.Use(async(context,next)=>{var p=context.Request.Path.Value!;if(p.Contains("/send",StringComparison.OrdinalIgnoreCase)||p.Contains("/import",StringComparison.OrdinalIgnoreCase)||(p.StartsWith("/auth",StringComparison.OrdinalIgnoreCase)&&p!="/auth/me")){Interlocked.Increment(ref forbiddenAttempts);throw new InvalidOperationException("Forbidden mail/provider action");}await next(context);});
                app.UseRouting();app.UseAuthentication();app.UseAuthorization();app.UseEndpoints(e=>e.MapControllers());
            }).Build();await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{UseCookies=false,UseProxy=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(30)};
    }
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>{public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature f){foreach(var t in f.Controllers.Where(x=>x!=typeof(MessagesController).GetTypeInfo()&&x!=typeof(AuthController).GetTypeInfo()).ToArray())f.Controllers.Remove(t);}}
    private sealed class SafeActions:Microsoft.AspNetCore.Mvc.ApplicationModels.IApplicationModelConvention
    {
        public void Apply(Microsoft.AspNetCore.Mvc.ApplicationModels.ApplicationModel model){foreach(var controller in model.Controllers){var allowed=controller.ControllerType==typeof(MessagesController).GetTypeInfo()?new[]{"GetAll","GetById","Sync","Update","Delete"}:new[]{"GetCurrentUser"};foreach(var action in controller.Actions.Where(a=>!allowed.Contains(a.ActionMethod.Name,StringComparer.Ordinal)).ToArray())controller.Actions.Remove(action);}}
    }
    private int Id(string name)=>config[name]!.GetValue<int>();
    private static JsonObject Row(JsonObject state,string table,int id)=>state[table]!.AsArray().Single(x=>x!["id"]!.GetValue<int>()==id)!.AsObject();
    private void Frozen()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(configPath))),Is.EqualTo(configHash));
    private static JsonNode Normalize(JsonNode source){var clone=source.DeepClone().AsObject();foreach(var table in clone.Select(x=>x.Key).ToArray())clone[table]=new JsonArray(clone[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());return clone;}
    private void State(){Frozen();Assert.That(JsonNode.DeepEquals(Normalize(env.Snapshot()),Normalize(expected)),Is.True,"Every persisted column/table must match the independent expected state");Assert.That(forbiddenAttempts,Is.Zero);}
    private void DeleteGuard(int id){Permission();var owned=config["ownedChildren"]!.AsArray().SingleOrDefault(x=>x!["id"]!.GetValue<int>()==id);Assert.That(owned!=null||id==int.MaxValue,Is.True);var live=env.Snapshot()["messages"]!.AsArray().SingleOrDefault(x=>x!["id"]!.GetValue<int>()==id);if(live!=null){Assert.That(owned,Is.Not.Null);Assert.That(live["account_id"]!.GetValue<int>(),Is.EqualTo(owned!["account_id"]!.GetValue<int>()));var account=Row(expected,"email_accounts",live["account_id"]!.GetValue<int>());Assert.That(account["user_id"]!.GetValue<int>(),Is.AnyOf(Id("owner"),Id("foreign")));}}
    private async Task<HttpResponseMessage> Send(string method,string path,string? body=null,string? identity="owner"){
        State();var route=path.Split('?',2)[0];Assert.That(route is "/auth/me" or "/api/messages" or "/api/messages/sync"||System.Text.RegularExpressions.Regex.IsMatch(route,@"^/api/messages/[0-9]+$"),Is.True,"Only selected local message/identity routes may be requested");if(method=="DELETE")DeleteGuard(int.Parse(route.Split('/').Last()));
        using var request=new HttpRequestMessage(new HttpMethod(method),path);if(identity!=null)request.Headers.TryAddWithoutValidation("Cookie",identity=="tampered"?".AspNetCore.Cookies=invalid":config["cookies"]![identity]!.GetValue<string>());if(body!=null)request.Content=new StringContent(body,Encoding.UTF8,"application/json");return await client.SendAsync(request);
    }
    private static async Task<JsonNode> Body(HttpResponseMessage response,int status){Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;}
    private async Task Exact(string method,string path,string? raw,int status,JsonNode wanted,string? identity="owner"){using var r=await Send(method,path,raw,identity);Assert.That(JsonNode.DeepEquals(await Body(r,status),wanted),Is.True);State();}
    private static JsonObject Error(string error)=>new(){["error"]=error};
    private JsonObject Projection(int id,int accountMode){var row=Row(expected,"messages",id);var result=new JsonObject();foreach(var field in new[]{"id","message_id","from_address","to_addresses","cc_addresses","subject","body_text","body_html","received_date","is_read","is_starred","folder"})result[field]=row[field]?.DeepClone();if(accountMode!=0){var a=Row(expected,"email_accounts",row["account_id"]!.GetValue<int>());var nested=new JsonObject{["email_address"]=a["email_address"]!.DeepClone()};if(accountMode==2)nested["user_id"]=a["user_id"]!.DeepClone();result["account"]=nested;}return result;}
    // Compare datetime values semantically but retain exact field names, types and all other values.
    private static void NormalizeDates(JsonNode node){if(node is JsonObject o){foreach(var pair in o.ToArray()){if(pair.Key=="received_date"&&pair.Value!=null)o[pair.Key]=DateTime.Parse(pair.Value.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind).ToString("yyyy-MM-ddTHH:mm:ss.fffffff");else if(pair.Value!=null)NormalizeDates(pair.Value);}}else if(node is JsonArray a)foreach(var child in a)if(child!=null)NormalizeDates(child);}
    private static void ProjectEqual(JsonNode actual,JsonNode wanted){NormalizeDates(actual);NormalizeDates(wanted);Assert.That(JsonNode.DeepEquals(actual,wanted),Is.True,"Exact projected message JSON");}
    private async Task List(string query,int[] ids,int total,int limit=1000,int offset=0){using var r=await Send("GET","/api/messages"+query);var wanted=new JsonObject{["messages"]=new JsonArray(ids.Select(id=>(JsonNode)Projection(id,1)).ToArray()),["total"]=total,["limit"]=limit,["offset"]=offset};ProjectEqual(await Body(r,200),wanted);State();}
    private async Task Detail(int id){using var r=await Send("GET","/api/messages/"+id);Row(expected,"messages",id)["is_read"]=true;ProjectEqual(await Body(r,200),new JsonObject{["message"]=Projection(id,2)});State();}
    private async Task Patch(int id,string raw,bool read,bool starred,string folder){using var r=await Send("PATCH","/api/messages/"+id,raw);var row=Row(expected,"messages",id);row["is_read"]=read;row["is_starred"]=starred;row["folder"]=folder;ProjectEqual(await Body(r,200),new JsonObject{["message"]=Projection(id,0)});State();}
    [Test]public async Task MessagesAndIdentityHaveExactOwnedStateTransitions()
    {
        var ids=config["ownedChildren"]!.AsArray().Select(x=>x!["id"]!.GetValue<int>()).ToArray();var a=ids[0];var b=ids[1];var c=ids[2];var foreign=ids[3];
        foreach(var identity in new string?[]{null,"tampered","expired","unresolved"}){
            await Exact("GET","/auth/me",null,401,new JsonObject{["authenticated"]=false},identity);
            foreach(var call in new[]{("GET","/api/messages",(string?)null),("GET","/api/messages/"+a,null),("POST","/api/messages/sync","{}"),("PATCH","/api/messages/"+a,"{}"),("DELETE","/api/messages/"+a,null)}){
                if(identity=="unresolved")await Exact(call.Item1,call.Item2,call.Item3,401,Error("Authentication required"),identity);
                else {using var r=await Send(call.Item1,call.Item2,call.Item3,identity);Assert.That((int)r.StatusCode,Is.EqualTo(401));Assert.That(await r.Content.ReadAsByteArrayAsync(),Is.Empty);Assert.That(r.Headers.Location,Is.Null);State();}
            }
        }
        foreach(var identity in new[]{"owner","foreign"}){var u=Row(expected,"users",Id(identity));await Exact("GET","/auth/me",null,200,new JsonObject{["authenticated"]=true,["user"]=new JsonObject{["id"]=u["id"]!.DeepClone(),["email"]=u["email"]!.DeepClone(),["display_name"]=u["display_name"]?.DeepClone()}},identity);}
        await List("",[c,b,a],3);await List("?limit=1&offset=1",[b],3,1,1);await List("?limit=0",[],3,0);await List("?offset=99",[],3,1000,99);
        await List("?folder=aLl",[c,b,a],3);await List("?folder=INBOX",[c,a],2);await List("?folder=inbox",[],0);await List("?folder=%20INBOX%20",[],0);
        await List("?search=ALPHA",[c,a],2);await List("?search=needle",[c],1);await List("?search=sender",[c,b,a],3);await List("?search=%25",[c,b,a],3);
        foreach(var id in new[]{foreign,int.MaxValue})foreach(var method in new[]{"GET","PATCH","DELETE"})await Exact(method,"/api/messages/"+id,method=="PATCH"?"{}":null,404,Error("Message not found"));
        await Exact("POST","/api/messages/sync","{}",400,Error("account_id required"));await Exact("POST","/api/messages/sync","{\"account_id\":null}",400,Error("account_id required"));
        foreach(var id in new[]{Id("foreignAccount"),int.MaxValue})await Exact("POST","/api/messages/sync",JsonSerializer.Serialize(new{account_id=id}),403,Error("Invalid account"));
        foreach(var tuple in new[]{(Id("a"),2),(Id("b"),1)})await Exact("POST","/api/messages/sync",JsonSerializer.Serialize(new{account_id=tuple.Item1}),200,new JsonObject{["message"]="Sync completed",["synced"]=0,["total"]=tuple.Item2});
        await Detail(a);await Detail(a);
        await Patch(a,"{\"is_read\":false,\"is_starred\":true,\"folder\":\"  Saved  \"}",false,true,"Saved");
        await Patch(a,"{\"is_read\":null,\"is_starred\":null,\"folder\":\"   \"}",false,true,"Saved");await Patch(a,"{}",false,true,"Saved");
        await Patch(a,JsonSerializer.Serialize(new{folder=new string('x',100)}),false,true,new string('x',100));
        using(var tooLong=await Send("PATCH","/api/messages/"+a,JsonSerializer.Serialize(new{folder=new string('x',101)}))){Assert.That((int)tooLong.StatusCode,Is.EqualTo(500));Assert.That(await tooLong.Content.ReadAsByteArrayAsync(),Is.Empty);State();}
        foreach(var call in new[]{("GET","/api/messages?limit=oops",(string?)null),("PATCH","/api/messages/"+a,"{\"is_read\":\"oops\"}"),("POST","/api/messages/sync","{\"account_id\":\"oops\"}")}){
            using var invalid=await Send(call.Item1,call.Item2,call.Item3);Assert.That((int)invalid.StatusCode,Is.EqualTo(400));var problem=JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!;Assert.That(problem["status"]!.GetValue<int>(),Is.EqualTo(400));Assert.That(problem["errors"]!.AsObject().Count,Is.GreaterThan(0));State();
        }
        using(var removed=await Send("DELETE","/api/messages/"+a,"{ignored malformed JSON")){Assert.That(JsonNode.DeepEquals(await Body(removed,200),new JsonObject{["message"]="Message deleted successfully"}),Is.True);expected["messages"]!.AsArray().Remove(Row(expected,"messages",a));State();}
        await Exact("DELETE","/api/messages/"+a,null,404,Error("Message not found"));await Exact("GET","/api/messages/"+a,null,404,Error("Message not found"));await List("",[c,b],2);
        await Exact("POST","/api/messages/sync",JsonSerializer.Serialize(new{account_id=Id("a")}),200,new JsonObject{["message"]="Sync completed",["synced"]=0,["total"]=1});
    }
    [OneTimeTearDown]public async Task Stop(){try{if(expected!=null)State();}finally{client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}}}
}

