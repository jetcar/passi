// Shared destructive contract: only freshly manifest-owned registered client rows may be removed.
// Initial wire expectations are source-derived pending the first real .NET reference run.
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using OpenIDC.Models;

namespace BackendContractTests;

public sealed partial class OidcClientsHttpContractTests
{
    private readonly Dictionary<string, RegisteredClient> deleteOwned = new(StringComparer.Ordinal);
    private readonly HashSet<string> deleteAbsent = new(StringComparer.Ordinal);
    private static void DeletePermission()
    {
        if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION") != "fixture-owned-only")
            Assert.Ignore("Explicit fresh fixture-owned deletion scope required");
    }
    private RegisteredClient[] DeleteSeed(string owner)
    {
        DeletePermission();var before=JsonSerializer.Deserialize<RegisteredClient[]>(Snapshot())!;
        var rows=Seed(owner); // Existing real EF helper generates fresh UUID and unique client IDs.
        foreach(var row in rows) {
            Assert.That(before.Any(x=>x.Id==row.Id||x.ClientId==row.ClientId),Is.False);
            deleteOwned.Add(row.ClientId,row);
        }
        using var db=Database();var after=db.RegisteredClients.AsNoTracking().ToArray();
        foreach(var row in before)Assert.That(JsonSerializer.Serialize(after.Single(x=>x.Id==row.Id)),Is.EqualTo(JsonSerializer.Serialize(row)));
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"oidc-delete-owned-"+Guid.NewGuid().ToString("N")+".json");
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,rows.Select(x=>new{x.Id,x.ClientId,x.OwnerSubject}));
        TestContext.AddTestAttachment(path,"Owned registered-client deletion IDs; no secret hashes");return rows;
    }
    private string DeleteMissing()
    {
        var id="contract_absent_"+Guid.NewGuid().ToString("N");using var db=Database();
        Assert.That(db.RegisteredClients.Any(x=>x.ClientId==id),Is.False);deleteAbsent.Add(id);return id;
    }
    private async Task<HttpResponseMessage> DeleteClient(string? token,string id,string? body=null,string? type=null,string? accept=null)
    {
        DeletePermission();using(var db=Database()) {
            Assert.That(deleteOwned.ContainsKey(id)||deleteAbsent.Contains(id),Is.True,"DELETE target outside local manifest");
            var row=db.RegisteredClients.AsNoTracking().SingleOrDefault(x=>x.ClientId==id);
            if(deleteAbsent.Contains(id))Assert.That(row,Is.Null,"Previously absent target appeared");
            else if(row!=null) {var own=deleteOwned[id];Assert.That(row.Id,Is.EqualTo(own.Id));Assert.That(row.OwnerSubject,Is.EqualTo(own.OwnerSubject));}
        }
        using var request=new HttpRequestMessage(HttpMethod.Delete,"/openidc/api/clients/"+Uri.EscapeDataString(id));
        if(token!=null)request.Headers.TryAddWithoutValidation("Authorization","Bearer "+token);
        if(accept!=null)request.Headers.TryAddWithoutValidation("Accept",accept);
        if(body!=null){request.Content=new ByteArrayContent(Encoding.UTF8.GetBytes(body));if(type!=null)request.Content.Headers.TryAddWithoutValidation("Content-Type",type);}
        return await client.SendAsync(request);
    }
    private static async Task DeleteNoContent(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.NoContent));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);
        Assert.That(response.Content.Headers.ContentType,Is.Null);Assert.That(response.Headers.Location,Is.Null);
        Assert.That(response.Headers.Contains("Set-Cookie"),Is.False);Assert.That(response.Headers.WwwAuthenticate,Is.Empty);
    }
    [TestCase("web"),TestCase("app"),Category("OidcClientsDeleteHttp")]
    public async Task DeleteOwnedRegistrationOnlyAndReplayIsNotFound(string type)
    {
        var owner=NewOwner();var rows=DeleteSeed(owner);DeleteSeed(NewOwner());var row=rows.Single(x=>x.ClientType==type);
        var before=Snapshot();var expected=SnapshotExcept(row.ClientId);
        using(var response=await DeleteClient(Token(Claims(owner,Caller)),row.ClientId)) {
            if(!CallerAllowed){await AssertForbidden(response);Assert.That(Snapshot(),Is.EqualTo(before));return;}
            await DeleteNoContent(response);Assert.That(Snapshot(),Is.EqualTo(expected));
        }
        using var replay=await DeleteClient(Token(Claims(owner,Caller)),row.ClientId);await AssertUpdateNotFound(replay);Assert.That(Snapshot(),Is.EqualTo(expected));
        using var list=await Request(Token(Claims(owner,Caller)));await AssertRows(list,rows.Where(x=>x.Id!=row.Id).ToArray());Assert.That(Snapshot(),Is.EqualTo(expected));
    }
    [TestCase("foreign"),TestCase("case-owner"),TestCase("missing"),TestCase("case-id"),Category("OidcClientsDeleteHttp")]
    public async Task DeleteNeverRevealsOrChangesForeignOrAbsentClients(string variant)
    {
        var owner=NewOwner();var row=DeleteSeed(owner).First();var id=row.ClientId;
        if(variant=="missing")id=DeleteMissing();
        if(variant=="case-id") {id=id.ToUpperInvariant();using var db=Database();Assert.That(db.RegisteredClients.Any(x=>x.ClientId==id),Is.False);deleteAbsent.Add(id);}
        var subject=variant=="foreign"?NewOwner():variant=="case-owner"?owner.ToUpperInvariant():owner;
        var before=Snapshot();using var response=await DeleteClient(Token(Claims(subject,Caller)),id);
        if(CallerAllowed)await AssertUpdateNotFound(response);else await AssertForbidden(response);Assert.That(Snapshot(),Is.EqualTo(before));
    }
    [TestCase("missing-auth"),TestCase("malformed-auth"),TestCase("untrusted"),TestCase("missing-owner"),TestCase("blank-owner"),Category("OidcClientsDeleteHttp")]
    public async Task DeleteAuthorizationDoesNotWrite(string variant)
    {
        var owner=NewOwner();var row=DeleteSeed(owner).First();var before=Snapshot();
        var token=variant=="missing-auth"?null:variant=="malformed-auth"?"bad":Token(Claims(variant=="missing-owner"?null:variant=="blank-owner"?" \u0085 ":owner,variant=="untrusted"?"untrusted-delete":Caller));
        using var response=await DeleteClient(token,row.ClientId,"{","application/json");
        if(variant is "missing-auth" or "malformed-auth") {
            Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.Unauthorized));Assert.That(await response.Content.ReadAsStringAsync(),Is.Empty);Assert.That(response.Content.Headers.ContentType,Is.Null);
            Assert.That(response.Headers.WwwAuthenticate.Single().ToString(),Is.EqualTo(variant=="missing-auth"?"Bearer":"Bearer error=\"invalid_token\""));
        }else if(variant=="untrusted"||!CallerAllowed)await AssertForbidden(response);else await AssertProblem(response,401);
        Assert.That(Snapshot(),Is.EqualTo(before));
    }
    [TestCase("{","application/json","application/xml"),TestCase("ignored","text/plain","text/json"),TestCase("{}","application/json; charset=unsupported","application/json"),Category("OidcClientsDeleteHttp")]
    public async Task DeleteIgnoresUnboundBodyAndNoContentNegotiation(string body,string type,string accept)
    {
        var owner=NewOwner();var row=DeleteSeed(owner).First();var before=Snapshot();var expected=SnapshotExcept(row.ClientId);
        using var response=await DeleteClient(Token(Claims(owner,Caller)),row.ClientId,body,type,accept);
        if(!CallerAllowed){await AssertForbidden(response);Assert.That(Snapshot(),Is.EqualTo(before));return;}
        await DeleteNoContent(response);Assert.That(Snapshot(),Is.EqualTo(expected));
    }
    [Test,Category("OidcClientsDeleteHttp")]
    public async Task IndependentOwnedDeletesPreserveAllOtherRows()
    {
        var firstOwner=NewOwner();var secondOwner=NewOwner();var first=DeleteSeed(firstOwner).First();var second=DeleteSeed(secondOwner).First();DeleteSeed(NewOwner());
        var before=Snapshot();var expected=SnapshotExcept(first.ClientId,second.ClientId);
        var responses=await Task.WhenAll(DeleteClient(Token(Claims(firstOwner,Caller)),first.ClientId),DeleteClient(Token(Claims(secondOwner,Caller)),second.ClientId));
        foreach(var response in responses)using(response){if(CallerAllowed)await DeleteNoContent(response);else await AssertForbidden(response);}
        Assert.That(Snapshot(),Is.EqualTo(CallerAllowed?expected:before));
    }
}
