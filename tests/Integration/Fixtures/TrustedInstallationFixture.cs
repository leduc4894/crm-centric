using Npgsql;
using NSec.Cryptography;
using System.Text.Json;

namespace Integration.Fixtures;

internal static class TrustedInstallationFixture
{
    // Model the persisted result of a separately verified activation as the migration owner.
    // No application role can set the operation pointer, attest consumption or write these rows.
    internal static async Task AttachAsync(NpgsqlConnection owner, Guid tenant, Guid installation, string? proofKeyId = null)
    {
        async Task<object?> Query(string sql, params object[] args)
        {
            await using var cmd = new NpgsqlCommand(sql, owner);
            foreach (var arg in args) cmd.Parameters.Add(new NpgsqlParameter { Value=arg });
            return await cmd.ExecuteScalarAsync();
        }
        var bytes = await Query("""
            SELECT s.manifest FROM integration.installations x JOIN integration.manifest_snapshots s
                ON (s.tenant_id,s.installation_id,s.manifest_hash)=(x.tenant_id,x.id,x.candidate_hash)
                WHERE x.tenant_id=$1 AND x.id=$2
            """, tenant, installation) as byte[];
        if (bytes is null)
        {
            bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"../../../../../docs/contracts/demo-module.manifest.json"));
            await Query("INSERT INTO integration.manifest_snapshots(tenant_id,installation_id,manifest) VALUES($1,$2,$3)", tenant, installation, bytes);
        }
        using var doc = JsonDocument.Parse(bytes);
        var module = doc.RootElement.GetProperty("moduleId").GetString()!;
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var publicKey = key.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var sidecar = JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="fixture",
            signature=Convert.ToBase64String(SignatureAlgorithm.Ed25519.Sign(key,bytes)) });
        const string origin = "https://demo.example.net";
        await Query("SELECT platform.enroll_publisher($1,'fixture',$2,ARRAY[$3],gen_random_uuid())",module,publicKey,origin);
        await Query("""
            INSERT INTO integration.manifest_proofs(tenant_id,installation_id,manifest_hash,module_id,key_id,key_fingerprint,
                manifest_source,source_hash,sidecar,actor_issuer,actor_subject,correlation_id)
            VALUES($1,$2,sha256($3),$4,'fixture',sha256($5),$6,sha256(convert_to($6,'UTF8')),$7,'issuer','subject',gen_random_uuid())
            """,tenant,installation,bytes,module,publicKey,origin+"/manifest",sidecar);
        if (proofKeyId is null)
        {
            proofKeyId = "activation-fixture";
            await Query("""
                INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id,status,operation_id,payload_mac)
                VALUES($1,$2,'inbound',$3,'active',gen_random_uuid(),sha256('fixture'::bytea))
                """,tenant,installation,proofKeyId);
        }
        await Query("UPDATE integration.installations SET approved_hash=sha256($3),candidate_hash=sha256($3) WHERE tenant_id=$1 AND id=$2",tenant,installation,bytes);
        var op = Guid.NewGuid();
        await Query("""
            INSERT INTO integration.installation_challenges(tenant_id,installation_id,approval_revision,operation_id,module_id,signing_key,
                anchor_revision,fingerprint,origin,manifest_url,manifest_hash,granted_scopes,source,credential_reference,
                credential_operation,key_id,nonce,issued_at,expires_at,correlation_id,status)
            SELECT x.tenant_id,x.id,x.revision,$3,$4,'fixture',1,sha256($5),$6,$6||'/manifest',sha256($7),
                x.granted_scopes,'/modules/'||$4||'/installations/'||x.id,b.reference_id,b.operation_id,b.key_id,
                sha256('nonce'::bytea),1700000000,1700000300,gen_random_uuid(),'consumed'
            FROM integration.installations x JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id)=(x.tenant_id,x.id)
            WHERE x.tenant_id=$1 AND x.id=$2 AND b.key_id=$8
            """,tenant,installation,op,module,publicKey,origin,bytes,proofKeyId);
        await Query("""
            UPDATE integration.installations SET active_proof_operation=$3,approved_hash=sha256($4),candidate_hash=sha256($4),
                state='active',revision=revision+1 WHERE tenant_id=$1 AND id=$2
            """,tenant,installation,op,bytes);
    }
}
