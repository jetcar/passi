// Shared real-HTTP contract; frozen .NET reference and identical Rust pair evidence are recorded in tasks/rust-backend.md.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Models;
using NodaTime;
using Npgsql;
using NUnit.Framework;
using Services;
namespace BackendContractTests;
public sealed partial class AuthSessionHttpContractTests
{
    private sealed record DeleteCodeOwned(long Id,string Email,long Sentinel,long[] Invitations);
    private readonly Dictionary<string,DeleteCodeOwned> deleteCodeOwned=new(StringComparer.Ordinal);
    private readonly HashSet<string> deleteCodeAbsent=new(StringComparer.Ordinal);
    private static void DeleteCodePermission(){if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only")Assert.Ignore("Fresh fixture-owned invitation replacement required");}
    private Dictionary<string,string> DeleteCodeCache()
    {
        using var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]));
        var keys=raw.GetAllKeys().OrderBy(x=>x,StringComparer.Ordinal).ToArray();if(keys.Length==0)return new();var values=raw.MGet(keys);
        Assert.That(values.Length,Is.EqualTo(keys.Length));return keys.Select((key,i)=>new KeyValuePair<string,string>(key,values[i]==null?null!:Encoding.UTF8.GetString(values[i]))).ToDictionary();
    }
    private JsonObject DeleteCodeSql()
    {
        using var db=new NpgsqlConnection(connection);db.Open();var tables=new List<string>();
        using(var command=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
        using(var reader=command.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
        var result=new JsonObject();foreach(var table in tables){var quoted="\""+table.Replace("\"","\"\"")+"\"";
            using var command=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM public."+quoted+" t",db);
            result[table]=JsonNode.Parse((string)command.ExecuteScalar()!);
        }return result;
    }


    private static void DeleteCodeState(JsonNode actual,JsonNode expected)=>Assert.That(JsonNode.DeepEquals(actual,expected),Is.True,"Unexpected full persisted state delta");
    private static void DeleteCodeCacheState(Dictionary<string,string> actual,Dictionary<string,string> expected)=>Assert.That(actual.OrderBy(x=>x.Key,StringComparer.Ordinal),Is.EqualTo(expected.OrderBy(x=>x.Key,StringComparer.Ordinal)));
    private static string DeleteCodeDirectory(){var root=Path.Combine(NotificationDirectory(),"delete-emails");Directory.CreateDirectory(root);return root;}
    private static JsonObject[] DeleteCodeReceipts()=>Directory.GetFiles(DeleteCodeDirectory(),"*.json").OrderBy(x=>x,StringComparer.Ordinal).Select(x=>JsonNode.Parse(File.ReadAllText(x))!.AsObject()).ToArray();
    private DeleteCodeOwned DeleteCodeSeed(int oldCount=3,bool fail=false,bool noAt=false)
    {
        DeleteCodePermission();using var db=Database();var email=(fail?"contract-delete-fail-":"")+run+":delete-code:"+Guid.NewGuid().ToString("N")+(noAt?"":"@contract.example");
        var owner=new UserDb{Guid=Guid.NewGuid(),EmailHash=email};var sentinel=new UserDb{Guid=Guid.NewGuid(),EmailHash=email+":sentinel"};
        var device=new DeviceDb{DeviceId=email,Platform="contract",NotificationToken=email+":push"};db.Users.AddRange(owner,sentinel);db.Devices.Add(device);db.SaveChanges();
        owner.DeviceId=device.Id;db.UserDevices.Add(new UserDeviceDb{UserId=owner.Id,DeviceId=device.Id});db.Certificates.Add(new CertificateDb{UserId=owner.Id,Thumbprint=email+":cert",PublicCert="synthetic"});
        db.Invitations.Add(new UserInvitationDb{UserId=sentinel.Id,Code="sentinel",TryCount=0});
        var old=Enumerable.Range(0,oldCount).Select(i=>new UserInvitationDb{UserId=owner.Id,Code="old"+i,TryCount=i==2?10:0,IsConfirmed=i==1,Delete=i==0?true:i==1?false:null}).ToArray();db.Invitations.AddRange(old);db.SaveChanges();
        var owned=new DeleteCodeOwned(owner.Id,email,sentinel.Id,old.Select(x=>x.Id).ToArray());deleteCodeOwned.Add(email,owned);
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"delete-code-owned-"+Guid.NewGuid().ToString("N")+".json");using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,owned);TestContext.AddTestAttachment(path,"Only these fresh invitation rows may be replaced");return owned;
    }
    private async Task<HttpResponseMessage> DeleteCodeRequest(string? email)
    {
        DeleteCodePermission();var normalized=email?.Trim();
        if(!string.IsNullOrEmpty(normalized)){
            Assert.That(deleteCodeOwned.ContainsKey(normalized)||deleteCodeAbsent.Contains(normalized),Is.True,"Unowned email must not reach deletion-code workflow");
            using var db=Database();var user=db.Users.AsNoTracking().SingleOrDefault(x=>x.EmailHash==normalized);
            if(deleteCodeAbsent.Contains(normalized))Assert.That(user,Is.Null);
            else {var own=deleteCodeOwned[normalized];Assert.That(user!.Id,Is.EqualTo(own.Id));Assert.That(db.Invitations.Where(x=>x.UserId==own.Id).Select(x=>x.Id).OrderBy(x=>x).ToArray(),Is.EqualTo(own.Invitations.OrderBy(x=>x).ToArray()));Assert.That(db.Users.Any(x=>x.Id==own.Sentinel),Is.True);}
        }
        using var request=new HttpRequestMessage(HttpMethod.Post,"/passiapi/api/SignUp/Delete"){Content=new StringContent(JsonSerializer.Serialize(new{email}),Encoding.UTF8,"application/json")};return await client.SendAsync(request);
    }
    private static async Task DeleteCodeOk(HttpResponseMessage response){Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);}
    private async Task<DeleteCodeOwned> DeleteCodeChanged(DeleteCodeOwned owned,string requestEmail,bool failed=false)
    {
        var before=DeleteCodeSql();var cache=DeleteCodeCache();var receipts=DeleteCodeReceipts();var start=SystemClock.Instance.GetCurrentInstant();
        using var response=await DeleteCodeRequest(requestEmail);
        if(failed){Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.InternalServerError));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));DeleteCodeState(JsonNode.Parse(await response.Content.ReadAsStringAsync())!,new JsonObject{["Data"]=null,["Succeeded"]=false,["errors"]="Synthetic deletion email failure"});}
        else await DeleteCodeOk(response);
        using var db=Database();var invitation=db.Invitations.AsNoTracking().Single(x=>x.UserId==owned.Id);
        Assert.That(owned.Invitations,Does.Not.Contain(invitation.Id));Assert.That(invitation.Code,Does.Match("^[1-9][0-9]{5}$"));Assert.That(invitation.TryCount,Is.Zero);Assert.That(invitation.IsConfirmed,Is.False);Assert.That(invitation.Delete,Is.True);
        Assert.That(invitation.CreationTime,Is.InRange(start-Duration.FromTicks(10),SystemClock.Instance.GetCurrentInstant()));Assert.That(invitation.ModifiedTime,Is.Not.Null);Assert.That(invitation.ModifiedTime!.Value,Is.InRange(start-Duration.FromTicks(10),SystemClock.Instance.GetCurrentInstant()));Assert.That(invitation.ModifiedById,Is.Null);
        var actual=DeleteCodeSql();var expected=before.DeepClone().AsObject();var rows=expected["Invitations"]!.AsArray();foreach(var row in rows.Where(x=>x!["UserId"]!.GetValue<long>()==owned.Id).ToArray())rows.Remove(row);
        rows.Add(actual["Invitations"]!.AsArray().Single(x=>x!["Id"]!.GetValue<long>()==invitation.Id)!.DeepClone());
        // Every newly adopted field was independently checked above; all other tables/rows remain exact.
        foreach(var state in new[]{actual,expected})state["Invitations"]=new JsonArray(state["Invitations"]!.AsArray().OrderBy(x=>x!["Id"]!.GetValue<long>()).Select(x=>x!.DeepClone()).ToArray());DeleteCodeState(actual,expected);DeleteCodeCacheState(DeleteCodeCache(),cache);
        var all=DeleteCodeReceipts();Assert.That(all.Length,Is.EqualTo(receipts.Length+1));foreach(var old in receipts)Assert.That(all.Any(x=>JsonNode.DeepEquals(x,old)),Is.True);
        var added=all.Single(x=>!receipts.Any(old=>JsonNode.DeepEquals(x,old)));
        DeleteCodeState(added,new JsonObject{["method"]="deletion",["email"]=owned.Email,["code"]=invitation.Code,["failed"]=failed,["committedInvitationId"]=invitation.Id});
        var next=owned with{Invitations=[invitation.Id]};deleteCodeOwned[owned.Email]=next;
        var manifest=Path.Combine(TestContext.CurrentContext.WorkDirectory,"delete-code-replacement-"+Guid.NewGuid().ToString("N")+".json");using(var file=new FileStream(manifest,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,next);TestContext.AddTestAttachment(manifest,"Fresh replacement remains fixture-owned for repeat");return next;
    }
    [TestCase(0),TestCase(1),TestCase(3),Category("SignupDeleteHttp")]
    public async Task DeletionCodeReplacesEveryOwnedInvitationOnly(int count){var owned=DeleteCodeSeed(count);await DeleteCodeChanged(owned,owned.Email);}
    [Test,Category("SignupDeleteHttp")]
    public async Task PaddedEmailIsTrimmedBeforeLookupAndDelivery(){var owned=DeleteCodeSeed();await DeleteCodeChanged(owned," \t"+owned.Email+"\r\n ");}
    [Test,Category("SignupDeleteHttp")]
    public async Task EmailSyntaxIsNotRequiredBeyondNonblank(){var owned=DeleteCodeSeed(noAt:true);await DeleteCodeChanged(owned,owned.Email);}
    [Test,Category("SignupDeleteHttp")]
    public async Task RepeatReplacesPreviousFreshGrant(){var owned=DeleteCodeSeed();owned=await DeleteCodeChanged(owned,owned.Email);await DeleteCodeChanged(owned,owned.Email);/* Code may randomly repeat: assert new row, not code uniqueness. */}
    [Test,Category("SignupDeleteHttp")]
    public async Task DeliveryFailureOccursAfterCommittedReplacement(){var owned=DeleteCodeSeed(fail:true);await DeleteCodeChanged(owned,owned.Email,failed:true);}
    [TestCase(false),TestCase(true),Category("SignupDeleteHttp")]
    public async Task UnknownOrDifferentCaseEmailDoesNothing(bool wrongCase){var own=DeleteCodeSeed();var email=wrongCase?own.Email.ToUpperInvariant():run+":missing-delete:"+Guid.NewGuid().ToString("N");using(var db=Database())Assert.That(db.Users.Any(x=>x.EmailHash==email),Is.False);deleteCodeAbsent.Add(email);var before=DeleteCodeSql();var cache=DeleteCodeCache();var receipts=JsonSerializer.Serialize(DeleteCodeReceipts());using var response=await DeleteCodeRequest(email);await DeleteCodeOk(response);DeleteCodeState(DeleteCodeSql(),before);DeleteCodeCacheState(DeleteCodeCache(),cache);Assert.That(JsonSerializer.Serialize(DeleteCodeReceipts()),Is.EqualTo(receipts));}
    [TestCase(null),TestCase(""),TestCase(" "),TestCase("\t\r\n"),Category("SignupDeleteHttp")]
    public async Task RequiredEmailStopsBeforeReplacement(string? email){DeleteCodeSeed();var before=DeleteCodeSql();var cache=DeleteCodeCache();var receipts=JsonSerializer.Serialize(DeleteCodeReceipts());using var response=await DeleteCodeRequest(email);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();Assert.That(body["traceId"]!.GetValue<string>(),Is.Not.Empty);body.Remove("traceId");DeleteCodeState(body,new JsonObject{["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.1",["title"]="One or more validation errors occurred.",["status"]=400,["errors"]=new JsonObject{["Email"]=new JsonArray("The Email field is required.")}});DeleteCodeState(DeleteCodeSql(),before);DeleteCodeCacheState(DeleteCodeCache(),cache);Assert.That(JsonSerializer.Serialize(DeleteCodeReceipts()),Is.EqualTo(receipts));}
}
