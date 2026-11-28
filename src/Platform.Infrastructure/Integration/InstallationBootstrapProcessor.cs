using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed class BootstrapProcessingException(string reason, Guid correlationId, Exception inner) : Exception(reason, inner)
{
    internal string Reason { get; } = reason;
    internal Guid CorrelationId { get; } = correlationId;
}

// Internal composition only. No production role or scheduler is configured.
internal static class InstallationBootstrapProcessor
{
    internal static async Task<bool> ProcessAsync(NpgsqlConnection connection, BootstrapCapabilityClient capability,
        SafeFetchClient fetch, Guid tenant, Guid work, long token, string source, Guid correlation, CancellationToken ct,
        Action? afterCommit = null)
    {
        try { return await ProcessCoreAsync(connection, capability, fetch, tenant, work, token, source, correlation, ct, afterCommit); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                InvalidOperationException { Message: "INSTALL_COMMIT_UNKNOWN" } => "INSTALL_COMMIT_UNKNOWN",
                InvalidOperationException { Message: "INSTALL_GUARD_REJECTED" } => "INSTALL_GUARD_REJECTED",
                PublisherVerificationException => "INSTALL_PUBLISHER_INVALID",
                ManifestValidationException => "INSTALL_MANIFEST_INVALID",
                ManifestFetchException => "INSTALL_FETCH_FAILED",
                _ => "INSTALL_BOOTSTRAP_FAILED"
            };
            throw new BootstrapProcessingException(reason, correlation, ex);
        }
    }

    private static async Task<bool> ProcessCoreAsync(NpgsqlConnection connection, BootstrapCapabilityClient capability,
        SafeFetchClient fetch, Guid tenant, Guid work, long token, string source, Guid correlation, CancellationToken ct,
        Action? afterCommit)
    {
        if (!ManifestUrlIdentity.TryCanonicalize(source, out var canonical) || canonical != source)
            throw new InvalidDataException("INSTALL_MANIFEST_URL_INVALID");
        using var manifestPermit = await capability.IssueAsync(tenant, work, token, "manifest", source, correlation, ct);
        var manifest = await fetch.FetchBootstrapAsync(SafeFetchClient.ManifestLimit, manifestPermit, capability, ct);
        using var sidecarPermit = await capability.IssueAsync(tenant, work, token, "sidecar", source + ".sig.json", correlation, ct);
        var sidecar = await fetch.FetchBootstrapAsync(SafeFetchClient.SidecarLimit, sidecarPermit, capability, ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var stored = await InstallationSignedManifestStore.StoreAsync(connection, transaction, tenant, work, token, manifest, sidecar, ct);
        if (!stored) throw new InvalidOperationException("INSTALL_GUARD_REJECTED");
        try { await transaction.CommitAsync(ct); afterCommit?.Invoke(); }
        catch (Exception ex) { throw new InvalidOperationException("INSTALL_COMMIT_UNKNOWN", ex); }
        return true;
    }
}
