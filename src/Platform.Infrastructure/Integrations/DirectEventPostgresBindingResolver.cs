using Npgsql;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

// Factory must construct an inbound-hmac-scoped OpenBaoDirectSecretStore.
// This lookup authenticates the request but cannot replace the admission fence.
internal sealed class DirectEventPostgresBindingResolver(NpgsqlDataSource database,
    Func<Guid, Guid, IDirectOperationSecretStore> inboundSecretStore) : IDirectEventBindingResolver
{
    public async Task<DirectBindingResult> ResolveAsync(Guid connection, string keyId, CancellationToken ct)
    {
        try
        {
            Guid tenant, reference; long version;
            await using (var db = await database.OpenConnectionAsync(ct))
            await using (var command = new NpgsqlCommand("SELECT tenant_id,reference_id,credential_version FROM platform.lookup_direct_inbound_binding($1,$2)", db))
            {
                command.Parameters.AddWithValue(connection); command.Parameters.AddWithValue(keyId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return new(DirectBindingStatus.NotFound);
                tenant = reader.GetGuid(0); reference = reader.GetGuid(1); version = reader.GetInt64(2);
                if (await reader.ReadAsync(ct)) return new(DirectBindingStatus.NotFound);
            }
            var result = await inboundSecretStore(tenant, connection).ReadAsync(reference, ct);
            if (result.Status != SecretStatus.Success || result.OperationId != reference || result.Version != 1 || result.Value.Length != 32)
                return new(DirectBindingStatus.Unavailable);
            return new(DirectBindingStatus.Found, tenant, connection, reference, version, result.Value.ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new(DirectBindingStatus.Unavailable); }
    }
}
