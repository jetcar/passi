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

namespace BackendContractTests;
public sealed partial class AuthSessionHttpContractTests
{
    private sealed record DeleteDeviceOwned(long User,Guid Account,string Thumb,string Target,long Physical,long? Link,long? Replacement,bool ChangesPrimary,bool RemovesPhysical,long[] Devices,long Sentinel);
    private readonly Dictionary<string,DeleteDeviceOwned> deleteDeviceOwned=new(StringComparer.Ordinal);
    private readonly HashSet<string> deleteDeviceAbsent=new(StringComparer.Ordinal);
    private static void DeleteDevicePermission()
    {if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only")Assert.Ignore("Fresh fixture-owned device deletion only");}
    private JsonObject DeleteDeviceSql()
    {
        using var db=new NpgsqlConnection(connection);db.Open();var tables=new List<string>();
        using(var command=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))using(var reader=command.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
        var state=new JsonObject();foreach(var table in tables){var quoted="\""+table.Replace("\"","\"\"")+"\"";using var command=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(to_jsonb(t)),'[]'::jsonb)::text FROM public."+quoted+" t",db);state[table]=JsonNode.Parse((string)command.ExecuteScalar()!);}return DeleteDeviceOrdered(state);
    }
    private static JsonObject DeleteDeviceOrdered(JsonObject state)
    {foreach(var table in state.Select(x=>x.Key).ToArray())state[table]=new JsonArray(state[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());return state;}
    private Dictionary<string,string> DeleteDeviceCache()
    {using var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]));var keys=raw.GetAllKeys().OrderBy(x=>x,StringComparer.Ordinal).ToArray();if(keys.Length==0)return new();var values=raw.MGet(keys);Assert.That(values.Length,Is.EqualTo(keys.Length));return keys.Select((k,i)=>new KeyValuePair<string,string>(k,values[i]==null?null!:Encoding.UTF8.GetString(values[i]))).ToDictionary();}
    private void DeleteDeviceUnchanged(JsonObject sql,Dictionary<string,string> cache)
    {Assert.That(JsonNode.DeepEquals(DeleteDeviceSql(),DeleteDeviceOrdered(sql)),Is.True,"Unexpected full SQL delta");Assert.That(DeleteDeviceCache().OrderBy(x=>x.Key,StringComparer.Ordinal),Is.EqualTo(cache.OrderBy(x=>x.Key,StringComparer.Ordinal)),"DeleteDevice must not consume any Redis key");}
    private static JsonObject DeleteDeviceRow(JsonObject state,string table,long id)=>state[table]!.AsArray().Single(x=>x!["Id"]!.GetValue<long>()==id)!.AsObject();
    private DeleteDeviceOwned DeleteDeviceSeed(string variant="secondary")
    {
        DeleteDevicePermission();var prior=DeleteDeviceSql();var priorCache=DeleteDeviceCache();using var db=Database();var prefix=run+":owned-delete-device:"+Guid.NewGuid().ToString("N");
        var user=new UserDb{Guid=Guid.NewGuid(),EmailHash=prefix};var sentinel=new UserDb{Guid=Guid.NewGuid(),EmailHash=prefix+":sentinel"};
        var devices=Enumerable.Range(0,4).Select(i=>new DeviceDb{DeviceId=prefix+":"+i,Platform="synthetic",NotificationToken=prefix+":notification:"+i}).ToArray();
        Assert.That(db.Devices.Any(x=>devices.Select(d=>d.DeviceId).Contains(x.DeviceId)),Is.False);
        db.Users.AddRange(user,sentinel);db.Devices.AddRange(devices);db.SaveChanges();
        var primary=variant is "primary-many" or "last-link" or "legacy-primary";
        user.DeviceId=primary?devices[0].Id:devices[1].Id;sentinel.DeviceId=variant=="shared-primary"?devices[0].Id:devices[3].Id;
        var target=new UserDeviceDb{UserId=user.Id,DeviceId=devices[0].Id};if(variant!="legacy-primary")db.UserDevices.Add(target);
        var alternatives=new List<UserDeviceDb>();
        if(variant!="last-link" && variant!="legacy-primary")foreach(var device in devices.Skip(1).Take(2)){var link=new UserDeviceDb{UserId=user.Id,DeviceId=device.Id};db.UserDevices.Add(link);alternatives.Add(link);}
        db.UserDevices.Add(new UserDeviceDb{UserId=sentinel.Id,DeviceId=devices[3].Id});
        if(variant=="shared-link")db.UserDevices.Add(new UserDeviceDb{UserId=sentinel.Id,DeviceId=devices[0].Id});
        var thumb=prefix+":thumb";db.Certificates.Add(new CertificateDb{User=user,Thumbprint=thumb,PublicCert="not-parsed",PrivateCert="synthetic"});
        db.Certificates.Add(new CertificateDb{User=sentinel,Thumbprint=prefix+":foreign-thumb",PublicCert="not-parsed",PrivateCert="synthetic"});db.SaveChanges();
        for(var i=0;i<alternatives.Count;i++){alternatives[i].CreationTime=Instant.FromUtc(2020+i,1,1,0,0);db.Entry(alternatives[i]).Property(x=>x.CreationTime).IsModified=true;}db.SaveChanges();
        var owned=new DeleteDeviceOwned(user.Id,user.Guid,thumb,devices[0].DeviceId,devices[0].Id,variant=="legacy-primary"?null:target.Id,
            variant=="primary-many"?devices[2].Id:variant=="last-link"?null:user.DeviceId,primary,variant is not "shared-link" and not "shared-primary",devices.Select(x=>x.Id).ToArray(),sentinel.Id);
        deleteDeviceOwned.Add(owned.Target,owned);
        var after=DeleteDeviceSql();foreach(var table in prior)foreach(var row in table.Value!.AsArray())Assert.That(after[table.Key]!.AsArray().Any(x=>JsonNode.DeepEquals(x,row)),Is.True,"Seeding must preserve all existing rows");
        Assert.That(DeleteDeviceCache().OrderBy(x=>x.Key),Is.EqualTo(priorCache.OrderBy(x=>x.Key)));
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"delete-device-owned-"+Guid.NewGuid().ToString("N")+".json");
        using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(output,new{run,owned.User,owned.Account,owned.Target,owned.Physical,owned.Link,owned.Devices,owned.Sentinel});
        TestContext.AddTestAttachment(path,"Only fresh physical device IDs and links may be deleted");return owned;
    }
    private string DeleteDeviceMissing()
    {var value=run+":absent-device:"+Guid.NewGuid().ToString("N");using var db=Database();Assert.That(db.Devices.Any(x=>x.DeviceId==value),Is.False);deleteDeviceAbsent.Add(value);return value;}
    private static string DeleteDeviceBody(DeleteDeviceOwned f,string? target=null,string? current="synthetic-current-not-target",Guid? account=null,string? thumb=null)=>JsonSerializer.Serialize(new{accountGuid=account??f.Account,thumbprint=thumb??f.Thumb,deviceId=target??f.Target,currentDeviceId=current});
    private async Task<HttpResponseMessage> DeleteDeviceRequest(DeleteDeviceOwned f,string json)
    {
        DeleteDevicePermission();Assert.That(deleteDeviceOwned.TryGetValue(f.Target,out var registered)&&registered==f,Is.True);
        using(var db=Database()){
            Assert.That(db.Users.Any(x=>x.Id==f.User&&x.Guid==f.Account),Is.True);
            // Textual lookup can match multiple physical rows: EVERY matching row
            // must belong to this fresh manifest, even on a replay/error request.
            Assert.That(db.Devices.Where(x=>x.DeviceId==f.Target).Select(x=>x.Id).ToArray().All(f.Devices.Contains),Is.True);
            if(f.Link.HasValue){var link=db.UserDevices.AsNoTracking().SingleOrDefault(x=>x.Id==f.Link.Value);if(link!=null){Assert.That(link.UserId,Is.EqualTo(f.User));Assert.That(link.DeviceId,Is.EqualTo(f.Physical));}}
            using var body=JsonDocument.Parse(json);
            if(body.RootElement.ValueKind==JsonValueKind.Object&&body.RootElement.TryGetProperty("deviceId",out var id)&&id.ValueKind==JsonValueKind.String){var text=id.GetString()!;
                Assert.That(text==f.Target||deleteDeviceAbsent.Contains(text),Is.True,"Outgoing target is not registered owned or verified absent");
                if(deleteDeviceAbsent.Contains(text))Assert.That(db.Devices.Any(x=>x.DeviceId==text),Is.False);
            }
        }
        using var request=new HttpRequestMessage(HttpMethod.Post,"/passiapi/api/Auth/DeleteDevice"){Content=new StringContent(json,Encoding.UTF8,"application/json")};
        request.Headers.Add("X-Correlation-Id","delete-device-contract");var response=await client.SendAsync(request);PublicHttpContractTests.AssertCorrelation(response,"echo","delete-device-contract");return response;
    }
    private static async Task DeleteDeviceError(HttpResponseMessage response,string message)
    {Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()),new JsonObject{["Data"]=null,["Succeeded"]=false,["errors"]=message}),Is.True);}
    [TestCase("secondary"),TestCase("shared-link"),TestCase("shared-primary"),TestCase("primary-many"),TestCase("last-link"),Category("AuthDeleteDeviceHttp")]
    public async Task DeleteFreshOwnedDeviceOnlyWhenNoReferencesRemain(string variant)
    {
        var f=DeleteDeviceSeed(variant);var expected=DeleteDeviceSql();var cache=DeleteDeviceCache();var before=DateTimeOffset.UtcNow;
        using(var response=await DeleteDeviceRequest(f,DeleteDeviceBody(f))){Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);}
        expected["UserDevices"]!.AsArray().Remove(DeleteDeviceRow(expected,"UserDevices",f.Link!.Value));
        if(f.RemovesPhysical)expected["Devices"]!.AsArray().Remove(DeleteDeviceRow(expected,"Devices",f.Physical));
        if(f.ChangesPrimary){var actual=DeleteDeviceRow(DeleteDeviceSql(),"Users",f.User);var row=DeleteDeviceRow(expected,"Users",f.User);
            Assert.That(actual["DeviceId"]?.GetValue<long>(),Is.EqualTo(f.Replacement));Assert.That(actual["ModifiedById"],Is.Null);
            Assert.That(DateTimeOffset.Parse(actual["ModifiedTime"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture),Is.InRange(before.AddTicks(-10),DateTimeOffset.UtcNow));
            row["DeviceId"]=f.Replacement;row["ModifiedTime"]=actual["ModifiedTime"]!.DeepClone();row["ModifiedById"]=null;
        }
        DeleteDeviceUnchanged(expected,cache);
        using var replay=await DeleteDeviceRequest(f,DeleteDeviceBody(f));await DeleteDeviceError(replay,"Device not found");DeleteDeviceUnchanged(expected,cache);
    }
    [TestCase("legacy-primary"),TestCase("unknown-account"),TestCase("foreign-thumb"),TestCase("unknown-thumb"),TestCase("unknown-device"),TestCase("case-device"),TestCase("padded-device"),Category("AuthDeleteDeviceHttp")]
    public async Task DeleteDeviceRejectsUnownedLookupWithoutAnyMutation(string variant)
    {
        var f=DeleteDeviceSeed(variant=="legacy-primary"?variant:"secondary");var target=f.Target;
        if(variant=="unknown-device")target=DeleteDeviceMissing();
        if(variant is "case-device" or "padded-device"){target=variant=="case-device"?f.Target.ToUpperInvariant():" "+f.Target;using var db=Database();Assert.That(db.Devices.Any(x=>x.DeviceId==target),Is.False);deleteDeviceAbsent.Add(target);}
        string thumb=f.Thumb;if(variant=="foreign-thumb"){using var db=Database();thumb=db.Certificates.Single(x=>x.UserId==f.Sentinel).Thumbprint;}if(variant=="unknown-thumb")thumb="absent-"+Guid.NewGuid().ToString("N");
        var account=f.Account;if(variant=="unknown-account"){account=Guid.NewGuid();using var db=Database();Assert.That(db.Users.Any(x=>x.Guid==account),Is.False);}
        var expected=DeleteDeviceSql();var cache=DeleteDeviceCache();using var response=await DeleteDeviceRequest(f,DeleteDeviceBody(f,target,account:account,thumb:thumb));
        await DeleteDeviceError(response,variant is "unknown-account" or "foreign-thumb" or "unknown-thumb"?"Account not found":"Device not found");DeleteDeviceUnchanged(expected,cache);
    }
    [TestCase(false),TestCase(true),Category("AuthDeleteDeviceHttp")]
    public async Task CurrentDeviceRejectionPrecedesAccountLookup(bool unknownAccount)
    {
        var f=DeleteDeviceSeed();var account=unknownAccount?Guid.NewGuid():f.Account;if(unknownAccount){using var db=Database();Assert.That(db.Users.Any(x=>x.Guid==account),Is.False);}
        var sql=DeleteDeviceSql();var cache=DeleteDeviceCache();using var response=await DeleteDeviceRequest(f,DeleteDeviceBody(f,current:f.Target,account:account,thumb:unknownAccount?"wrong":f.Thumb));
        await DeleteDeviceError(response,"Current device cannot be removed");DeleteDeviceUnchanged(sql,cache);
    }
    [TestCase("null",""),TestCase("[]","$"),TestCase("{\"accountGuid\":null}","$.accountGuid"),TestCase("{\"accountGuid\":42}","$.accountGuid"),TestCase("{\"deviceId\":false}","$.deviceId"),TestCase("{\"currentDeviceId\":[]}","$.currentDeviceId"),Category("AuthDeleteDeviceHttp")]
    public async Task DeleteDeviceDtoValidationNeverDeletes(string json,string key)
    {
        var f=DeleteDeviceSeed();var sql=DeleteDeviceSql();var cache=DeleteDeviceCache();using var response=await DeleteDeviceRequest(f,json);
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));AssertSyncProblem(await response.Content.ReadAsStringAsync(),400,key);DeleteDeviceUnchanged(sql,cache);
    }
}
