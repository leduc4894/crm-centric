using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal static class PreparedIssuerBindings
{
    private sealed record Client(Guid Operation,string Origin,string Realm,string Audience,string[] Scopes);

    internal static async Task<bool> RegisterAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid generation,
        Guid work,long token,Guid correlation,CancellationToken ct,PrimaryIssuerObservationGrant? observation=null)
    {
        await using var tx=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using (var context=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,tx))
        {
            context.Parameters.Add(new NpgsqlParameter { Value=tenant.ToString() });
            await context.ExecuteNonQueryAsync(ct);
        }

        const string receiptSql="""
            SELECT a.actor_issuer,a.actor_subject,r.approval_revision,r.operation_ids,c.operation_id,c.binding_fingerprint
            FROM platform.installations i
            JOIN platform.installation_approvals a ON (a.tenant_id,a.installation_id,a.approval_revision)=(i.tenant_id,i.id,i.active_approval_revision)
            JOIN platform.issuer_authority_prepared_receipts r ON (r.tenant_id,r.installation_id,r.approval_revision)=(i.tenant_id,i.id,i.active_approval_revision)
            JOIN platform.issuer_authority_lease_bindings b ON (b.tenant_id,b.work_id,b.claim_token)=(r.tenant_id,r.work_id,r.claim_token)
            JOIN platform.issuer_authority_enrollments e ON (e.tenant_id,e.enrollment_id)=(b.tenant_id,b.enrollment_id)
            JOIN pg_roles role ON role.oid=e.login_oid AND role.rolname=e.login_name AND role.rolcanlogin
            JOIN platform.installation_trust_head h ON h.singleton AND h.revision=r.trust_revision
            JOIN platform.installation_credential_intents c ON (c.tenant_id,c.installation_id,c.work_id,c.approval_revision)=(r.tenant_id,r.installation_id,r.work_id,r.approval_revision)
            WHERE i.tenant_id=$1 AND i.id=$2 AND i.phase='activating' AND c.generation_id=$3
              AND r.work_id=$4 AND r.claim_token=$5 AND e.revoked_at IS NULL AND c.state='stored' AND c.vault_version=1
              AND a.approved_at>clock_timestamp()-interval '24 hours'
            FOR UPDATE OF i FOR SHARE OF a,r,b,e,h,c
            """;
        string actorIssuer,actorSubject,fingerprint;
        long revision;
        Guid challenge;
        Guid[] operations;
        await using (var cmd=new NpgsqlCommand(receiptSql,connection,tx))
        {
            foreach (var value in new object[] { tenant,installation,generation,work,token }) cmd.Parameters.Add(new NpgsqlParameter { Value=value });
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct)) return false;
            actorIssuer=rows.GetString(0); actorSubject=rows.GetString(1); revision=rows.GetInt64(2);
            operations=rows.GetFieldValue<Guid[]>(3); challenge=rows.GetGuid(4); fingerprint=rows.GetString(5);
            if (operations.Length is 0 or >128 || await rows.ReadAsync(ct)) return false;
        }
        var proof=await InstallationActivationProofReader.ReadAsync(connection,tx,tenant,installation,actorIssuer,actorSubject,ct);
        if (proof is null || proof.ApprovalRevision!=revision ||
            fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,actorIssuer,actorSubject,proof)) return false;
        var audiences=InstallationIssuerAudiences.Select(proof.Proof.Manifest,proof.GrantedScopes,proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
        var clients=new List<Client>();
        const string clientSql="""
            SELECT operation_id,admin_origin,realm,audience,scopes FROM platform.installation_issuer_provision_intents
            WHERE tenant_id=$1 AND installation_id=$2 AND generation_id=$3 AND work_id=$4 AND challenge_operation_id=$5
              AND approval_revision=$6 AND actor_issuer=$7 AND actor_subject=$8 AND state='client_disabled' AND retirement_state='pending'
            ORDER BY audience COLLATE "C" FOR SHARE
            """;
        await using (var cmd=new NpgsqlCommand(clientSql,connection,tx))
        {
            foreach (var value in new object[] { tenant,installation,generation,work,challenge,revision,actorIssuer,actorSubject }) cmd.Parameters.Add(new NpgsqlParameter { Value=value });
            await using var rows=await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) clients.Add(new(rows.GetGuid(0),rows.GetString(1),rows.GetString(2),rows.GetString(3),rows.GetFieldValue<string[]>(4)));
        }
        if (clients.Count!=operations.Length || !operations.ToHashSet().SetEquals(clients.Select(c=>c.Operation)) ||
            !audiences.ToHashSet(StringComparer.Ordinal).SetEquals(clients.Select(c=>c.Audience))) return false;
        var trust=await IntegrationReceiverTrustStore.ReadLockedAsync(connection,tx,ct);
        if (trust is null) return false;
        var baseOrigin=InstallationManifestProjection.Origin(proof.Proof.Manifest.BaseUrl);
        var ordered=clients.OrderByDescending(c=>c.Audience==baseOrigin).ToArray();
        foreach (var client in ordered)
        {
            var issuer=client.Origin+"/realms/"+client.Realm;
            var name=KeycloakClientProvision.ClientIdFor(installation,generation,client.Audience);
            var scopes=InstallationIssuerAudiences.ApprovedScopes(proof,client.Audience);
            if (scopes is null || !scopes.SequenceEqual(client.Scopes,StringComparer.Ordinal)) return false;
            if (!trust.Snapshot.Bindings.Any(b=>b.Active && b.TenantId==tenant && b.InstallationId==installation && b.GenerationId==generation
                && b.Issuer==issuer && b.ClientId==name && b.Audience==client.Audience && scopes.SequenceEqual(b.Scopes.Order(StringComparer.Ordinal),StringComparer.Ordinal))) return false;
            if (!await InstallationIssuerBinding.RegisterLockedAsync(connection,tx,tenant,installation,generation,issuer,name,client.Audience,
                client.Origin,client.Realm,client.Operation,correlation,trust,ct)) return false;
        }
        await using (var check=new NpgsqlCommand("""
            SELECT count(*)=cardinality($4::uuid[]) AND bool_and(client_uuid=ANY($4) AND receiver_revision=$5 AND primary_binding=(client_uuid=$6))
            FROM platform.installation_issuer_bindings WHERE tenant_id=$1 AND installation_id=$2 AND generation_id=$3
            """,connection,tx))
        {
            foreach (var value in new object[] { tenant,installation,generation,operations,trust.Revision,ordered[0].Operation }) check.Parameters.Add(new NpgsqlParameter { Value=value });
            if (await check.ExecuteScalarAsync(ct) is not true) return false;
        }
        if (observation is not null && !await observation.SaveAsync(connection,tx,tenant,installation,work,token,generation,ordered[0].Audience,ct)) return false;
        // Approval is already share-locked. Sample the database clock after all
        // binding writes and waits, as the final statement before COMMIT.
        await using (var fresh=new NpgsqlCommand("""
            SELECT approved_at<=clock_timestamp() AND approved_at>clock_timestamp()-interval '24 hours'
            FROM platform.installation_approvals WHERE tenant_id=$1 AND installation_id=$2 AND approval_revision=$3
            """,connection,tx))
        {
            fresh.Parameters.Add(new NpgsqlParameter { Value=tenant });
            fresh.Parameters.Add(new NpgsqlParameter { Value=installation });
            fresh.Parameters.Add(new NpgsqlParameter { Value=revision });
            if (await fresh.ExecuteScalarAsync(ct) is not true) return false;
        }
        try { await tx.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return true;
    }
}
