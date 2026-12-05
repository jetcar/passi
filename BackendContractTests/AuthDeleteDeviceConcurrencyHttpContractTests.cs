// Shared reference and Rust pair: http-parity-6956bdd901184043907e92f10731e357.
using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class AuthSessionHttpContractTests
{
    [Test,Category("AuthDeleteDeviceConcurrencyHttp")]
    public async Task SameOwnedSecondaryLinkHasOneDeletionAndOneOptimisticConcurrencyFailure()
    {
        // Independent sentinel keeps the physical device referenced. Only this owned link may disappear.
        var f=DeleteDeviceSeed("shared-link");Assert.That(f.ChangesPrimary,Is.False);Assert.That(f.RemovesPhysical,Is.False);
        var expected=DeleteDeviceSql();var cache=DeleteDeviceCache();var target=f.Link!.Value;
        await using var blocker=new NpgsqlConnection(connection);await blocker.OpenAsync();
        await using var observer=new NpgsqlConnection(connection);await observer.OpenAsync();
        var blockerPid=blocker.ProcessID;
        await using var tx=await blocker.BeginTransactionAsync();var released=false;
        Task<HttpResponseMessage>? first=null,second=null;
        try
        {
            await using(var lockRow=new NpgsqlCommand("SELECT \"Id\" FROM \"UserDevices\" WHERE \"Id\"=@id AND \"UserId\"=@user AND \"DeviceId\"=@device FOR UPDATE",blocker,tx)){
                lockRow.CommandTimeout=5;lockRow.Parameters.AddWithValue("id",target);lockRow.Parameters.AddWithValue("user",f.User);lockRow.Parameters.AddWithValue("device",f.Physical);
                Assert.That((long)(await lockRow.ExecuteScalarAsync())!,Is.EqualTo(target));
            }
            // Existing helper verifies the manifest, physical text lookup and live owned link
            // immediately before EACH HTTP send. Plain SELECT guards do not wait on this row lock.
            first=DeleteDeviceRequest(f,DeleteDeviceBody(f));second=DeleteDeviceRequest(f,DeleteDeviceBody(f));
            var deadline=DateTime.UtcNow.AddSeconds(8);var observed=false;
            while(DateTime.UtcNow<deadline)
            {
                Assert.That(first.IsCompleted||second.IsCompleted,Is.False,"Both requests must reach the locked DELETE before release");
                // The second DELETE can wait behind the first tuple-lock waiter instead of
                // directly behind our transaction. Follow the actual blocker chain, not time.
                await using var inspect=new NpgsqlCommand("""
                    WITH RECURSIVE blocked(pid) AS (
                      SELECT a.pid FROM pg_stat_activity a
                      WHERE a.datname=current_database() AND a.pid<>pg_backend_pid()
                        AND @blocker=ANY(pg_blocking_pids(a.pid))
                      UNION
                      SELECT a.pid FROM pg_stat_activity a JOIN blocked b
                        ON b.pid=ANY(pg_blocking_pids(a.pid))
                      WHERE a.datname=current_database() AND a.pid<>pg_backend_pid()
                    )
                    SELECT count(*) FROM pg_stat_activity a JOIN blocked b ON b.pid=a.pid
                    WHERE a.wait_event_type='Lock' AND a.state='active'
                      AND a.query ILIKE '%DELETE FROM "UserDevices"%'
                    """,observer);
                inspect.CommandTimeout=3;inspect.Parameters.AddWithValue("blocker",blockerPid);
                var count=(long)(await inspect.ExecuteScalarAsync())!;
                Assert.That(count,Is.LessThanOrEqualTo(2),"Unexpected concurrent activity in isolated database");
                if(count==2){observed=true;break;}await Task.Delay(20);
            }
            Assert.That(observed,Is.True,"Could not prove TWO DELETE statements blocked on the fresh target row; do not substitute a sleep-only concurrency test");
            DeleteDeviceUnchanged(expected,cache);
            await tx.CommitAsync();released=true;
            var responses=await Task.WhenAll(first,second).WaitAsync(TimeSpan.FromSeconds(15));
            try{
                Assert.That(responses.Select(r=>(int)r.StatusCode).OrderBy(x=>x),Is.EqualTo(new[]{200,500}),"Reference-observed EF affected-row concurrency contract");
                var success=responses.Single(r=>r.StatusCode==HttpStatusCode.OK);Assert.That(await success.Content.ReadAsStringAsync(),Is.Empty);Assert.That(success.Content.Headers.ContentType,Is.Null);
                var failure=responses.Single(r=>r.StatusCode==HttpStatusCode.InternalServerError);Assert.That(failure.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
                var body=JsonNode.Parse(await failure.Content.ReadAsStringAsync())!.AsObject();Assert.That(body.Select(x=>x.Key),Is.EquivalentTo(new[]{"Data","Succeeded","errors"}));Assert.That(body["Data"],Is.Null);Assert.That(body["Succeeded"]!.GetValue<bool>(),Is.False);
                Assert.That(body["errors"]!.GetValue<string>(),Is.EqualTo("The database operation was expected to affect 1 row(s), but actually affected 0 row(s); data may have been modified or deleted since entities were loaded. See https://go.microsoft.com/fwlink/?LinkId=527962 for information on understanding and handling optimistic concurrency exceptions."));
                expected["UserDevices"]!.AsArray().Remove(DeleteDeviceRow(expected,"UserDevices",target));DeleteDeviceUnchanged(expected,cache);
            }finally{foreach(var r in responses)r.Dispose();}
        }
        finally
        {
            // Always release the owned lock, including assertion/observation failures.
            // No compensating deletes or fixture-data rollback outside our lock-only transaction.
            if(!released)await tx.RollbackAsync();
            foreach(var pending in new[]{first,second})if(pending!=null){try{using var response=await pending.WaitAsync(TimeSpan.FromSeconds(15));}catch{/* Preserve the original test failure; client lifetime is fixture-owned. */}}
        }
    }
}
