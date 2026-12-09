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
using passi_webapi.DeviceSecurity;
using Repos;
namespace BackendContractTests;
public sealed partial class AuthSessionHttpContractTests
{
    private sealed record AccountDeleteOwned(long Id,Guid Guid,long SentinelId,Guid SentinelGuid,long Device,string Thumbprint,JsonObject Manifest);
    private static void AccountDeletePermission(){if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only")Assert.Ignore("Explicit fresh owned account graph deletion scope required");}
    private Dictionary<string,string> AccountDeleteCache()
    {
        using var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]));
        var keys=raw.GetAllKeys().OrderBy(x=>x,StringComparer.Ordinal).ToArray();if(keys.Length==0)return new();var values=raw.MGet(keys);
        Assert.That(values.Length,Is.EqualTo(keys.Length));return keys.Select((key,i)=>new KeyValuePair<string,string>(key,values[i]==null?null!:Encoding.UTF8.GetString(values[i]))).ToDictionary();
    }
    private JsonObject AccountDeleteSql()
    {
        using var db=new NpgsqlConnection(connection);db.Open();var tables=new List<string>();
        using(var command=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
        using(var reader=command.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
        var result=new JsonObject();foreach(var table in tables){var quoted="\""+table.Replace("\"","\"\"")+"\"";
            using var command=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM public."+quoted+" t",db);
            result[table]=JsonNode.Parse((string)command.ExecuteScalar()!);
        }return result;
    }

    private static void AccountDeleteEqual(JsonNode actual,JsonNode expected)=>Assert.That(JsonNode.DeepEquals(actual,expected),Is.True,"Full SQL snapshot changed outside owned delta");
    private static void AccountDeleteCacheEqual(Dictionary<string,string> actual,Dictionary<string,string> expected)=>Assert.That(actual.OrderBy(x=>x.Key,StringComparer.Ordinal),Is.EqualTo(expected.OrderBy(x=>x.Key,StringComparer.Ordinal)));
    private AccountDeleteOwned AccountDeleteSeed(bool minimal=false)
    {
        AccountDeletePermission();using var db=Database();var unique=run+":account-delete:"+Guid.NewGuid().ToString("N");
        var owner=new UserDb{Guid=Guid.NewGuid(),EmailHash=unique};var sentinel=new UserDb{Guid=Guid.NewGuid(),EmailHash=unique+":sentinel"};
        var device=new DeviceDb{DeviceId=unique,Platform="contract",NotificationToken=unique+":token"};db.Users.AddRange(owner,sentinel);db.Devices.Add(device);db.SaveChanges();
        var thumb=unique+":cert";db.Certificates.Add(new CertificateDb{UserId=owner.Id,Thumbprint=thumb,PublicCert="not-a-certificate; source only checks stored thumbprint",PrivateCert="synthetic-private"});
        db.Certificates.Add(new CertificateDb{UserId=sentinel.Id,Thumbprint=unique+":sentinel-cert",PublicCert="sentinel"});
        db.Invitations.Add(new UserInvitationDb{UserId=sentinel.Id,Code="sentinel",TryCount=0});
        sentinel.DeviceId=device.Id;db.UserDevices.Add(new UserDeviceDb{UserId=sentinel.Id,DeviceId=device.Id});
        var sessionId=Guid.NewGuid();
        if(!minimal){
            owner.DeviceId=device.Id;db.UserDevices.Add(new UserDeviceDb{UserId=owner.Id,DeviceId=device.Id});
            db.Invitations.AddRange(new UserInvitationDb{UserId=owner.Id,Code="first",TryCount=0,Delete=false},new UserInvitationDb{UserId=owner.Id,Code="second",TryCount=9,Delete=true});
            db.Certificates.Add(new CertificateDb{UserId=owner.Id,Thumbprint=unique+":child-cert",PublicCert="synthetic-child",ParentCertId=thumb,ParentCertSignature="synthetic-signature"});
            db.Sessions.AddRange(new SimpleSessionDb{Guid=sessionId,UserId=owner.Id,Status=SessionStatus.Confirmed,ExpirationTime=SystemClock.Instance.GetCurrentInstant()+Duration.FromHours(4),SignedHashNew="synthetic"},new SimpleSessionDb{Guid=Guid.NewGuid(),UserId=owner.Id,ExpirationTime=SystemClock.Instance.GetCurrentInstant()+Duration.FromHours(4)});
        }
        db.SaveChanges();
        // Long, exclusively fixture-owned Redis sentinels must survive SQL deletion byte-for-byte.
        redis.Add(sessionId.ToString(),new SessionTempRecord{Guid=sessionId,UserId=owner.Id,UserGuid=owner.Guid,Email=owner.EmailHash,ExpirationTime=DateTime.UtcNow.AddHours(4),RandomString="retained-owned-session"},TimeSpan.FromHours(4));
        var token=new DeviceUnlinkService(redis,new UserRepository(db),settings).Issue(owner.Id,device.Id,db.UserDevices.Where(x=>x.UserId==owner.Id&&x.DeviceId==device.Id).Select(x=>(long?)x.Id).SingleOrDefault());
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)));var grant=redis.Get<DeviceUnlinkGrant>(hash);grant.ExpiresAt=DateTimeOffset.UtcNow.AddHours(4);redis.Add(hash,grant,TimeSpan.FromHours(4));
        var state=AccountDeleteSql();var manifest=new JsonObject{["userId"]=owner.Id,["guid"]=owner.Guid,["sharedDeviceId"]=device.Id,["sentinelUserId"]=sentinel.Id,["sessionRedisKey"]=typeof(SessionTempRecord).FullName+"."+sessionId,["unlinkRedisKey"]=typeof(DeviceUnlinkGrant).FullName+"."+hash};
        foreach(var table in new[]{"Sessions","Certificates","Invitations","UserDevices"})manifest[table]=new JsonArray(state[table]!.AsArray().Where(x=>x!["UserId"]!.GetValue<long>()==owner.Id).Select(x=>x!.DeepClone()).ToArray());
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"account-delete-owned-"+Guid.NewGuid().ToString("N")+".json");
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,manifest);TestContext.AddTestAttachment(path,"Owned graph rows; no unlink bearer token");
        return new(owner.Id,owner.Guid,sentinel.Id,sentinel.Guid,device.Id,thumb,manifest);
    }
    private static JsonObject AccountDeletedState(JsonObject original,AccountDeleteOwned owned)
    {
        var expected=original.DeepClone().AsObject();foreach(var table in new[]{"Sessions","Certificates","Invitations","UserDevices"})foreach(var row in expected[table]!.AsArray().Where(x=>x!["UserId"]!.GetValue<long>()==owned.Id).ToArray())expected[table]!.AsArray().Remove(row);
        var users=expected["Users"]!.AsArray();users.Remove(users.Single(x=>x!["Id"]!.GetValue<long>()==owned.Id));return expected;
    }
    private async Task<HttpResponseMessage> AccountDeleteRequest(AccountDeleteOwned owned,JsonObject expected,Guid? requestedGuid,string? thumb,string? body=null,string? invalidGuid=null)
    {
        AccountDeletePermission();AccountDeleteEqual(AccountDeleteSql(),expected);
        using(var db=Database()){
            Assert.That(requestedGuid==null||requestedGuid==owned.Guid||requestedGuid==owned.SentinelGuid,Is.True,"Guid outside this fresh graph");
            if(requestedGuid==null)Assert.That(db.Users.Any(x=>x.Guid==Guid.Empty),Is.False,"Missing Guid must not target an existing empty-Guid account");
            Assert.That(db.Users.Any(x=>x.Id==owned.SentinelId&&x.Guid==owned.SentinelGuid),Is.True);Assert.That(db.Devices.Any(x=>x.Id==owned.Device),Is.True);
            var parent=db.Users.AsNoTracking().SingleOrDefault(x=>x.Id==owned.Id);if(parent!=null){Assert.That(parent.Guid,Is.EqualTo(owned.Guid));
                // Complete dependent-row identity and ownership checks, not only parent ownership.
                foreach(var table in new[]{"Sessions","Certificates","Invitations","UserDevices"}){
                    var rows=new JsonArray(expected[table]!.AsArray().Where(x=>x!["UserId"]!.GetValue<long>()==owned.Id).Select(x=>x!.DeepClone()).ToArray());AccountDeleteEqual(rows,owned.Manifest[table]!);
                }
            }
        }
        var query=new List<string>();if(invalidGuid!=null)query.Add("accountGuid="+Uri.EscapeDataString(invalidGuid));else if(requestedGuid.HasValue)query.Add("accountGuid="+requestedGuid.Value);
        if(thumb!=null)query.Add("thumbprint="+Uri.EscapeDataString(thumb));using var request=new HttpRequestMessage(HttpMethod.Delete,"/passiapi/api/Auth/Delete?"+string.Join("&",query));
        if(body!=null)request.Content=new StringContent(body,Encoding.UTF8,"application/json");return await client.SendAsync(request);
    }
    private static async Task AccountDeleteOk(HttpResponseMessage response){Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);}
    [TestCase(false),TestCase(true),Category("AuthAccountDeleteHttp")]
    public async Task OwnedAccountDeleteRemovesOnlyManifestGraphAndReplayIsEmptySuccess(bool minimal)
    {
        var owned=AccountDeleteSeed(minimal);var before=AccountDeleteSql();var cache=AccountDeleteCache();var expected=AccountDeletedState(before,owned);
        using(var response=await AccountDeleteRequest(owned,before,owned.Guid,owned.Thumbprint))await AccountDeleteOk(response);
        AccountDeleteEqual(AccountDeleteSql(),expected);AccountDeleteCacheEqual(AccountDeleteCache(),cache);
        using var replay=await AccountDeleteRequest(owned,expected,owned.Guid,owned.Thumbprint);await AccountDeleteOk(replay);AccountDeleteEqual(AccountDeleteSql(),expected);AccountDeleteCacheEqual(AccountDeleteCache(),cache);
    }
    [TestCase("foreign-guid"),TestCase("wrong-thumb"),TestCase("case-thumb"),TestCase("padded-thumb"),TestCase("missing-thumb"),TestCase("blank-thumb"),TestCase("missing-guid"),Category("AuthAccountDeleteHttp")]
    public async Task QueryGateMismatchIsEmptySuccessWithoutAnyMutation(string variant)
    {
        var owned=AccountDeleteSeed();var before=AccountDeleteSql();var cache=AccountDeleteCache();Guid? guid=variant=="foreign-guid"?owned.SentinelGuid:variant=="missing-guid"?null:owned.Guid;
        var thumb=variant switch{"wrong-thumb"=>owned.Thumbprint+"-missing","case-thumb"=>owned.Thumbprint.ToUpperInvariant(),"padded-thumb"=>" "+owned.Thumbprint+" ","missing-thumb"=>null,"blank-thumb"=>"",_=>owned.Thumbprint};
        using var response=await AccountDeleteRequest(owned,before,guid,thumb);await AccountDeleteOk(response);AccountDeleteEqual(AccountDeleteSql(),before);AccountDeleteCacheEqual(AccountDeleteCache(),cache);
    }
    [TestCase("not-a-guid"),TestCase(""),Category("AuthAccountDeleteHttp")]
    public async Task InvalidGuidBindingNeverEntersDeletion(string value)
    {
        var owned=AccountDeleteSeed();var before=AccountDeleteSql();var cache=AccountDeleteCache();using var response=await AccountDeleteRequest(owned,before,owned.Guid,owned.Thumbprint,invalidGuid:value);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
        var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();Assert.That(body["traceId"]!.GetValue<string>(),Is.Not.Empty);body.Remove("traceId");
        var message=value.Length==0?"The value '' is invalid.":$"The value '{value}' is not valid.";
        AccountDeleteEqual(body,new JsonObject{["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.1",["title"]="One or more validation errors occurred.",["status"]=400,["errors"]=new JsonObject{["accountGuid"]=new JsonArray(message)}});
        AccountDeleteEqual(AccountDeleteSql(),before);AccountDeleteCacheEqual(AccountDeleteCache(),cache);
    }
    [TestCase("{"),TestCase("{\"accountGuid\":\"00000000-0000-0000-0000-000000000000\",\"thumbprint\":\"forged\"}"),Category("AuthAccountDeleteHttp")]
    public async Task BodyCannotReplaceQueryGate(string body)
    {
        var owned=AccountDeleteSeed();var before=AccountDeleteSql();var cache=AccountDeleteCache();using var response=await AccountDeleteRequest(owned,before,owned.Guid,owned.Thumbprint,body:body);await AccountDeleteOk(response);AccountDeleteEqual(AccountDeleteSql(),AccountDeletedState(before,owned));AccountDeleteCacheEqual(AccountDeleteCache(),cache);
    }
}
