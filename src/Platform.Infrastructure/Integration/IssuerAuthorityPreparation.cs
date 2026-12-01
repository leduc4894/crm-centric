using System.Data;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed class IssuerAuthorityPeer(IssuerAuthorityRequest request,SslStream server,IReadOnlyCollection<X509Certificate2> trustedRoots)
{
    internal byte[] Fingerprint() => Convert.FromHexString(IssuerAuthorityLeaseReader.VerifyPeer(request,server,trustedRoots).CertificateSha256);

    internal async Task<IssuerAuthorityLeaseEvidence?> ReadLockedAsync(NpgsqlConnection database,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var command=new NpgsqlCommand("SELECT * FROM platform.lookup_issuer_preparation_execution($1,$2,$3,$4,$5)",database,tx);
        Bind(command);
        await using var rows=await command.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) ? new(rows.GetString(0),rows.GetString(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetGuid(4)) : null;
    }
    internal void Bind(NpgsqlCommand command)
    {
        command.Parameters.Add(new NpgsqlParameter { Value=request.Tenant });
        command.Parameters.Add(new NpgsqlParameter { Value=request.Installation });
        command.Parameters.Add(new NpgsqlParameter { Value=request.Work });
        command.Parameters.Add(new NpgsqlParameter { Value=request.Lease });
        command.Parameters.Add(new NpgsqlParameter { Value=Fingerprint() });
    }
}

// Private callable core. No request claims, target, Keycloak token or Vault material are accepted from the remote worker.
internal static class IssuerAuthorityPreparation
{
    private sealed record Plan(IssuerAuthorityLeaseEvidence Binding,Guid Challenge,Guid Generation,string[] Audiences);

    internal static async Task<IssuerProvisionOutcome> PrepareAsync(NpgsqlConnection database,string role,string applicationRole,
        IssuerAuthorityRequest request,SslStream server,IReadOnlyCollection<X509Certificate2> trustedRoots,string origin,string realm,string gateAudience,
        VaultKv2SecretStore vault,KeycloakClientProvision keycloak,string adminToken,CancellationToken ct)
    {
        var peer=new IssuerAuthorityPeer(request,server,trustedRoots);
        IssuerProvisionOutcome Denied(string reason) => new(IssuerProvisionResult.GuardRejected,reason,request.Correlation);
        IssuerProvisionOutcome Unknown() => new(IssuerProvisionResult.RemediationRequired,"INSTALL_ISSUER_PREPARATION_UNKNOWN",request.Correlation);
        if (!keycloak.MatchesModuleRealm(origin,realm)) return Denied("INSTALL_ISSUER_CONFIGURATION_INVALID");
        var potentialEffect=false;
        try
        {
            async Task<Plan?> ReadPlan(NpgsqlTransaction tx)
            {
                await DatabaseRoleGrants.ValidateIssuerAuthorityExecutorAsync(database,tx,role,applicationRole,ct);
                var binding=await peer.ReadLockedAsync(database,tx,ct);
                if (binding is null) return null;
                var proof=await InstallationActivationProofReader.ReadAsync(database,tx,request.Tenant,request.Installation,binding.ActorIssuer,binding.ActorSubject,ct,issuerWorker:true);
                if (proof is null || proof.ApprovalRevision!=binding.ApprovalRevision) return null;
                var challenge=await InstallationCredentialIntentStore.ReadAsync(database,tx,request.Tenant,request.Installation,request.Work,
                    request.Lease,binding.ActorIssuer,binding.ActorSubject,ct);
                if (challenge is null || challenge.State!="stored" || challenge.VaultVersion!=1 || challenge.ApprovalRevision!=proof.ApprovalRevision ||
                    challenge.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(request.Tenant,request.Installation,binding.ActorIssuer,binding.ActorSubject,proof)) return null;
                return new(binding,challenge.OperationId,challenge.GenerationId,
                    InstallationIssuerAudiences.Select(proof.Proof.Manifest,proof.GrantedScopes,proof.ApprovedOrigins,proof.Proof.AllowedOrigins));
            }

            Plan plan;
            await using (var tx=await database.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
            {
                var current=await ReadPlan(tx);
                if (current is null) return Denied("INSTALL_ISSUER_LEASE_INVALID");
                plan=current;
                await tx.CommitAsync(ct);
            }
            var operations=new List<Guid>();
            foreach (var audience in plan.Audiences)
            {
                var intent=await InstallationIssuerIntentStore.PrepareAsync(database,request.Tenant,request.Installation,request.Work,request.Lease,
                    plan.Binding.ActorIssuer,plan.Binding.ActorSubject,origin,realm,gateAudience,request.Correlation,ct,audience,issuerWorker:true,authority:peer);
                if (intent is null) return potentialEffect ? Unknown() : Denied("INSTALL_GUARD_REJECTED");
                potentialEffect=true;
                var outcome=await InstallationIssuerProvisioner.ProvisionAsync(database,request.Tenant,request.Installation,request.Work,request.Lease,
                    plan.Binding.ActorIssuer,plan.Binding.ActorSubject,intent,vault,keycloak,adminToken,ct,issuerWorker:true,authority:peer);
                if (outcome.Reason=="INSTALL_ISSUER_VAULT_GENERATION_REMEDIATION")
                    return new(IssuerProvisionResult.RemediationRequired,outcome.Reason,request.Correlation);
                if (outcome.Result!=IssuerProvisionResult.Disabled) return Unknown();
                operations.Add(intent.OperationId);
            }
            await using var final=await database.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            var confirmed=await ReadPlan(final);
            if (confirmed is null || confirmed.Binding!=plan.Binding || confirmed.Challenge!=plan.Challenge || confirmed.Generation!=plan.Generation ||
                !confirmed.Audiences.SequenceEqual(plan.Audiences,StringComparer.Ordinal)) return Unknown();
            await using var command=new NpgsqlCommand("SELECT platform.confirm_bound_issuer_preparation($1,$2,$3,$4,$5,$6,$7)",database,final);
            peer.Bind(command);
            command.Parameters.Add(new NpgsqlParameter { Value=operations.ToArray() });
            command.Parameters.Add(new NpgsqlParameter { Value=request.Correlation });
            if (await command.ExecuteScalarAsync(ct) is not true) return Unknown();
            potentialEffect=true;
            await final.CommitAsync(ct);
            return operations.Count==0 ? new(IssuerProvisionResult.NotRequired,"INSTALL_ISSUER_NOT_REQUIRED",request.Correlation) :
                new(IssuerProvisionResult.Disabled,"INSTALL_ISSUER_DISABLED",request.Correlation);
        }
        catch (BootstrapProcessingException error)
        { return potentialEffect || error.Reason=="INSTALL_COMMIT_UNKNOWN" ? Unknown() : Denied(error.Reason); }
        catch (OperationCanceledException) when (potentialEffect) { return Unknown(); }
        catch (OperationCanceledException) { return new(IssuerProvisionResult.RemediationRequired,"INSTALL_ISSUER_AUTHORITY_UNAVAILABLE",request.Correlation); }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidDataException or InvalidOperationException or ArgumentException)
        { return potentialEffect ? Unknown() : new(IssuerProvisionResult.RemediationRequired,"INSTALL_ISSUER_AUTHORITY_UNAVAILABLE",request.Correlation); }
    }
}
