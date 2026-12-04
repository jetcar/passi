// Shared real-HTTP contract; frozen .NET reference and identical Rust pair evidence are recorded in tasks/rust-backend.md.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class AuthSessionHttpContractTests
{
    [Test,Category("SignupDeleteWorkflowHttp")]
    public async Task OwnedDeletionCodeDeliveryThenConfirmationThenReplay()
    {
        var requested=DeleteCodeSeed(oldCount:3);
        requested=await DeleteCodeChanged(requested," \t"+requested.Email+" ");
        // Use the actually delivered code, not a second independently seeded confirmation.
        var receipt=DeleteCodeReceipts().Single(x=>x["email"]!.GetValue<string>()==requested.Email);
        Assert.That(receipt["method"]!.GetValue<string>(),Is.EqualTo("deletion"));Assert.That(receipt["failed"]!.GetValue<bool>(),Is.False);
        var deliveredCode=receipt["code"]!.GetValue<string>();
        using var db=Database();var owner=db.Users.AsNoTracking().Single(x=>x.Id==requested.Id&&x.EmailHash==requested.Email);
        var invitation=db.Invitations.AsNoTracking().Single(x=>x.UserId==requested.Id);
        Assert.That(invitation.Id,Is.EqualTo(requested.Invitations.Single()));Assert.That(receipt["committedInvitationId"]!.GetValue<long>(),Is.EqualTo(invitation.Id));Assert.That(invitation.Code,Is.EqualTo(deliveredCode));
        Assert.That(invitation.Delete,Is.True);Assert.That(invitation.IsConfirmed,Is.False);Assert.That(invitation.TryCount,Is.Zero);
        var sentinel=db.Users.AsNoTracking().Single(x=>x.Id==requested.Sentinel);Assert.That(owner.DeviceId,Is.Not.Null);
        var device=owner.DeviceId!.Value;Assert.That(db.Devices.Any(x=>x.Id==device),Is.True);
        var thumb=db.Certificates.AsNoTracking().Single(x=>x.UserId==owner.Id).Thumbprint;
        var before=AccountDeleteSql();var cache=AccountDeleteCache();var deliveries=DeleteConfirmationDeliverySnapshot();
        var manifest=new JsonObject{["userId"]=owner.Id,["guid"]=owner.Guid,["sharedDeviceId"]=device,["sentinelUserId"]=sentinel.Id};
        foreach(var table in new[]{"Sessions","Certificates","Invitations","UserDevices"})manifest[table]=new JsonArray(before[table]!.AsArray().Where(x=>x!["UserId"]!.GetValue<long>()==owner.Id).Select(x=>x!.DeepClone()).ToArray());
        var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"delete-workflow-owned-"+Guid.NewGuid().ToString("N")+".json");
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,manifest);TestContext.AddTestAttachment(path,"Actual delivered-code workflow owned graph");
        var graph=new AccountDeleteOwned(owner.Id,owner.Guid,sentinel.Id,sentinel.Guid,device,thumb,manifest);
        var confirmation=new DeleteConfirmationOwned(graph,owner.EmailHash,deliveredCode);var expected=AccountDeletedState(before,graph);
        using(var response=await DeleteConfirmationRequest(confirmation,before,owner.EmailHash,deliveredCode))await AccountDeleteOk(response);
        AccountDeleteEqual(AccountDeleteSql(),expected);AccountDeleteCacheEqual(AccountDeleteCache(),cache);Assert.That(DeleteConfirmationDeliverySnapshot(),Is.EqualTo(deliveries));
        using var replay=await DeleteConfirmationRequest(confirmation,expected,owner.EmailHash,deliveredCode);await DeleteConfirmationRejected(replay);
        AccountDeleteEqual(AccountDeleteSql(),expected);AccountDeleteCacheEqual(AccountDeleteCache(),cache);Assert.That(DeleteConfirmationDeliverySnapshot(),Is.EqualTo(deliveries));
    }
}
