using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed class BootstrapProcessingException(string reason, Guid correlationId, Exception inner) : Exception(reason, inner)
{
    internal string Reason { get; } = reason;
    internal Guid CorrelationId { get; } = correlationId;
}

internal static class BootstrapFailureLogging
{
    internal static void Write(ILogger logger, BootstrapProcessingException error)
    {
        var reason = error.Reason switch
        {
            "INSTALL_COMMIT_UNKNOWN" or "INSTALL_TRANSACTION_INVALID" or "INSTALL_GUARD_REJECTED" or "INSTALL_SIGNATURE_INVALID" or "INSTALL_LEASE_LOST" or "INSTALL_LEASE_UNAVAILABLE" or
            "INSTALL_MANIFEST_INVALID" or "INSTALL_INTERNAL_ERROR" or "INSTALL_FETCH_TIMEOUT" or "INSTALL_FETCH_TRANSPORT" or "INSTALL_FAILURE_NOT_RECORDED" or "INSTALL_FAILURE_STORE_UNAVAILABLE" => error.Reason,
            "INSTALL_WORKER_ROLE_UNSAFE" or "INSTALL_WORKER_UNAVAILABLE" or "INSTALL_WORKER_CONFIGURATION_INVALID" or "INSTALL_WORKER_ALREADY_STARTED" => error.Reason,
            _ => "INSTALL_BOOTSTRAP_FAILED"
        };
        logger.LogWarning("Bootstrap failure {Reason} {CorrelationId}", reason, error.CorrelationId);
    }
}

internal static class BootstrapFailureClassification
{
    internal static string Reason(Exception error) => error switch
    {
        InvalidOperationException { Message: "INSTALL_PERMIT_ISSUE_UNKNOWN" or "INSTALL_PERMIT_COMMIT_UNKNOWN" } => "INSTALL_COMMIT_UNKNOWN",
        ManifestFetchException { Reason: FetchFailure.Timeout } => "INSTALL_FETCH_TIMEOUT",
        ManifestFetchException { Reason: FetchFailure.Transport } => "INSTALL_FETCH_TRANSPORT",
        ManifestFetchException { Reason: FetchFailure.HttpStatus, StatusCode: 429 or >= 500 and <= 599 } => "INSTALL_FETCH_TRANSPORT",
        ManifestFetchException => "INSTALL_MANIFEST_INVALID",
        PublisherVerificationException => "INSTALL_SIGNATURE_INVALID",
        ManifestValidationException => "INSTALL_MANIFEST_INVALID",
        _ => "INSTALL_INTERNAL_ERROR"
    };
}

// Internal composition only. No production role or scheduler is configured.
internal static class InstallationBootstrapProcessor
{
    internal static async Task<bool> ProcessAsync(NpgsqlConnection connection, BootstrapCapabilityClient capability,
        SafeFetchClient fetch, Guid tenant, Guid work, long token, string source, Guid correlation, CancellationToken ct,
        Action? afterCommit = null)
    {
        if (correlation == Guid.Empty) correlation = Guid.NewGuid();
        ct.ThrowIfCancellationRequested();
        try { return await ProcessCoreAsync(connection, capability, fetch, tenant, work, token, source, correlation, ct, afterCommit); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                InvalidOperationException { Message: "INSTALL_COMMIT_UNKNOWN" } => "INSTALL_COMMIT_UNKNOWN",
                InvalidOperationException { Message: "INSTALL_GUARD_REJECTED" } => "INSTALL_GUARD_REJECTED",
                _ => BootstrapFailureClassification.Reason(ex)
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
