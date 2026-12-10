using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NSec.Cryptography;

namespace Platform.Infrastructure.Integrations;

public sealed record ApprovalResult(string Reason, JsonElement? Detail = null, long? Revision = null);

public sealed class ApprovalVerifier(NpgsqlDataSource database)
{
    private sealed record Evidence(byte[] Manifest, byte[] Sidecar, string Source, string Origin, string Module,
        string SigningKey, byte[] PublicKey, byte[] Fingerprint, long AnchorRevision);

    private static bool Authenticate(Evidence evidence)
    {
        if (!Uri.TryCreate(evidence.Source, UriKind.Absolute, out var source) ||
            EndpointPolicy.CanonicalOrigin(source) != evidence.Origin || evidence.PublicKey.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(evidence.PublicKey), evidence.Fingerprint))
            return false;
        var key = PublicKey.Import(SignatureAlgorithm.Ed25519, evidence.PublicKey, KeyBlobFormat.RawPublicKey);
        var verifier = new ManifestVerifier([new(evidence.Module, evidence.SigningKey, new Uri(evidence.Origin), key)]);
        return verifier.Authenticate(evidence.Manifest, evidence.Sidecar, source) is not null;
    }

    private static async Task<Evidence?> ReadEvidenceAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var evidence = ReadEvidence(reader);
        return await reader.ReadAsync(ct) ? null : evidence;
    }

    private static Evidence ReadEvidence(NpgsqlDataReader reader) =>
        new(reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetFieldValue<byte[]>(6),
            reader.GetFieldValue<byte[]>(7), reader.GetInt64(8));

    public async Task<ApprovalResult> ReopenAsync(Guid tenant, Guid installation, long revision, string issuer,
        string subject, Guid correlation, CancellationToken ct)
    {
        await using var db = await database.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await SetTenant(db, tx, tenant, ct);
        await using var request = Command(db, tx, "SELECT platform.request_installation_reapproval($1,$2,$3,$4,$5,$6)",
            tenant, installation, revision, issuer, subject, correlation.ToString("D"));
        var reason = await request.ExecuteScalarAsync(ct) as string ?? throw new InvalidDataException();
        if (reason != "PENDING_APPROVAL") return new(reason);

        await using var result = Command(db, tx, "SELECT * FROM platform.reapproval_result($1,$2,$3,$4)", tenant, installation, issuer, subject);
        ApprovalResult response;
        await using (var row = await result.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || !Authenticate(ReadEvidence(row))) return new("PUBLISHER_TRUST_UNAVAILABLE");
            using var document = JsonDocument.Parse(row.GetString(10));
            response = new(reason, document.RootElement.Clone(), row.GetInt64(9));
            if (await row.ReadAsync(ct)) return new("PUBLISHER_TRUST_UNAVAILABLE");
        }
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        return response;
    }

    public async Task<ApprovalResult> ApproveAsync(Guid tenant, Guid installation, long revision, string issuer,
        string subject, byte[] requestedHash, string[] grants, Guid correlation, CancellationToken ct)
    {
        Evidence? evidence;
        await using (var db = await database.OpenConnectionAsync(ct))
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            await SetTenant(db, tx, tenant, ct);
            await using var command = Command(db, tx, "SELECT * FROM platform.approval_evidence($1,$2,$3,$4,$5)",
                tenant, installation, revision, issuer, subject);
            evidence = await ReadEvidenceAsync(command, ct);
        }

        if (evidence is null || !Authenticate(evidence)) return new("PUBLISHER_TRUST_UNAVAILABLE");
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await SetTenant(connection, transaction, tenant, ct);
        await using var finalize = Command(connection, transaction, """
            SELECT platform.commit_install_approval($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17)
            """, tenant, installation, revision, issuer, subject, requestedHash, grants, evidence.Source, evidence.Origin,
            evidence.Manifest, evidence.Sidecar, evidence.Module, evidence.SigningKey, evidence.AnchorRevision,
            evidence.Fingerprint, RandomNumberGenerator.GetBytes(32), correlation);
        var value = await finalize.ExecuteScalarAsync(ct) as string ?? throw new InvalidDataException();
        if (!value.StartsWith('{')) return new(value);
        using var document = JsonDocument.Parse(value);
        var result = new ApprovalResult("INSTALLATION_APPROVED", document.RootElement.Clone());
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    private static async Task SetTenant(NpgsqlConnection db, NpgsqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        await using var command = Command(db, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString("D"));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
    {
        var command = new NpgsqlCommand(sql, db, tx);
        foreach (var arg in args) command.Parameters.Add(new NpgsqlParameter { Value = arg });
        return command;
    }
}
