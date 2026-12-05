using Npgsql;
using Platform.Infrastructure.Identity;
using Platform.Infrastructure.Integrations;

namespace Platform.Infrastructure.Secrets;

public sealed class DirectCredentialRevocation(NpgsqlDataSource database)
{
    public async Task<DirectProvisionResult> RevokeAsync(string issuer, string subject, Guid tenant, Guid connection,
        string slot, Guid request, long expectedVersion, CancellationToken ct)
    {
        var correlation=Guid.NewGuid();
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject) || tenant==Guid.Empty || connection==Guid.Empty ||
            request==Guid.Empty || expectedVersion<1 || slot is not ("inbound-hmac" or "outbound-api-key"))
            return new("failed","DIRECT_CREDENTIAL_INVALID",correlation);
        var commitPending=false;
        var operation=Guid.Empty;
        try
        {
            await using var db=await database.OpenConnectionAsync(ct);
            await using var tx=await VerifiedTenantTransaction.BeginAsync(db,issuer,subject,tenant,ct);
            var result=await DirectCredentialStore.RevokeAsync(db,tx,tenant,connection,slot,request,expectedVersion,issuer,subject,correlation.ToString(),ct);
            if (result.OperationId is null)
                return new(result.Status,result.Status switch { "stale"=>"VERSION_CONFLICT", "conflict"=>"DIRECT_CREDENTIAL_CONFLICT", "not_found"=>"DIRECT_CREDENTIAL_NOT_FOUND", _=>"DIRECT_CREDENTIAL_UNAVAILABLE" },correlation);
            operation=result.OperationId.Value;
            commitPending=true;
            await tx.CommitAsync(CancellationToken.None);
            return new(result.Status,"DIRECT_CREDENTIAL_REVOKED",correlation,result.OperationId);
        }
        catch (UnauthorizedAccessException) { return new("failed","DIRECT_CREDENTIAL_FORBIDDEN",correlation); }
        catch (PostgresException ex) when (ex.SqlState=="42501") { return new("failed","DIRECT_CREDENTIAL_FORBIDDEN",correlation); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            if (commitPending && operation!=Guid.Empty)
            {
                var observed=await DirectCredentialCommitLookup.ReadAsync(database,issuer,subject,tenant,connection,operation,correlation,ct);
                return observed?.State=="revoked" ? observed : new("unknown","DIRECT_CREDENTIAL_COMMIT_UNKNOWN",correlation);
            }
            return new("retry_required","DIRECT_CREDENTIAL_UNAVAILABLE",correlation);
        }
    }
}
