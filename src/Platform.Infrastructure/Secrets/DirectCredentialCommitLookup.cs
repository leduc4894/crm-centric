using Npgsql;
using Platform.Infrastructure.Identity;
using Platform.Infrastructure.Integrations;

namespace Platform.Infrastructure.Secrets;

// A post-COMMIT read only: no retry of the mutation and no provider traffic.
internal static class DirectCredentialCommitLookup
{
    public static async Task<DirectProvisionResult?> ReadAsync(NpgsqlDataSource database,string issuer,string subject,
        Guid tenant,Guid connection,Guid operation,Guid correlation,CancellationToken ct)
    {
        try
        {
            await using var db=await database.OpenConnectionAsync(ct);
            await using var tx=await VerifiedTenantTransaction.BeginAsync(db,issuer,subject,tenant,ct);
            var result=await DirectCredentialStore.PollAsync(db,tx,tenant,connection,operation,issuer,subject,ct);
            if (result.OperationId!=operation) return null;
            return result.Status switch
            {
                "published" => new("published","OK",correlation,operation),
                "reserved" or "retry_required" => new("retry_required","DIRECT_CREDENTIAL_MATERIAL_NOT_CONFIRMED",correlation,operation),
                "revoked" => new("revoked","DIRECT_CREDENTIAL_REVOKED",correlation,operation),
                "failed" => new("failed","DIRECT_CREDENTIAL_UNAVAILABLE",correlation,operation),
                _ => null
            };
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (PostgresException ex) when (ex.SqlState=="42501") { return null; }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException) { return null; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }
}
