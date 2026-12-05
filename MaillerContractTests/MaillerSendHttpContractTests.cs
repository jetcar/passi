// Integrated reference candidate: real service and owned non-relaying SMTP peer only.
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
[TestFixture,NonParallelizable,Category("MaillerSendPreparation")]
public sealed class MaillerSendPreparationTests
{
    [Test] public async Task AppendFreshOwnedMutationFixtureAndSaveRealCookies()
    {
        
        var env=new MaillerReadEnvironment();
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_SEND_CONFIG")!;
        Assert.That(Path.IsPathFullyQualified(path),Is.True);Assert.That(File.Exists(path),Is.False);
        // Existing read preparation must have initialized the fresh database outside coverage.
        Assert.That(File.Exists(env.ConfigPath),Is.True);
        var initial=env.Snapshot();var prefix=env.Run+":send:";
        using var db=new NpgsqlConnection(env.Connection);db.Open();
        int Insert(string sql,params (string,object)[] values){using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in values)cmd.Parameters.AddWithValue(key,value);return (int)cmd.ExecuteScalar()!;}
        var owner=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic owner','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"owner"),("email",prefix+"owner@example.test"));
        var foreign=Insert("INSERT INTO users(oidc_sub,email,display_name,created_at,updated_at) VALUES(@sub,@email,'synthetic sentinel','2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("sub",prefix+"foreign"),("email",prefix+"foreign@example.test"));
        int Account(int user,string email,bool preferred)=>Insert("INSERT INTO email_accounts(user_id,email_address,is_default,created_at,updated_at) VALUES(@user,@email,@preferred,'2026-01-02 03:04:05','2026-01-02 03:04:05') RETURNING id",("user",user),("email",email),("preferred",preferred));
        var a=Account(owner,env.Run+"-send-owner@example.test",true);var b=Account(owner,env.Run+"-send-recipient@example.test",false);var c=Account(foreign,env.Run+"-send-sentinel@example.test",true);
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
        var config=new JsonObject{["run"]=env.Run,["smtpPort"]=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_SMTP_PORT")!),["owner"]=owner,["foreign"]=foreign,["a"]=a,["b"]=b,["foreignAccount"]=c,["ownedAccounts"]=new JsonArray(a,b,c),["ownedChildren"]=children,["cookies"]=cookies,["snapshot"]=baseline};
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);await JsonSerializer.SerializeAsync(file,config);
    }
}


