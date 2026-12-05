using Npgsql;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

// Factory must construct an inbound-hmac-scoped OpenBaoDirectSecretStore.
// This lookup authenticates the request but cannot replace the admission fence.
internal sealed class DiagnosticBindingResolver(NpgsqlDataSource database,
    Func<Guid, Guid, IDirectOperationSecretStore> inboundSecretStore) : IDirectEventBindingResolver
{
    public async Task<DirectBindingResult> ResolveAsync(Guid connection, string keyId, CancellationToken ct)
    {
        try
        {
            await using var db = await DirectInboxPhaseTrace.Await("binding-acquire",()=>database.OpenConnectionAsync(ct).AsTask());
            await using var command = new NpgsqlCommand("SELECT tenant_id,reference_id,credential_version FROM platform.lookup_direct_inbound_binding($1,$2)", db);
            command.Parameters.AddWithValue(connection); command.Parameters.AddWithValue(keyId);
            await using var reader = await DirectInboxPhaseTrace.Await("binding-query",()=>command.ExecuteReaderAsync(ct));
            if (!await DirectInboxPhaseTrace.Await("binding-read",()=>reader.ReadAsync(ct))) return new(DirectBindingStatus.NotFound);
            var tenant = reader.GetGuid(0); var reference = reader.GetGuid(1); var version = reader.GetInt64(2);
            if (await DirectInboxPhaseTrace.Await("binding-read",()=>reader.ReadAsync(ct))) return new(DirectBindingStatus.NotFound);
            await reader.DisposeAsync();
            var result = await DirectInboxPhaseTrace.Await("binding-provider",()=>inboundSecretStore(tenant, connection).ReadAsync(reference, ct));
            if (result.Status != SecretStatus.Success || result.OperationId != reference || result.Value.Length != 32)
                return new(DirectBindingStatus.Unavailable);
            return new(DirectBindingStatus.Found, tenant, connection, reference, version, result.Value.ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new(DirectBindingStatus.Unavailable); }
    }
}
