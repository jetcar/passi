// Shared real-HTTP contract; frozen .NET reference and identical Rust pair evidence are recorded in tasks/rust-backend.md.
// This file adds no helper names used by direct Auth/Delete or request-code fixtures.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Models;
using NodaTime;
using NUnit.Framework;
namespace BackendContractTests;
public sealed partial class AuthSessionHttpContractTests
{
    private sealed record DeleteConfirmationOwned(AccountDeleteOwned Graph,string Username,string Code);
    private DeleteConfirmationOwned DeleteConfirmationSeed(string variant)
    {
        var graph=AccountDeleteSeed();using var db=Database();var user=db.Users.Single(x=>x.Id==graph.Id);
        var invitation=db.Invitations.Single(x=>x.UserId==graph.Id&&x.Code=="first");invitation.Code="Code-a42";
        invitation.TryCount=variant=="nine"?9:variant=="ten"?10:variant=="negative"?-1:variant=="null-tries"?null:0;
        invitation.IsConfirmed=variant=="confirmed";invitation.Delete=variant=="delete-false"?false:variant=="delete-null"?null:true;
        if(variant=="old")invitation.CreationTime=Instant.FromUtc(2000,1,1,0,0);
        db.SaveChanges();var state=AccountDeleteSql();var manifest=graph.Manifest.DeepClone().AsObject();
        foreach(var table in new[]{"Sessions","Certificates","Invitations","UserDevices"})manifest[table]=new JsonArray(state[table]!.AsArray().Where(x=>x!["UserId"]!.GetValue<long>()==graph.Id).Select(x=>x!.DeepClone()).ToArray());
        graph=graph with{Manifest=manifest};var path=Path.Combine(TestContext.CurrentContext.WorkDirectory,"delete-confirmation-owned-"+Guid.NewGuid().ToString("N")+".json");
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read))JsonSerializer.Serialize(file,manifest);TestContext.AddTestAttachment(path,"Updated fresh confirmation graph; no unrelated owners");
        return new(graph,user.EmailHash,invitation.Code);
    }
    private static string DeleteConfirmationDeliverySnapshot()=>JsonSerializer.Serialize(Directory.GetFiles(NotificationDirectory(),"*.json",SearchOption.AllDirectories).OrderBy(x=>x,StringComparer.Ordinal).Select(path=>new{path,hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))}));
    private async Task<HttpResponseMessage> DeleteConfirmationRequest(DeleteConfirmationOwned own,JsonObject expected,string? username,string? code)
    {
        AccountDeletePermission();AccountDeleteEqual(AccountDeleteSql(),expected);
        using(var db=Database()){
            var parent=db.Users.AsNoTracking().SingleOrDefault(x=>x.Id==own.Graph.Id);
            Assert.That(db.Users.AsNoTracking().Where(x=>x.Guid==own.Graph.Guid).Select(x=>x.Id).ToArray(),Is.EqualTo(parent==null?Array.Empty<long>():new[]{own.Graph.Id}),"Guid re-lookup may select only the fixture-owned parent");
            var lookedUp=username==null?null:db.Users.AsNoTracking().SingleOrDefault(x=>x.EmailHash==username);
            // Username variants may resolve only to this owned parent, otherwise must be absent.
            if(lookedUp!=null)Assert.That(lookedUp.Id,Is.EqualTo(own.Graph.Id));
            if(parent!=null){Assert.That(parent.Guid,Is.EqualTo(own.Graph.Guid));Assert.That(parent.EmailHash,Is.EqualTo(own.Username));
                foreach(var table in new[]{"Sessions","Certificates","Invitations","UserDevices"})AccountDeleteEqual(new JsonArray(expected[table]!.AsArray().Where(x=>x!["UserId"]!.GetValue<long>()==parent.Id).Select(x=>x!.DeepClone()).ToArray()),own.Graph.Manifest[table]!);
            }
            Assert.That(db.Users.Any(x=>x.Id==own.Graph.SentinelId&&x.Guid==own.Graph.SentinelGuid),Is.True);Assert.That(db.Devices.Any(x=>x.Id==own.Graph.Device),Is.True);
        }
        using var request=new HttpRequestMessage(HttpMethod.Post,"/passiapi/api/SignUp/DeleteConfirmation"){Content=new StringContent(JsonSerializer.Serialize(new{username,code}),Encoding.UTF8,"application/json")};return await client.SendAsync(request);
    }
    private static async Task DeleteConfirmationRejected(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/json"));
        AccountDeleteEqual(JsonNode.Parse(await response.Content.ReadAsStringAsync())!,new JsonObject{["Data"]=null,["Succeeded"]=false,["errors"]="Code not found"});
    }
    [TestCase("normal"),TestCase("nine"),TestCase("negative"),TestCase("old"),TestCase("delete-false"),TestCase("delete-null"),Category("SignupDeleteConfirmationHttp")]
    public async Task MatchingInvitationDeletesOwnedGraphWithoutPurposeOrAgeGate(string variant)
    {
        var own=DeleteConfirmationSeed(variant);var before=AccountDeleteSql();var cache=AccountDeleteCache();var delivery=DeleteConfirmationDeliverySnapshot();var expected=AccountDeletedState(before,own.Graph);
        using(var response=await DeleteConfirmationRequest(own,before,own.Username,own.Code))await AccountDeleteOk(response);
        AccountDeleteEqual(AccountDeleteSql(),expected);AccountDeleteCacheEqual(AccountDeleteCache(),cache);Assert.That(DeleteConfirmationDeliverySnapshot(),Is.EqualTo(delivery));
        using var replay=await DeleteConfirmationRequest(own,expected,own.Username,own.Code);await DeleteConfirmationRejected(replay);
        AccountDeleteEqual(AccountDeleteSql(),expected);AccountDeleteCacheEqual(AccountDeleteCache(),cache);Assert.That(DeleteConfirmationDeliverySnapshot(),Is.EqualTo(delivery));
    }
    [TestCase("wrong-code"),TestCase("case-code"),TestCase("padded-username"),TestCase("confirmed"),TestCase("ten"),TestCase("null-tries"),Category("SignupDeleteConfirmationHttp")]
    public async Task IneligibleConfirmationPreservesAllRowsAndDoesNotIncrementTries(string variant)
    {
        var own=DeleteConfirmationSeed(variant);var before=AccountDeleteSql();var cache=AccountDeleteCache();var delivery=DeleteConfirmationDeliverySnapshot();
        var username=variant=="padded-username"?" "+own.Username+" ":own.Username;var code=variant=="wrong-code"?"not-code":variant=="case-code"?own.Code.ToUpperInvariant():own.Code;
        using var response=await DeleteConfirmationRequest(own,before,username,code);await DeleteConfirmationRejected(response);
        AccountDeleteEqual(AccountDeleteSql(),before);AccountDeleteCacheEqual(AccountDeleteCache(),cache);Assert.That(DeleteConfirmationDeliverySnapshot(),Is.EqualTo(delivery));
    }
    [TestCase("username-null"),TestCase("username-whitespace"),TestCase("code-null"),TestCase("code-whitespace"),Category("SignupDeleteConfirmationHttp")]
    public async Task RequiredConfirmationFieldsRejectBeforeDeletion(string variant)
    {
        var own=DeleteConfirmationSeed("normal");var before=AccountDeleteSql();var cache=AccountDeleteCache();var delivery=DeleteConfirmationDeliverySnapshot();
        var username=variant=="username-null"?null:variant=="username-whitespace"?" \t ":own.Username;var code=variant=="code-null"?null:variant=="code-whitespace"?" \t ":own.Code;
        using var response=await DeleteConfirmationRequest(own,before,username,code);Assert.That(response.StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));Assert.That(response.Content.Headers.ContentType?.ToString(),Is.EqualTo("application/problem+json; charset=utf-8"));
        var body=JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();Assert.That(body["traceId"]!.GetValue<string>(),Is.Not.Empty);body.Remove("traceId");var field=variant.StartsWith("username",StringComparison.Ordinal)?"Username":"Code";
        AccountDeleteEqual(body,new JsonObject{["type"]="https://tools.ietf.org/html/rfc9110#section-15.5.1",["title"]="One or more validation errors occurred.",["status"]=400,["errors"]=new JsonObject{[field]=new JsonArray($"The {field} field is required.")}});
        AccountDeleteEqual(AccountDeleteSql(),before);AccountDeleteCacheEqual(AccountDeleteCache(),cache);Assert.That(DeleteConfirmationDeliverySnapshot(),Is.EqualTo(delivery));
    }
}
