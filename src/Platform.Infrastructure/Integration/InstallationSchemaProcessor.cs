using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record LoadedInstallationSchemas(ValidatedManifest Manifest, IReadOnlyList<SchemaSnapshot> Schemas);

// Fetching and validation only. The result is not durable and must be
// reverified under current trust, consent and lease in the final store transaction.
internal static class InstallationSchemaProcessor
{
    internal static async Task<bool> ProcessAsync(NpgsqlConnection connection,SchemaCapabilityClient capability,SafeFetchClient fetch,
        Guid tenant,Guid work,long token,Guid correlation,CancellationToken ct,Action? afterCommit=null)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        ct.ThrowIfCancellationRequested();
        try
        {
            var loaded=await LoadAsync(connection,capability,fetch,tenant,work,token,correlation,ct);
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            if (!await InstallationSchemaSnapshotStore.StoreAsync(connection,transaction,tenant,work,token,loaded,ct))
                throw new InvalidOperationException("INSTALL_GUARD_REJECTED");
            try { await transaction.CommitAsync(ct); afterCommit?.Invoke(); }
            catch (Exception ex) { throw new InvalidOperationException("INSTALL_COMMIT_UNKNOWN",ex); }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var reason=ex switch
            {
                InvalidOperationException { Message:"INSTALL_COMMIT_UNKNOWN" } => "INSTALL_COMMIT_UNKNOWN",
                InvalidOperationException { Message:"INSTALL_GUARD_REJECTED" } => "INSTALL_GUARD_REJECTED",
                _ => BootstrapFailureClassification.Reason(ex)
            };
            throw new BootstrapProcessingException(reason,correlation,ex);
        }
    }

    internal static async Task<LoadedInstallationSchemas> LoadAsync(NpgsqlConnection connection,SchemaCapabilityClient capability,
        SafeFetchClient fetch,Guid tenant,Guid work,long token,Guid correlation,CancellationToken ct)
    {
        ValidatedManifest candidate;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            candidate=await InstallationSchemaCandidateReader.ReadAsync(connection,transaction,tenant,work,token,ct)
                ?? throw new InvalidOperationException("INSTALL_GUARD_REJECTED");
            await transaction.CommitAsync(ct);
        }
        var policy=new FetchPolicy(candidate.BaseUrl,candidate.SchemaReferences.Select(reference => reference.Uri));
        var loader=new SchemaSnapshotLoader(async (uri,_,cancel) =>
        {
            using var permit=await capability.IssueAsync(tenant,work,token,uri.OriginalString,correlation,cancel);
            return await fetch.FetchSchemaAsync(permit,capability,cancel);
        });
        var schemas=await loader.LoadAsync(candidate,policy,ct);
        return new(candidate,schemas);
    }
}