[TestFixture,NonParallelizable,Category("MaillerSendHttp")]
public sealed class MaillerSendHttpContractTests
{
    private MaillerReadEnvironment env=null!;private JsonObject config=null!,expected=null!;private HttpClient client=null!;private IWebHost? host;private MaillerOwnedSmtpSink sink=null!;
    private string configPath=null!,configHash=null!;private int forbidden;
    private int Id(string name)=>config[name]!.GetValue<int>();
    private static JsonObject Row(JsonObject state,string table,int id)=>state[table]!.AsArray().Single(x=>x!["id"]!.GetValue<int>()==id)!.AsObject();
    private string Email(string account)=>Row(expected,"email_accounts",Id(account))["email_address"]!.GetValue<string>();
    [OneTimeSetUp]public async Task Start()
    {
        env=new();configPath=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_SEND_CONFIG")!;configHash=Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_SEND_CONFIG_SHA256")!;Frozen();config=JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();Assert.That(config["run"]!.GetValue<string>(),Is.EqualTo(env.Run));expected=config["snapshot"]!.DeepClone().AsObject();
        var port=int.Parse(Environment.GetEnvironmentVariable("PASSI_CONTRACT_MAILLER_SMTP_PORT")!);Assert.That(port,Is.InRange(1025,65535));Assert.That(port,Is.EqualTo(config["smtpPort"]!.GetValue<int>()));
        sink=new(port,new[]{Email("a"),Email("b"),Email("foreignAccount")});State();
        var target=Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");Uri address;
        if(string.IsNullOrEmpty(target)){
            host=new WebHostBuilder().UseKestrel().UseUrls("http://127.0.0.1:0").ConfigureAppConfiguration((_,c)=>{
                Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(c,new Dictionary<string,string?>{{"SMTP_HOST","127.0.0.1"},{"SMTP_SEND_PORT",port.ToString(System.Globalization.CultureInfo.InvariantCulture)},{"SendgridApiKey",""},{"SENDGRID_SMTP_HOST","127.0.0.1"},{"SENDGRID_SMTP_PORT",port.ToString(System.Globalization.CultureInfo.InvariantCulture)}});
            }).ConfigureServices(s=>{
                env.Services(s);s.AddSingleton(new Mailler.Api.Configuration.RuntimeOptions{DisableSmtpListener=true,AutoMigrate=false});s.AddSingleton<Mailler.Api.Services.ImportWorkflowService>();s.AddScoped<Mailler.Api.Services.LocalSmtpSendService>();
                s.AddControllers(o=>o.Conventions.Add(new OnlySend())).AddJsonOptions(o=>o.JsonSerializerOptions.PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower).ConfigureApplicationPartManager(p=>{p.ApplicationParts.Clear();p.ApplicationParts.Add(new AssemblyPart(typeof(MessagesController).Assembly));p.FeatureProviders.Add(new Selected());});
            }).Configure(app=>{
                app.Use(async(context,next)=>{if(context.Request.Method!="POST"||context.Request.Path!="/api/messages/send"){Interlocked.Increment(ref forbidden);throw new InvalidOperationException("Only synthetic send action enabled");}await next(context);});
                app.UseRouting();app.UseAuthentication();app.UseAuthorization();app.UseEndpoints(e=>e.MapControllers());
            }).Build();await host.StartAsync();address=new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single());
        }else address=PublicHttpContractTests.ValidateBaseUrl(target);
        client=new HttpClient(new SocketsHttpHandler{UseCookies=false,UseProxy=false,AllowAutoRedirect=false}){BaseAddress=address,Timeout=TimeSpan.FromSeconds(30)};
    }
    private sealed class Selected:IApplicationFeatureProvider<ControllerFeature>{public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature f){foreach(var t in f.Controllers.Where(t=>t!=typeof(MessagesController).GetTypeInfo()).ToArray())f.Controllers.Remove(t);}}
    private sealed class OnlySend:Microsoft.AspNetCore.Mvc.ApplicationModels.IApplicationModelConvention{public void Apply(Microsoft.AspNetCore.Mvc.ApplicationModels.ApplicationModel m){foreach(var c in m.Controllers)foreach(var a in c.Actions.Where(a=>a.ActionMethod.Name!="Send").ToArray())c.Actions.Remove(a);}}
    private void Frozen()=>Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(configPath))),Is.EqualTo(configHash));
    private static JsonNode Normalize(JsonNode source){var clone=source.DeepClone().AsObject();foreach(var table in clone.Select(x=>x.Key).ToArray())clone[table]=new JsonArray(clone[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());return clone;}
    private void State(){Frozen();Assert.That(JsonNode.DeepEquals(Normalize(env.Snapshot()),Normalize(expected)),Is.True,"Exact full SQL state");Assert.That(forbidden,Is.Zero);Assert.That(sink.Errors,Is.Empty);}
    private JsonObject Input()=>new(){["account_id"]=Id("a"),["to"]=Email("b"),["subject"]="Synthetic send",["text"]="plain body"};
    private async Task<HttpResponseMessage> Send(JsonNode input,string? identity="owner"){
        State();using var request=new HttpRequestMessage(HttpMethod.Post,"/api/messages/send"){Content=new StringContent(input.ToJsonString(),Encoding.UTF8,"application/json")};
        if(identity!=null)request.Headers.TryAddWithoutValidation("Cookie",identity=="tampered"?".AspNetCore.Cookies=invalid":config["cookies"]![identity]!.GetValue<string>());return await client.SendAsync(request);
    }
    private static async Task<JsonObject> Body(HttpResponseMessage response,int status){Assert.That((int)response.StatusCode,Is.EqualTo(status));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json; charset=utf-8"));Assert.That(response.Headers.Location,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();}
    private async Task Rejected(JsonNode input,int status,string? error=null,string? identity="owner"){
        var connections=sink.Connections;var receipts=sink.Receipts.Count;using var response=await Send(input,identity);Assert.That((int)response.StatusCode,Is.EqualTo(status));
        if(error!=null)Assert.That(JsonNode.DeepEquals(await Body(response,status),new JsonObject{["error"]=error}),Is.True);else Assert.That(await response.Content.ReadAsByteArrayAsync(),Is.Empty);
        State();Assert.That(sink.Connections,Is.EqualTo(connections));Assert.That(sink.Receipts.Count,Is.EqualTo(receipts));
    }
    private static DateTime Time(JsonNode value)=>DateTime.SpecifyKind(DateTime.Parse(value.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind),DateTimeKind.Utc);
    private async Task<string> Success(JsonObject input,string[] recipients)
    {
        sink.Mode="accept";var receipts=sink.Receipts.Count;var connections=sink.Connections;var before=DateTime.UtcNow;
        using var response=await Send(input);var body=await Body(response,200);var after=DateTime.UtcNow;var receipt=await sink.Completed(receipts);
        Assert.That(sink.Connections,Is.EqualTo(connections+1));Assert.That(receipt.Accepted,Is.True);Assert.That(receipt.From,Is.EqualTo(Email("a")));Assert.That(receipt.Recipients,Is.EqualTo(recipients));
        using var mime=MimeKit.MimeMessage.Load(new MemoryStream(receipt.Data));
        Assert.That(mime.From.Mailboxes.Select(x=>x.Address),Is.EqualTo(new[]{Email("a")}));Assert.That(mime.Subject,Is.EqualTo(input["subject"]!.GetValue<string>()));
        var wireText=(input["text"]?.GetValue<string>()??"").Replace("\r\n","\n",StringComparison.Ordinal);
        var wireHtml=(input["html"]?.GetValue<string>()??"").Replace("\r\n","\n",StringComparison.Ordinal);
        // A single MIME body includes the SMTP final line ending. Multipart boundary framing
        // consumes that delimiter instead. Preserve all input whitespace; do not TrimEnd it.
        if(input["html"]==null&&input["text"]!=null&&!wireText.EndsWith('\n'))wireText+="\n";
        if(input["text"]==null&&input["html"]!=null&&!wireHtml.EndsWith('\n'))wireHtml+="\n";
        Assert.That((mime.TextBody??"").Replace("\r\n","\n",StringComparison.Ordinal),Is.EqualTo(wireText));
        Assert.That((mime.HtmlBody??"").Replace("\r\n","\n",StringComparison.Ordinal),Is.EqualTo(wireHtml));Assert.That(mime.Bcc,Is.Empty,"Bcc recipients belong in the SMTP envelope, not transmitted headers");
        var to=MimeKit.InternetAddressList.Parse(input["to"]!.GetValue<string>()).Mailboxes.Select(x=>x.Address).ToArray();Assert.That(mime.To.Mailboxes.Select(x=>x.Address),Is.EqualTo(to));
        var cc=input["cc"]?.GetValue<string>();var ccAddresses=string.IsNullOrWhiteSpace(cc)?Array.Empty<string>():MimeKit.InternetAddressList.Parse(cc).Mailboxes.Select(x=>x.Address).ToArray();Assert.That(mime.Cc.Mailboxes.Select(x=>x.Address),Is.EqualTo(ccAddresses));
        var messageId=body["message_id"]!.GetValue<string>();Assert.That(messageId,Is.Not.Empty);Assert.That(messageId,Is.EqualTo(mime.MessageId));Assert.That(JsonNode.DeepEquals(body,new JsonObject{["message"]="Email sent successfully",["message_id"]=messageId}),Is.True);
        var actual=env.Snapshot();var priorIds=expected["messages"]!.AsArray().Select(x=>x!["id"]!.GetValue<int>()).ToHashSet();var added=actual["messages"]!.AsArray().Where(x=>!priorIds.Contains(x!["id"]!.GetValue<int>())).ToArray();Assert.That(added.Length,Is.EqualTo(1));var row=added.Single()!;
        foreach(var field in new[]{"received_date","created_at"})Assert.That(Time(row[field]!),Is.InRange(before.AddTicks(-10),after));
        var wanted=new JsonObject{["id"]=row["id"]!.DeepClone(),["account_id"]=Id("a"),["message_id"]=messageId,["from_address"]=Email("a"),["to_addresses"]=input["to"]!.DeepClone(),["cc_addresses"]=input["cc"]?.GetValue<string>()??"",["subject"]=input["subject"]!.DeepClone(),["body_text"]=input["text"]?.GetValue<string>()??"",["body_html"]=input["html"]?.GetValue<string>()??"",["received_date"]=row["received_date"]!.DeepClone(),["is_read"]=true,["is_starred"]=false,["folder"]="SENT",["raw_headers"]=new JsonObject(),["created_at"]=row["created_at"]!.DeepClone()};
        expected["messages"]!.AsArray().Add(wanted);State();return messageId;
    }
    [Test]public async Task RealServiceSendsOnlyToOwnedLoopbackPeerAndPersistsAfterAcceptance()
    {
        foreach(var identity in new string?[]{null,"tampered","expired"})await Rejected(Input(),401,identity:identity);
        await Rejected(Input(),401,"Authentication required","unresolved");
        foreach(var id in new[]{Id("foreignAccount"),int.MaxValue}){var body=Input();body["account_id"]=id;await Rejected(body,403,"Invalid account");}
        foreach(var field in new[]{"account_id","to","subject"}){var body=Input();body.Remove(field);await Rejected(body,400,"Missing required fields: account_id, to, subject");}
        foreach(var field in new[]{"to","subject"}){var body=Input();body[field]="   ";await Rejected(body,400,"Missing required fields: account_id, to, subject");}
        // Missing Sendgrid key throws before any provider connection; explicit config also pins its host.
        var external=Input();external["to"]=env.Run+"-not-an-account@example.invalid";await Rejected(external,500);
        var mixed=Input();mixed["to"]=Email("b")+", "+env.Run+"-not-an-account@example.invalid";await Rejected(mixed,500);
        foreach(var mode in new[]{"reject-recipient","reject-data","disconnect"}){
            sink.Mode=mode;var prior=sink.Receipts.Count;var connections=sink.Connections;using var response=await Send(Input());Assert.That((int)response.StatusCode,Is.EqualTo(500));Assert.That(await response.Content.ReadAsByteArrayAsync(),Is.Empty);
            var receipt=await sink.Completed(prior);Assert.That(sink.Connections,Is.EqualTo(connections+1));Assert.That(receipt.Accepted,Is.False);Assert.That(receipt.Data.Length>0,Is.EqualTo(mode=="reject-data"));State();
        }
        var rich=Input();rich["to"]="Recipient <"+Email("b")+">, "+Email("b");rich["cc"]=Email("foreignAccount");rich["bcc"]=Email("a")+", "+Email("b");rich["subject"]="Synthetic ünicode";rich["text"]="plain ünicode\n.dot";rich["html"]="<b>synthetic ünicode</b>";
        await Success(rich,new[]{Email("b"),Email("foreignAccount"),Email("a")});
        var first=await Success(Input(),new[]{Email("b")});var replay=await Success(Input(),new[]{Email("b")});Assert.That(replay,Is.Not.EqualTo(first),"No idempotency key exists; repeated HTTP sends create distinct messages");
        var html=Input();html.Remove("text");html["html"]="<p>only HTML</p>";await Success(html,new[]{Email("b")});
    }
    [OneTimeTearDown]public async Task Stop(){try{if(expected!=null&&sink!=null)State();}finally{client?.Dispose();if(host!=null){await host.StopAsync();host.Dispose();}if(sink!=null)await sink.DisposeAsync();}}
}

