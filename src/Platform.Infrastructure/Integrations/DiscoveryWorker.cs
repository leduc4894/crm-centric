using System.Net;
using System.Diagnostics;
using System.Text.Json;
using Npgsql;
using NSec.Cryptography;

namespace Platform.Infrastructure.Integrations;

public sealed class DiscoveryWorker(NpgsqlDataSource database, EndpointPolicy policy, IReadOnlyDictionary<string,string> eventNamespaces)
{
    private sealed record Claim(Guid Installation, long Revision, string Source, Guid Lease, TimeSpan Remaining);
    private sealed record Anchor(PublisherTrust Trust, long Revision);

    public async Task<string> ProcessAsync(Guid tenant, CancellationToken cancellation, Guid? correlationId = null)
    {
        var pollingStarted = Stopwatch.GetTimestamp();
        var claim = await InTenantAsync<Claim?>(tenant, async (connection, tx) =>
        {
            await using var cmd = Command(connection, tx, "select * from platform.claim_install_discovery($1)", tenant);
            await using var rows = await cmd.ExecuteReaderAsync(cancellation);
            return await rows.ReadAsync(cancellation)
                ? new(rows.GetGuid(0), rows.GetInt64(1), rows.GetString(2), rows.GetGuid(3), rows.GetTimeSpan(4)) : null;
        }, cancellation);
        if (claim is null) return "DISCOVERY_IDLE";

        var correlation = correlationId ?? Guid.NewGuid();
        Task<string> Reject(string reason, bool retry = false) => InTenantAsync(tenant, async (connection, tx) =>
        {
            await using var cmd = Command(connection, tx, "select platform.reject_install_discovery($1,$2,$3,$4,$5,$6,$7)",
                tenant, claim.Installation, claim.Revision, claim.Lease, reason, correlation, retry);
            return (string)(await cmd.ExecuteScalarAsync(cancellation))!;
        }, cancellation);
        if (!Uri.TryCreate(claim.Source, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps ||
            source.UserInfo.Length + source.Fragment.Length + source.Query.Length != 0)
            return await Reject("MANIFEST_URL_INVALID");
        var origin = EndpointPolicy.CanonicalOrigin(source);
        List<Anchor> anchors = [];
        await using (var cmd = database.CreateCommand("select * from platform.discovery_anchors($1)"))
        {
            cmd.Parameters.Add(new() { Value = origin });
            await using var rows = await cmd.ExecuteReaderAsync(cancellation);
            while (await rows.ReadAsync(cancellation))
            {
                var key = PublicKey.Import(SignatureAlgorithm.Ed25519, rows.GetFieldValue<byte[]>(2), KeyBlobFormat.RawPublicKey);
                anchors.Add(new(new(rows.GetString(0),rows.GetString(1),new Uri(origin),key), rows.GetInt64(3)));
            }
        }
        if (anchors.Count == 0) return await Reject("INSTALLATION_ORIGIN_DENIED");
        var verifier = new ManifestVerifier(anchors.Select(a => a.Trust), eventNamespaces);
        (byte[] Bytes, ManifestProof Proof, IReadOnlyList<PinnedSchema> Schemas) fetched;
        using var leaseDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var remaining = claim.Remaining - Stopwatch.GetElapsedTime(pollingStarted);
        if (remaining <= TimeSpan.Zero) return await Reject("INSTALLATION_TIMEOUT", true);
        leaseDeadline.CancelAfter(remaining);
        try
        {
            fetched = await verifier.FetchVerifiedAsync(source, policy, leaseDeadline.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return await Reject("INSTALLATION_TIMEOUT", true); }
        catch (JsonException) { return await Reject("MANIFEST_SHAPE_INVALID"); }
        catch (InvalidDataException e)
        {
            return await Reject(e.Message switch
            {
                "ENDPOINT_ORIGIN_DENIED" => "INSTALLATION_ORIGIN_DENIED",
                "MANIFEST_SIGNATURE_INVALID" or "MANIFEST_SHAPE_INVALID" or "MANIFEST_DESCRIPTOR_DUPLICATE" or
                "MANIFEST_NAMESPACE_INVALID" or "MANIFEST_SCOPE_INVALID" or "SCHEMA_HASH_INVALID" or "SCHEMA_INVALID" or
                "SCHEMA_DEPTH_INVALID" or "SCHEMA_REFERENCE_INVALID" or "SCHEMA_DIALECT_INVALID" or "PANEL_SCHEMA_UNSUPPORTED" => e.Message,
                _ => "INSTALLATION_VALIDATION_FAILED"
            });
        }
        catch (HttpRequestException e)
        {
            for (Exception? cause=e; cause!=null; cause=cause.InnerException)
            {
                if (cause.Message == "ENDPOINT_ORIGIN_DENIED") return await Reject("INSTALLATION_ORIGIN_DENIED");
                if (cause.Message is "ENDPOINT_ADDRESS_DENIED" or "ENDPOINT_RESPONSE_TOO_LARGE" or "INSTALLATION_REDIRECT_DENIED" or "INSTALLATION_TLS_CERTIFICATE_INVALID")
                    return await Reject(cause.Message);
            }
            return await Reject("INSTALLATION_FETCH_FAILED", e.StatusCode is null or HttpStatusCode.RequestTimeout or
                HttpStatusCode.TooManyRequests || (int)e.StatusCode >= 500);
        }
        catch (IOException) { return await Reject("INSTALLATION_FETCH_FAILED", true); }

        var proof = fetched.Proof;
        var verified = anchors.Single(a => a.Trust.ModuleId == proof.ModuleId && a.Trust.KeyId == proof.KeyId);
        var outcome = await InTenantAsync(tenant, async (connection, tx) =>
        {
            await using var cmd = Command(connection, tx,
                "select platform.publish_install_discovery($1,$2,$3,$4,$5,$6::jsonb,$7,$8,$9,$10,$11,$12,$13,$14)",
                tenant, claim.Installation, claim.Revision, claim.Lease, fetched.Bytes, JsonSerializer.Serialize(fetched.Schemas),
                proof.ModuleId, proof.KeyId, Convert.FromHexString(proof.KeyFingerprint), verified.Revision, origin,
                claim.Source, proof.Sidecar, correlation);
            return (string)(await cmd.ExecuteScalarAsync(cancellation))!;
        }, cancellation);
        return outcome is "INSTALLATION_STAGED" or "INSTALLATION_STALE" ? outcome : await Reject(outcome);
    }

    private async Task<T> InTenantAsync<T>(Guid tenant, Func<NpgsqlConnection,NpgsqlTransaction,Task<T>> operation, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var tx = await connection.BeginTransactionAsync(cancellation);
        await using var scope = Command(connection, tx, "select set_config('crm.tenant_id',$1,true)", tenant.ToString());
        await scope.ExecuteNonQueryAsync(cancellation);
        var result = await operation(connection, tx);
        await tx.CommitAsync(cancellation);
        return result;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, params object[] values)
    {
        var cmd = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values) cmd.Parameters.Add(new() { Value = value });
        return cmd;
    }
}
