// Shared real-HTTP contract; frozen .NET reference and identical Rust pair evidence are recorded in tasks/rust-backend.md.
using System.Net;
using System.Security.Cryptography;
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
    private sealed record UnlinkOwned(long User,long Device,long? Link,long? Replacement,string Token,string Key);
    private readonly Dictionary<string,UnlinkOwned> unlinkOwned=new(StringComparer.Ordinal);
    private readonly HashSet<string> unlinkAbsent=new(StringComparer.Ordinal);
    private static void UnlinkPermission()
    {if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only")Assert.Ignore("Fresh fixture-owned unlink consumption scope required");}
    private static string UnlinkHash(string token)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static string UnlinkKey(string token)=>typeof(DeviceUnlinkGrant).FullName+"."+UnlinkHash(token);
    private Dictionary<string,string> UnlinkCache()
    {
        using var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]));
        var keys=raw.GetAllKeys().OrderBy(x=>x,StringComparer.Ordinal).ToArray();if(keys.Length==0)return new();var values=raw.MGet(keys);
        Assert.That(values.Length,Is.EqualTo(keys.Length));return keys.Select((key,i)=>new KeyValuePair<string,string>(key,values[i]==null?null!:Encoding.UTF8.GetString(values[i]))).ToDictionary();
    }
    private JsonObject UnlinkSql()
    {
        using var db=new NpgsqlConnection(connection);db.Open();var tables=new List<string>();
        using(var command=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
        using(var reader=command.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
        var result=new JsonObject();foreach(var table in tables){var quoted="\""+table.Replace("\"","\"\"")+"\"";
            using var command=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM public."+quoted+" t",db);
            result[table]=JsonNode.Parse((string)command.ExecuteScalar()!);
        }return result;
    }
    private static JsonObject UnlinkRow(JsonObject state,string table,long id)=>state[table]!.AsArray().Single(x=>x!["Id"]!.GetValue<long>()==id)!.AsObject();
    private static void UnlinkEqual(JsonNode actual,JsonNode expected)=>Assert.That(JsonNode.DeepEquals(actual,expected),Is.True,"Unexpected full SQL state delta");
    private static void UnlinkCacheEqual(Dictionary<string,string> actual,Dictionary<string,string> expected)=>Assert.That(actual.OrderBy(x=>x.Key,StringComparer.Ordinal),Is.EqualTo(expected.OrderBy(x=>x.Key,StringComparer.Ordinal)));
    private UnlinkOwned UnlinkSeed(string variant="secondary")
    {
        UnlinkPermission();using var db=Database();var unique=run+":unlink:"+Guid.NewGuid().ToString("N");
        var user=new UserDb{Guid=Guid.NewGuid(),EmailHash=unique};var sentinel=new UserDb{Guid=Guid.NewGuid(),EmailHash=unique+":sentinel"};
        var devices=Enumerable.Range(0,3).Select(i=>new DeviceDb{DeviceId=unique+":"+i,Platform="contract",NotificationToken=unique+":push:"+i}).ToArray();
        db.Users.AddRange(user,sentinel);db.Devices.AddRange(devices);db.SaveChanges();
        var link=new UserDeviceDb{UserId=user.Id,DeviceId=devices[0].Id};
        if(variant!="legacy-primary")db.UserDevices.Add(link);
        db.UserDevices.Add(new UserDeviceDb{UserId=sentinel.Id,DeviceId=devices[0].Id}); // shared physical device must remain
        var replacements=new List<UserDeviceDb>();
        if(variant is "secondary" or "primary-many")foreach(var device in devices.Skip(1)){var row=new UserDeviceDb{UserId=user.Id,DeviceId=device.Id};db.UserDevices.Add(row);replacements.Add(row);}
        user.DeviceId=variant=="secondary"?devices[1].Id:devices[0].Id;sentinel.DeviceId=devices[0].Id;db.SaveChanges();
        // Explicit distinct creation dates avoid depending on insert clock precision or tie ordering.
        for(var i=0;i<replacements.Count;i++){replacements[i].CreationTime=Instant.FromUtc(2020+i,1,1,0,0);db.Entry(replacements[i]).Property(x=>x.CreationTime).IsModified=true;}db.SaveChanges();
        var service=new DeviceUnlinkService(redis,new UserRepository(db),settings);var before=UnlinkCache();
        var token=service.Issue(user.Id,devices[0].Id,variant=="legacy-primary"?null:link.Id);var key=UnlinkKey(token);
        Assert.That(before.ContainsKey(key),Is.False);var after=UnlinkCache();Assert.That(after.Remove(key),Is.True);UnlinkCacheEqual(after,before);
        using(var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]))) {
            using var outer=JsonDocument.Parse(raw.GetValue(key));Assert.That(outer.RootElement.ValueKind,Is.EqualTo(JsonValueKind.String));
            using var inner=JsonDocument.Parse(outer.RootElement.GetString()!);Assert.That(inner.RootElement.ValueKind,Is.EqualTo(JsonValueKind.Object));
            Assert.That(long.Parse(raw.Custom("PTTL",key).Text),Is.GreaterThan(0));
        }
        var grant=redis.Get<DeviceUnlinkGrant>(UnlinkHash(token));Assert.That(grant.UserId,Is.EqualTo(user.Id));Assert.That(grant.DeviceId,Is.EqualTo(devices[0].Id));
        Assert.That(grant.UserDeviceId,Is.EqualTo(variant=="legacy-primary"?null:(long?)link.Id));Assert.That(grant.ExpiresAt,Is.GreaterThan(DateTimeOffset.UtcNow));
        var owned=new UnlinkOwned(user.Id,devices[0].Id,variant=="legacy-primary"?null:link.Id,variant=="secondary"?devices[1].Id:variant=="primary-many"?devices[2].Id:null,token,key);unlinkOwned.Add(token,owned);
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"unlink-owned-"+Guid.NewGuid().ToString("N")+".json");
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,new{run,owned.User,owned.Device,owned.Link,owned.Key,sentinelUser=sentinel.Id,sentinelDevices=devices.Select(x=>x.Id)});
        TestContext.AddTestAttachment(path,"Owned unlink IDs and hashed grant key; bearer grant omitted");return owned;
    }
    private async Task<HttpResponseMessage> UnlinkRequest(string? token, Task? sendGate=null, Action? prepared=null)
    {
        UnlinkPermission();
        if(token!=null&&token.Length==64&&token.All(Uri.IsHexDigit)) {
            Assert.That(unlinkOwned.ContainsKey(token)||unlinkAbsent.Contains(token),Is.True,"Unknown valid-shaped token must never be submitted");
            using var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]));
            if(unlinkAbsent.Contains(token))Assert.That(raw.GetValue(UnlinkKey(token)),Is.Null);
            else {
                var owned=unlinkOwned[token];var grant=redis.Get<DeviceUnlinkGrant>(UnlinkHash(token));
                if(grant!=null){Assert.That(grant.UserId,Is.EqualTo(owned.User));Assert.That(grant.DeviceId,Is.EqualTo(owned.Device));Assert.That(grant.UserDeviceId,Is.EqualTo(owned.Link));}
                using var db=Database();Assert.That(db.Users.Any(x=>x.Id==owned.User),Is.True);Assert.That(db.Devices.Any(x=>x.Id==owned.Device),Is.True);
                if(owned.Link.HasValue){var link=db.UserDevices.AsNoTracking().SingleOrDefault(x=>x.Id==owned.Link);if(link!=null){Assert.That(link.UserId,Is.EqualTo(owned.User));Assert.That(link.DeviceId,Is.EqualTo(owned.Device));}}
            }
        }
        using var request=new HttpRequestMessage(HttpMethod.Post,"/passiapi/api/Auth/UnlinkDevice"){Content=new StringContent(JsonSerializer.Serialize(new{unlinkToken=token}),Encoding.UTF8,"application/json")};
        prepared?.Invoke();
        if(sendGate!=null)await sendGate;
        return await client.SendAsync(request);
    }
    private static async Task UnlinkInvalid(HttpResponseMessage response)
    {Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("text/plain; charset=utf-8"));Assert.That(await response.Content.ReadAsStringAsync(),Is.EqualTo("Invalid or expired unlink token"));}
    private static async Task UnlinkOk(HttpResponseMessage response)
    {Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.OK));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);}
    [Test,Category("AuthUnlinkDeviceHttp")]
    public async Task ConcurrentOwnedGrantHasExactlyOneConsumerAndOneLinkRemoval()
    {
        var owned=UnlinkSeed("secondary");
        UnlinkSeed("primary-many"); // Independent live grant plus SQL sentinels must survive byte-for-byte.
        var expected=UnlinkSql();var cache=UnlinkCache();
        Assert.That(owned.Link,Is.Not.Null);
        Assert.That(cache.ContainsKey(owned.Key),Is.True);
        expected["UserDevices"]!.AsArray().Remove(UnlinkRow(expected,"UserDevices",owned.Link!.Value));
        Assert.That(cache.Remove(owned.Key),Is.True);
        var gate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared=0;
        // Both independently owned HttpRequestMessage instances pass ownership checks
        // and reach the same release gate before either request can be sent.
        var first=UnlinkRequest(owned.Token,gate.Task,()=>Interlocked.Increment(ref prepared));
        var second=UnlinkRequest(owned.Token,gate.Task,()=>Interlocked.Increment(ref prepared));
        try { Assert.That(prepared,Is.EqualTo(2)); }
        finally { gate.TrySetResult(true); }
        var responses=await Task.WhenAll(first,second);
        try {
            Assert.That(responses.Select(x=>x.StatusCode),Is.EquivalentTo(new[]{HttpStatusCode.OK,HttpStatusCode.BadRequest}));
            await UnlinkOk(responses.Single(x=>x.StatusCode==HttpStatusCode.OK));
            await UnlinkInvalid(responses.Single(x=>x.StatusCode==HttpStatusCode.BadRequest));
        } finally {foreach(var response in responses)response.Dispose();}
        var actual=UnlinkSql();
        foreach(var table in expected.Select(x=>x.Key).ToArray())expected[table]=new JsonArray(expected[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());
        foreach(var table in actual.Select(x=>x.Key).ToArray())actual[table]=new JsonArray(actual[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());
        // Exact single delta: only this user/device link disappears. User audit fields,
        // shared physical device, other links/tables and every other raw Redis value stay.
        UnlinkEqual(actual,expected);UnlinkCacheEqual(UnlinkCache(),cache);
        using var replay=await UnlinkRequest(owned.Token);await UnlinkInvalid(replay);
        var replayState=UnlinkSql();
        foreach(var table in replayState.Select(x=>x.Key).ToArray())replayState[table]=new JsonArray(replayState[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());
        UnlinkEqual(replayState,expected);UnlinkCacheEqual(UnlinkCache(),cache);
    }
    [TestCase("secondary"),TestCase("primary-single"),TestCase("primary-many"),TestCase("legacy-primary"),Category("AuthUnlinkDeviceHttp")]
    public async Task OwnedUnlinkPreservesDeviceAndSentinelsAndRejectsReplay(string variant)
    {
        var owned=UnlinkSeed(variant);var expected=UnlinkSql();var cache=UnlinkCache();var before=DateTimeOffset.UtcNow;
        using(var response=await UnlinkRequest(owned.Token))await UnlinkOk(response);
        if(owned.Link.HasValue)expected["UserDevices"]!.AsArray().Remove(UnlinkRow(expected,"UserDevices",owned.Link.Value));
        var actual=UnlinkSql();if(variant!="secondary"){
            var prior=UnlinkRow(expected,"Users",owned.User);var current=UnlinkRow(actual,"Users",owned.User);
            Assert.That(current["DeviceId"]?.GetValue<long>(),Is.EqualTo(owned.Replacement));Assert.That(current["ModifiedById"],Is.Null);
            var modified=DateTimeOffset.Parse(current["ModifiedTime"]!.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture);
            Assert.That(modified,Is.InRange(before.AddTicks(-10),DateTimeOffset.UtcNow));
            prior["DeviceId"]=owned.Replacement;prior["ModifiedTime"]=current["ModifiedTime"]!.DeepClone();prior["ModifiedById"]=null;
        }
        // SQL aggregation ordering is textual; reorder changed user rows before exact comparison.
        foreach(var table in expected.Select(x=>x.Key).ToArray())expected[table]=new JsonArray(expected[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());
        foreach(var table in actual.Select(x=>x.Key).ToArray())actual[table]=new JsonArray(actual[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());
        UnlinkEqual(actual,expected);cache.Remove(owned.Key);UnlinkCacheEqual(UnlinkCache(),cache);
        using var replay=await UnlinkRequest(owned.Token);await UnlinkInvalid(replay);UnlinkCacheEqual(UnlinkCache(),cache);
        var replayState=UnlinkSql();foreach(var table in replayState.Select(x=>x.Key).ToArray())replayState[table]=new JsonArray(replayState[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());UnlinkEqual(replayState,expected);
    }
    [Test,Category("AuthUnlinkDeviceHttp")]
    public async Task ExpiredOwnedGrantIsConsumedWithoutSqlChange()
    {
        var owned=UnlinkSeed();var grant=redis.Get<DeviceUnlinkGrant>(UnlinkHash(owned.Token));grant.ExpiresAt=DateTimeOffset.UtcNow.AddMinutes(-1);
        redis.Add(UnlinkHash(owned.Token),grant,TimeSpan.FromMinutes(15)); // Rewrite only this freshly issued owned key, preserving real double encoding.
        var sql=UnlinkSql();var cache=UnlinkCache();using var response=await UnlinkRequest(owned.Token);await UnlinkInvalid(response);
        cache.Remove(owned.Key);UnlinkCacheEqual(UnlinkCache(),cache);UnlinkEqual(UnlinkSql(),sql);
    }
    [TestCase(null),TestCase(""),TestCase(" "),TestCase("short"),TestCase("GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG"),Category("AuthUnlinkDeviceHttp")]
    public async Task MalformedGrantDoesNotConsumeOrMutate(string? token)
    {UnlinkSeed();var sql=UnlinkSql();var cache=UnlinkCache();using var response=await UnlinkRequest(token);
        if(token==null || token.Length!=64) {
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
            var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();Assert.That(body["traceId"]!.GetValue<string>(),Is.Not.Empty);body.Remove("traceId");
            var messages=new JsonArray(); if(string.IsNullOrWhiteSpace(token))messages.Add("The UnlinkToken field is required."); if(token!=null)messages.Add("The field UnlinkToken must be a string with a minimum length of 64 and a maximum length of 64.");
            TestContext.WriteLine("Observed unlink validation: "+body.ToJsonString());
            UnlinkEqual(body,new JsonObject { ["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.1",["title"]="One or more validation errors occurred.",["status"]=400,["errors"]=new JsonObject{["UnlinkToken"]=messages}});
        }else await UnlinkInvalid(response);UnlinkEqual(UnlinkSql(),sql);UnlinkCacheEqual(UnlinkCache(),cache);}
    [Test,Category("AuthUnlinkDeviceHttp")]
    public async Task DifferentCaseHashesDifferentGrantAndPreservesOriginalGrant()
    {
        var owned=UnlinkSeed();
        for(var attempt=0;owned.Token==owned.Token.ToLowerInvariant() && attempt<8;attempt++)owned=UnlinkSeed(); // Retain every extra owned grant/row.
        var lower=owned.Token.ToLowerInvariant();Assert.That(lower,Is.Not.EqualTo(owned.Token));unlinkAbsent.Add(lower);
        var sql=UnlinkSql();var cache=UnlinkCache();using var response=await UnlinkRequest(lower);await UnlinkInvalid(response);UnlinkEqual(UnlinkSql(),sql);UnlinkCacheEqual(UnlinkCache(),cache);
    }
}


