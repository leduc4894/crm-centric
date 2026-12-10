using System.Security.Cryptography;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

// This interface is reserved for a separately authorized, durable workflow
// adapter. No production adapter or worker registration is provided here.
internal interface IDirectEventTriggerAdapter
{
    Task<TriggerReceipt?> AdmitAsync(Guid tenantId, Guid inboxId, Guid workflowId, int version, byte[] payload, CancellationToken ct);
}
internal sealed record TriggerProcessingResult(bool Success, string Reason, Guid CorrelationId);

internal sealed class DirectEventTriggerProcessor(
    DirectEventDispatch dispatch,
    Func<Guid, Guid, Guid, string, CancellationToken, Task<DirectInboxTransitResult>> decrypt,
    IDirectEventTriggerAdapter? adapter)
{
    internal async Task<TriggerProcessingResult> ProcessAsync(Guid tenant, string worker, TimeSpan lease, CancellationToken ct)
    {
        var correlation=Guid.NewGuid();
        TriggerProcessingResult Fail(string reason) => new(false,reason,correlation);
        if(adapter is null) return Fail("TRIGGER_ADAPTER_UNAVAILABLE");
        try
        {
            var claim=await dispatch.ClaimAsync(tenant,worker,lease,ct);
            if(claim is null) return Fail("TRIGGER_NOT_AVAILABLE");
            var protectedPayload=await dispatch.ReadPayloadAsync(tenant,claim,ct);
            if(protectedPayload is null) return Fail("TRIGGER_LEASE_INVALID");
            DirectInboxTransitResult plain;
            try { plain=await decrypt(tenant,protectedPayload.ConnectionId,claim.InboxId,protectedPayload.Ciphertext,ct); }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception) { ct.ThrowIfCancellationRequested(); return Fail("TRIGGER_UNAVAILABLE"); }
            if(!plain.Success || plain.Plaintext is null)
            {
                if(plain.Plaintext is not null) CryptographicOperations.ZeroMemory(plain.Plaintext);
                return Fail("TRIGGER_PAYLOAD_UNAVAILABLE");
            }
            try
            {
                TriggerReceipt? receipt;
                try { receipt=await adapter.AdmitAsync(tenant,claim.InboxId,claim.WorkflowId,claim.WorkflowVersion,plain.Plaintext,ct); }
                catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
                catch(Exception) { ct.ThrowIfCancellationRequested(); return Fail("TRIGGER_UNAVAILABLE"); }
                if(receipt is null) return Fail("TRIGGER_ADAPTER_UNAVAILABLE");
                return await dispatch.CompleteAsync(tenant,claim.InboxId,claim.WorkflowId,claim.WorkflowVersion,claim.LeaseToken,receipt,ct)
                    ? new(true,"OK",correlation) : Fail("TRIGGER_LEASE_INVALID");
            }
            finally { CryptographicOperations.ZeroMemory(plain.Plaintext); }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is Npgsql.NpgsqlException or IOException or InvalidOperationException or TimeoutException)
        { return Fail("TRIGGER_UNAVAILABLE"); }
    }
}
