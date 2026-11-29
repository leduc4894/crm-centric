using System.Data;
using Npgsql;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

internal sealed record IntegrationAuthorizationDecisionResult(Guid CheckId,long ExpiresAt);
internal sealed class IntegrationAuthorizationDecisionException(Guid correlation) : Exception("INTEGRATION_AUTH_UNAVAILABLE")
{
    internal Guid CorrelationId { get; }=correlation;
}

// Not registered as an endpoint. The caller must authenticate the actual
// mTLS connection, verify current issuer keys/profile and reserve Vault before
// invoking this method. A synthetic certificate record is not authentication.
internal static class IntegrationAuthorizationDecision
{
    internal static async Task<IntegrationAuthorizationDecisionResult?> CommitAsync(NpgsqlConnection connection,ResolvedIntegrationReceiver candidate,
        IntegrationReceiverCertificateEvidence peer,AuthorizationGateInput input,VerifiedIntegrationActionToken token,VaultReplayTimeEvidence replay,
        IntegrationIntrospectionEvidence introspection,Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        try
        {
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            var reservation=await IntegrationAuthorizationReservation.ReserveForActiveInstallationAsync(connection,transaction,candidate,peer,input,token,replay,introspection,correlation,ct);
            if (reservation is null || !Fresh(token,peer,replay,introspection,DateTimeOffset.UtcNow))
            { await transaction.RollbackAsync(ct); return null; }
            var expiresAt=Math.Min(Math.Min(reservation.DecisionExpiresAt.ToUnixTimeSeconds(),token.ExpiresAt.ToUnixTimeSeconds()),
                Math.Min(peer.ExpiresAt.ToUnixTimeSeconds(),replay.ServerTime.ToUnixTimeSeconds()+3));
            if (expiresAt<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()) { await transaction.RollbackAsync(ct); return null; }
            await transaction.CommitAsync(ct);
            var now=DateTimeOffset.UtcNow;
            if (expiresAt<=now.ToUnixTimeSeconds() || !Fresh(token,peer,replay,introspection,now)) return null;
            return new(input.CheckId,expiresAt);
        }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException)
        { throw new IntegrationAuthorizationDecisionException(correlation); }
    }

    private static bool Fresh(VerifiedIntegrationActionToken token,IntegrationReceiverCertificateEvidence peer,VaultReplayTimeEvidence replay,
        IntegrationIntrospectionEvidence introspection,DateTimeOffset now) => token.ExpiresAt>now && (token.NotBefore is null || token.NotBefore<=now) &&
        peer.ExpiresAt>now && replay.IsFreshForCommit(now) && introspection.IsFreshForCommit;
}
