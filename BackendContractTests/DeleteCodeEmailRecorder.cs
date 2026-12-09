// Shared real-HTTP contract; frozen .NET reference and identical Rust pair evidence are recorded in tasks/rust-backend.md.
// Real UserService and RandomGenerator stay unchanged. No provider/SMTP client is instantiated.
using System.Text.Json;
using Npgsql;
using Services;
namespace BackendContractTests;
internal sealed class DeleteCodeEmailRecorder(string connection,string run,string directory):IEmailSender
{
    internal static bool Enabled(string run)
    {
        var path=Environment.GetEnvironmentVariable("PASSI_CONTRACT_AUTH_DELETION_RESOURCE_RECORD");
        if(string.IsNullOrEmpty(path))return false;
        using var document=JsonDocument.Parse(File.ReadAllText(path));var root=document.RootElement;
        if(root.GetProperty("batch").GetString()!="Account43")return false;
        if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only"
            || Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE")!="AuthSessionHttp"
            || !System.Text.RegularExpressions.Regex.IsMatch(run,"\\A[a-f0-9]{32}\\z")
            || !Path.IsPathFullyQualified(path) || Path.GetFileName(path)!="resources.json"
            || new DirectoryInfo(Path.GetDirectoryName(path)!).Name!="account-resources-"+run
            || root.GetProperty("run").GetString()!=run
            || root.GetProperty("scope").GetString()!="fresh-owned-account-deletion-only"
            || root.GetProperty("recorder").GetString()!="local-deletion-email-only"
            || root.GetProperty("postgresContainer").GetString()!="passi-account-postgres-"+run
            || root.GetProperty("redisContainer").GetString()!="passi-account-redis-"+run
            || root.GetProperty("initialRedisDbSize").GetInt32()!=0
            || root.GetProperty("postgresUrl").GetString()!=Environment.GetEnvironmentVariable("PASSI_CONTRACT_POSTGRES_URL")
            || root.GetProperty("redisUrl").GetString()!=Environment.GetEnvironmentVariable("PASSI_CONTRACT_REDIS_URL"))
            throw new InvalidOperationException("Account deletion recorder capability mismatch");
        return true;
    }
    public Task<string> SendInvitationEmailAsync(string email,string code)=>throw new InvalidOperationException("Invitation delivery outside deletion-code fixture");
    public async Task<string> SendDeletingEmailAsync(string email,string code)
    {
        if(Environment.GetEnvironmentVariable("PASSI_CONTRACT_PHASE")!="AuthSessionHttp" ||
            Environment.GetEnvironmentVariable("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")!="fixture-owned-only" ||
            !email.Contains(run+":delete-code:",StringComparison.Ordinal) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("Deletion recorder requires guarded synthetic recipient/directory");
        // Independent connection proves the invitation is committed before the transport is called.
        await using var db=new NpgsqlConnection(connection);await db.OpenAsync();
        await using var command=new NpgsqlCommand("SELECT i.\"Id\" FROM \"Invitations\" i JOIN \"Users\" u ON u.\"Id\"=i.\"UserId\" WHERE u.\"EmailHash\"=@email AND i.\"Code\"=@code AND i.\"Delete\"=TRUE AND i.\"IsConfirmed\"=FALSE AND i.\"TryCount\"=0",db);
        command.Parameters.AddWithValue("email",email);command.Parameters.AddWithValue("code",code);
        var ids=new List<long>();await using(var reader=await command.ExecuteReaderAsync())while(await reader.ReadAsync())ids.Add(reader.GetInt64(0));
        if(ids.Count!=1)throw new InvalidOperationException("Deletion invitation not uniquely committed before mail attempt");
        Directory.CreateDirectory(directory);var path=Path.Combine(directory,Guid.NewGuid().ToString("N"));var failed=email.StartsWith("contract-delete-fail-",StringComparison.Ordinal);
        await using(var file=new FileStream(path+".tmp",FileMode.CreateNew,FileAccess.Write,FileShare.None))await JsonSerializer.SerializeAsync(file,new{method="deletion",email,code,failed,committedInvitationId=ids[0]});
        File.Move(path+".tmp",path+".json"); // Publish complete retained receipt; no overwrite or file deletion.
        if(failed)throw new InvalidOperationException("Synthetic deletion email failure");
        return "";
    }
}
