using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

internal sealed record IntegrationAuthorizationReservationTimes(DateTimeOffset ReservedAt,DateTimeOffset DecisionExpiresAt,DateTimeOffset RetainUntil);

// Reservation only, never an allow. The caller must authenticate the actual
// TLS peer and token, lock and recheck the current mapping/approved action and
// tenant/credential state in this transaction, then commit and recheck all
// short-lived evidence before responding. No network is performed here.
internal static class IntegrationAuthorizationReservation
{
    // Candidate comes from a verified token and authenticated mTLS peer. This
    // method re-reads signed approval and installation state under locks before
    // taking receiver-trust locks; it still only reserves, never returns allow.
    internal static async Task<IntegrationAuthorizationReservationTimes?> ReserveForActiveInstallationAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        ResolvedIntegrationReceiver candidate,IntegrationReceiverCertificateEvidence peer,AuthorizationGateInput input,VerifiedIntegrationActionToken token,
        VaultReplayTimeEvidence replay,IntegrationIntrospectionEvidence introspection,Guid correlation,CancellationToken ct)
    {
        if (candidate is null) return null;
        var proof=await InstallationActiveActionProofReader.ReadAsync(connection,transaction,candidate.TenantId,candidate.InstallationId,candidate.GenerationId,ct);
        if (proof is null) return null;
        return await ReserveApprovedActionAsync(connection,transaction,candidate,peer,input,token,replay,introspection,proof.Proof.Manifest,proof.GrantedScopes,correlation,ct);
    }

    // Manifest and approval must have been cryptographically reverified from
    // the currently locked active installation in this same transaction.
    internal static Task<IntegrationAuthorizationReservationTimes?> ReserveApprovedActionAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        ResolvedIntegrationReceiver candidate,IntegrationReceiverCertificateEvidence peer,AuthorizationGateInput input,VerifiedIntegrationActionToken token,
        VaultReplayTimeEvidence replay,IntegrationIntrospectionEvidence introspection,ValidatedManifest manifest,IReadOnlyCollection<string> approvedScopes,
        Guid correlation,CancellationToken ct)
    {
        if (candidate is null || input?.ActionEndpoint is null || token is null || manifest is null || approvedScopes is null ||
            !IntegrationApprovedAction.Matches(manifest,input.ActionId,input.ActionEndpoint.OriginalString,token.Scopes,candidate.Scopes) ||
            !IntegrationApprovedAction.Matches(manifest,input.ActionId,input.ActionEndpoint.OriginalString,token.Scopes,approvedScopes))
            return Task.FromResult<IntegrationAuthorizationReservationTimes?>(null);
        return ReserveWithCurrentReceiverAsync(connection,transaction,candidate,peer,input,token,replay,introspection,correlation,ct);
    }

    // Take the tenant/installation/approval locks before calling this: trust
    // revision is read under a shared lock held through the caller's commit.
    // Peer must have been verified from the actual mTLS connection.
    internal static async Task<IntegrationAuthorizationReservationTimes?> ReserveWithCurrentReceiverAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        ResolvedIntegrationReceiver candidate,IntegrationReceiverCertificateEvidence peer,AuthorizationGateInput input,VerifiedIntegrationActionToken token,
        VaultReplayTimeEvidence replay,IntegrationIntrospectionEvidence introspection,Guid correlation,CancellationToken ct)
    {
        if (candidate is null || peer is null || token is null) return null;
        var current=await IntegrationReceiverTrustStore.ReadLockedAsync(connection,transaction,ct);
        if (current is null) return null;
        var resolved=IntegrationReceiverMapping.Resolve(current,peer,token.Issuer,token.ClientId,token.Audience);
        if (resolved is null || resolved.Revision!=candidate.Revision || resolved.ReceiverId!=candidate.ReceiverId || resolved.TenantId!=candidate.TenantId ||
            resolved.InstallationId!=candidate.InstallationId || resolved.GenerationId!=candidate.GenerationId || resolved.CertificateExpiresAt!=candidate.CertificateExpiresAt ||
            !resolved.Scopes.SequenceEqual(candidate.Scopes,StringComparer.Ordinal)) return null;
        return await ReserveWithIntrospectionAsync(connection,transaction,resolved,input,token,replay,introspection,correlation,ct);
    }

    // The caller must still hold and recheck current tenant, installation,
    // approved action and receiver policy locks before invoking this method.
    internal static async Task<IntegrationAuthorizationReservationTimes?> ReserveWithIntrospectionAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        ResolvedIntegrationReceiver binding,AuthorizationGateInput input,VerifiedIntegrationActionToken token,VaultReplayTimeEvidence replay,
        IntegrationIntrospectionEvidence introspection,Guid correlation,CancellationToken ct)
    {
        if (binding is null || input is null || introspection is null || binding.Revision<=0 ||
            !introspection.TryTake(input,binding.ReceiverId,binding.Revision)) return null;
        var result=await ReserveAsync(connection,transaction,binding,input,token,replay,correlation,ct);
        return result is not null && introspection.IsFreshForCommit ? result : null;
    }

    internal static async Task<IntegrationAuthorizationReservationTimes?> ReserveAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        ResolvedIntegrationReceiver binding,AuthorizationGateInput input,VerifiedIntegrationActionToken token,VaultReplayTimeEvidence evidence,Guid correlation,CancellationToken ct)
    {
        if (connection is null || transaction is null || transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INTEGRATION_AUTH_TRANSACTION_INVALID");
        if (binding is null || input is null || token is null || evidence is null || correlation==Guid.Empty || input.ActionEndpoint is null ||
            string.IsNullOrEmpty(input.Token) || token.TokenHash.Length!=32 || input.RequestHash is not { Length:64 }) return null;
        byte[]? tokenBytes=null,tokenHash=null,endpointBytes=null,endpointHash=null,requestHash=null;
        try
        {
            tokenBytes=Encoding.UTF8.GetBytes(input.Token); tokenHash=SHA256.HashData(tokenBytes);
            if (!CryptographicOperations.FixedTimeEquals(tokenHash,token.TokenHash.AsSpan())) return null;
            try { requestHash=Convert.FromHexString(input.RequestHash); }
            catch (FormatException) { return null; }
            if (requestHash.Length!=32 || !evidence.TryTake(binding.ReceiverId,input.CheckId,DateTimeOffset.UtcNow)) return null;
            endpointBytes=Encoding.UTF8.GetBytes(input.ActionEndpoint.OriginalString); endpointHash=SHA256.HashData(endpointBytes);
            await using var command=new NpgsqlCommand("SELECT reserved_at,decision_expires_at,retain_until FROM platform.reserve_integration_authorization_check_v3(@tenant,@installation,@generation,@receiver,@check,@run,@action,@endpoint,@hash,@nbf,@expiry,@certificate,@correlation)",connection,transaction);
            command.Parameters.AddWithValue("tenant",binding.TenantId); command.Parameters.AddWithValue("installation",binding.InstallationId);
            command.Parameters.AddWithValue("generation",binding.GenerationId); command.Parameters.AddWithValue("receiver",binding.ReceiverId);
            command.Parameters.AddWithValue("check",input.CheckId); command.Parameters.AddWithValue("run",input.ActionRunId); command.Parameters.AddWithValue("action",input.ActionId);
            command.Parameters.AddWithValue("endpoint",endpointHash); command.Parameters.AddWithValue("hash",requestHash);
            command.Parameters.Add(new NpgsqlParameter("nbf",NpgsqlDbType.TimestampTz) { Value=token.NotBefore is { } nbf ? nbf.UtcDateTime : DBNull.Value });
            command.Parameters.AddWithValue("expiry",token.ExpiresAt.UtcDateTime); command.Parameters.AddWithValue("certificate",binding.CertificateExpiresAt.UtcDateTime);
            command.Parameters.AddWithValue("correlation",correlation);
            await using var reader=await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var reserved=new DateTimeOffset(reader.GetDateTime(0)); var expires=new DateTimeOffset(reader.GetDateTime(1)); var retain=new DateTimeOffset(reader.GetDateTime(2));
            var difference=reserved-evidence.ServerTime;
            if (difference<TimeSpan.FromSeconds(-2) || difference>TimeSpan.FromSeconds(3) || !evidence.IsFreshForCommit(DateTimeOffset.UtcNow)) return null;
            return new(reserved,expires,retain);
        }
        finally
        {
            if (tokenBytes is not null) CryptographicOperations.ZeroMemory(tokenBytes);
            if (tokenHash is not null) CryptographicOperations.ZeroMemory(tokenHash);
            if (endpointBytes is not null) CryptographicOperations.ZeroMemory(endpointBytes);
            if (endpointHash is not null) CryptographicOperations.ZeroMemory(endpointHash);
            if (requestHash is not null) CryptographicOperations.ZeroMemory(requestHash);
        }
    }
}
