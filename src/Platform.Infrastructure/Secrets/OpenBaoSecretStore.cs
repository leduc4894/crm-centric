using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Platform.Infrastructure.Secrets;

// Construct from the verified binding/authorized operation's tenant and installation.
public sealed class OpenBaoSecretStore : ISecretStore, IOperationSecretStore
{
    private readonly OpenBaoIdentity identity;
    private readonly string scope;
    private readonly ILogger<OpenBaoSecretStore> logger;

    public OpenBaoSecretStore(OpenBaoIdentity identity, Guid tenant, Guid installation, SecretDirection direction,
        ILogger<OpenBaoSecretStore> logger)
    {
        if (tenant == Guid.Empty || installation == Guid.Empty) throw new ArgumentException("Expected a bound scope.");
        var workload = direction switch
        {
            SecretDirection.Inbound => "inbound",
            SecretDirection.Outbound => "outbound",
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };
        scope = $"{workload}/{tenant:D}/{installation:D}";
        this.identity = identity;
        this.logger = logger;
    }

    public Task<SecretResult> ReadAsync(SecretReference reference, CancellationToken ct) =>
        ExecuteAsync(reference, HttpMethod.Get, default, ct);
    public Task<SecretResult> WriteAsync(SecretReference reference, ReadOnlyMemory<byte> value, CancellationToken ct) =>
        ExecuteAsync(reference, HttpMethod.Post, value, ct);
    public Task<SecretResult> RevokeAsync(SecretReference reference, CancellationToken ct) =>
        ExecuteAsync(reference, HttpMethod.Delete, default, ct);

    public Task<SecretResult> CreateOwnedAsync(SecretReference reference, Guid operationId, ReadOnlyMemory<byte> value, CancellationToken ct) =>
        ExecuteAsync(reference, HttpMethod.Post, value, ct, operationId);

    private async Task<SecretResult> ExecuteAsync(SecretReference reference, HttpMethod method, ReadOnlyMemory<byte> value, CancellationToken ct, Guid? operationId = null)
    {
        var correlation = Guid.NewGuid();
        SecretResult Fail(SecretStatus status, string reason)
        {
            logger.LogWarning("OpenBao operation failed {Reason} {CorrelationId}", reason, correlation);
            return new(status, reason, correlation);
        }
        if (reference.Id == Guid.Empty) return Fail(SecretStatus.Denied, "SECRET_REFERENCE_INVALID");
        var segment = method == HttpMethod.Delete ? "metadata" : "data";
        using var request = new HttpRequestMessage(method, $"v1/secret/{segment}/{scope}/{reference.Id:D}");
        if (method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { data = new { operation_id = operationId, value = Convert.ToBase64String(value.Span) }, options = new { cas = 0 } });
        try
        {
            using var response = await identity.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return Fail(SecretStatus.NotFound, "SECRET_NOT_FOUND");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                return Fail(SecretStatus.Denied, "SECRET_ACCESS_DENIED");
            if (!response.IsSuccessStatusCode) return Fail(SecretStatus.Unavailable, "OPENBAO_UNAVAILABLE");
            if (method != HttpMethod.Get) return new(SecretStatus.Success, "OK", correlation);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var entry = result.GetProperty("data");
            var data = entry.GetProperty("data");
            var bytes = data.GetProperty("value").GetBytesFromBase64();
            Guid? owner = data.TryGetProperty("operation_id", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var op) ? op : null;
            var version = entry.GetProperty("metadata").GetProperty("version").GetInt32();
            return new(SecretStatus.Success, "OK", correlation, bytes, owner, version);
        }
        catch (BaoFailure ex) { return Fail(ex.Status, ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail(SecretStatus.Unavailable, "OPENBAO_TIMEOUT"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return Fail(SecretStatus.Unavailable, "OPENBAO_UNAVAILABLE");
        }
    }
}
