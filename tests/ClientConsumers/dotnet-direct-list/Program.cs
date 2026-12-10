using Corvus.Text.Json;
using Corvus.Text.Json.OpenApi;
using Corvus.Text.Json.Internal;
using Corvus.Runtime.InteropServices;
using Crm.Client;
using Crm.Client.Models;

// An existing consumer implements only the pre-list interface.
IApiDirectConnectionsClient oldConsumer = new ExistingConsumer();
if (oldConsumer is null) throw new Exception("Existing consumer unavailable");
if (typeof(IApiDirectConnectionListingClient).GetMethod("ListDirectConnectionsAsync") is null)
    throw new Exception("List API unavailable");

sealed class ExistingConsumer : IApiDirectConnectionsClient
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public ValueTask<CreateDirectConnectionResponse> CreateDirectConnectionAsync(JsonUuid.Source xTenantId, DirectConnectionCreateSchema.Source body, CancellationToken cancellationToken = default, ValidationMode validationMode = ValidationMode.Basic, ValidationMode responseValidationMode = ValidationMode.None) => throw new NotSupportedException();
    public ValueTask<CreateDirectConnectionResponse> CreateDirectConnectionAsync<TContext>(JsonUuid.Source xTenantId, DirectConnectionCreateSchema.Source<TContext> body, CancellationToken cancellationToken = default, ValidationMode validationMode = ValidationMode.Basic, ValidationMode responseValidationMode = ValidationMode.None) where TContext : allows ref struct => throw new NotSupportedException();
    public ValueTask<GetDirectConnectionResponse> GetDirectConnectionAsync(JsonUuid.Source xTenantId, JsonUuid.Source id, CancellationToken cancellationToken = default, ValidationMode validationMode = ValidationMode.Basic, ValidationMode responseValidationMode = ValidationMode.None) => throw new NotSupportedException();
}
