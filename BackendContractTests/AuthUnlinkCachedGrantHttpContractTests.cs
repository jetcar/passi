// Shared cached-grant reference/pair: 795a3aeb4d7942db82af5fd0108f9f60 / 23b14ab349d0422f84508a1c8b96990b.
// Reuses the real-store AuthUnlinkDevice helpers and unchanged assertions on both targets.
// Category filter: AuthUnlinkCachedGrantHttp (inherited AuthSessionHttp also applies).
// No new resources or cleanup; only freshly owned keys are rewritten/consumed.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using passi_webapi.DeviceSecurity;

namespace BackendContractTests;

public sealed partial class AuthSessionHttpContractTests
{
    [Test,Category("AuthUnlinkCachedGrantHttp")]
    public async Task OwnedCachedJsonNullIsConsumedAsInvalidGrantWithoutSqlChanges()
    {
        UnlinkPermission();var owned=UnlinkSeed("secondary");UnlinkSeed("primary-many");
        var sql=UnlinkSql();var before=UnlinkCache();
        Assert.That(unlinkOwned[owned.Token],Is.EqualTo(owned));
        var grant=redis.Get<DeviceUnlinkGrant>(UnlinkHash(owned.Token));
        Assert.That(grant.UserId,Is.EqualTo(owned.User));Assert.That(grant.DeviceId,Is.EqualTo(owned.Device));Assert.That(grant.UserDeviceId,Is.EqualTo(owned.Link));

        // Actual RedisService selects the original generic type key prefix, then
        // Newtonsoft serializes null and ServiceStack serializes that string again.
        redis.Add<DeviceUnlinkGrant>(UnlinkHash(owned.Token),null!,TimeSpan.FromMinutes(15));
        VerifyOwnedGrantRewrite(owned,before,JsonValueKind.Null);
        Assert.That(redis.Get<DeviceUnlinkGrant>(UnlinkHash(owned.Token)),Is.Null);
        var expected=UnlinkCache();Assert.That(expected.Remove(owned.Key),Is.True);
        // Existing request helper still verifies manifest ownership and actual
        // user/device/link rows when its typed cached grant is null.
        using(var response=await UnlinkRequest(owned.Token))await UnlinkInvalid(response);
        UnlinkEqual(UnlinkSql(),sql);UnlinkCacheEqual(UnlinkCache(),expected);
        using(var replay=await UnlinkRequest(owned.Token))await UnlinkInvalid(replay);
        UnlinkEqual(UnlinkSql(),sql);UnlinkCacheEqual(UnlinkCache(),expected);
    }

    [Test,Category("AuthUnlinkCachedGrantHttp")]
    public async Task OwnedCaseAlteredGrantPropertiesRetainTypedMeaningAndConsumeOnce()
    {
        UnlinkPermission();var owned=UnlinkSeed("secondary");UnlinkSeed("primary-many");
        var expected=UnlinkSql();var before=UnlinkCache();
        Assert.That(unlinkOwned[owned.Token],Is.EqualTo(owned));
        var grant=redis.Get<DeviceUnlinkGrant>(UnlinkHash(owned.Token));
        Assert.That(grant.UserId,Is.EqualTo(owned.User));Assert.That(grant.DeviceId,Is.EqualTo(owned.Device));Assert.That(grant.UserDeviceId,Is.EqualTo(owned.Link));
        var payload=new Newtonsoft.Json.Linq.JObject {
            ["userId"]=grant.UserId,["DEVICEID"]=grant.DeviceId,
            ["userDeviceId"]=grant.UserDeviceId.HasValue?new Newtonsoft.Json.Linq.JValue(grant.UserDeviceId.Value):Newtonsoft.Json.Linq.JValue.CreateNull(),
            ["expiresAt"]=new Newtonsoft.Json.Linq.JValue(grant.ExpiresAt)
        };
        // RedisService.Add<JObject> would select the wrong type-prefixed key.
        // Use its exact underlying Newtonsoft-string + ServiceStack Set<string>
        // codec at the already-verified owned DeviceUnlinkGrant key instead.
        using(var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"])))
            raw.Set<string>(owned.Key,Newtonsoft.Json.JsonConvert.SerializeObject(payload),TimeSpan.FromMinutes(15));
        VerifyOwnedGrantRewrite(owned,before,JsonValueKind.Object);
        var reloaded=redis.Get<DeviceUnlinkGrant>(UnlinkHash(owned.Token));
        Assert.That(reloaded.UserId,Is.EqualTo(owned.User));Assert.That(reloaded.DeviceId,Is.EqualTo(owned.Device));Assert.That(reloaded.UserDeviceId,Is.EqualTo(owned.Link));
        Assert.That(reloaded.ExpiresAt,Is.EqualTo(grant.ExpiresAt));
        var cache=UnlinkCache();Assert.That(cache.Remove(owned.Key),Is.True);
        using(var response=await UnlinkRequest(owned.Token))await UnlinkOk(response);
        Assert.That(owned.Link,Is.Not.Null);expected["UserDevices"]!.AsArray().Remove(UnlinkRow(expected,"UserDevices",owned.Link!.Value));
        // Secondary target: no primary/audit fields may change, and physical
        // device/shared links/independent grant remain present exactly.
        var actual=UnlinkSql();NormalizeUnlinkCacheCaseRows(expected);NormalizeUnlinkCacheCaseRows(actual);
        UnlinkEqual(actual,expected);UnlinkCacheEqual(UnlinkCache(),cache);
        using(var replay=await UnlinkRequest(owned.Token))await UnlinkInvalid(replay);
        var replayState=UnlinkSql();NormalizeUnlinkCacheCaseRows(replayState);UnlinkEqual(replayState,expected);UnlinkCacheEqual(UnlinkCache(),cache);
    }

    private void VerifyOwnedGrantRewrite(UnlinkOwned owned,Dictionary<string,string> before,JsonValueKind expectedInnerKind)
    {
        var after=UnlinkCache();Assert.That(before.ContainsKey(owned.Key),Is.True);Assert.That(after.ContainsKey(owned.Key),Is.True);
        var priorOthers=new Dictionary<string,string>(before);var afterOthers=new Dictionary<string,string>(after);
        priorOthers.Remove(owned.Key);afterOthers.Remove(owned.Key);UnlinkCacheEqual(afterOthers,priorOthers);
        Assert.That(after[owned.Key],Is.Not.EqualTo(before[owned.Key]));
        using var outer=JsonDocument.Parse(after[owned.Key]);Assert.That(outer.RootElement.ValueKind,Is.EqualTo(JsonValueKind.String));
        using var inner=JsonDocument.Parse(outer.RootElement.GetString()!);Assert.That(inner.RootElement.ValueKind,Is.EqualTo(expectedInnerKind));
        using var raw=new ServiceStack.Redis.RedisClient(settings["redis"],int.Parse(settings["redisPort"]));
        var ttl=long.Parse(raw.Custom("PTTL",owned.Key).Text);Assert.That(ttl,Is.GreaterThan(0).And.LessThanOrEqualTo(900000));
    }
    private static void NormalizeUnlinkCacheCaseRows(JsonObject rows)
    {foreach(var table in rows.Select(x=>x.Key).ToArray())rows[table]=new JsonArray(rows[table]!.AsArray().OrderBy(x=>x!.ToJsonString(),StringComparer.Ordinal).Select(x=>x!.DeepClone()).ToArray());}
}
