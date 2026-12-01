using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Platform.Infrastructure.Secrets;

public interface IDirectOperationSecretStore
{
    Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct);
    Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct);
}

// Construct only after authorizing tenant, connection and slot against the database.
public sealed class OpenBaoDirectSecretStore : IDirectOperationSecretStore
{
    private readonly OpenBaoIdentity reader;
    private readonly OpenBaoIdentity writer;
    private readonly string scope;
    private readonly ILogger<OpenBaoDirectSecretStore> logger;
    public OpenBaoDirectSecretStore(OpenBaoIdentity identity, Guid tenant, Guid connection, string slot,
        ILogger<OpenBaoDirectSecretStore> logger) : this(identity, identity, tenant, connection, slot, logger)
    {
    }

    public OpenBaoDirectSecretStore(OpenBaoIdentity reader, OpenBaoIdentity writer, Guid tenant, Guid connection, string slot,
        ILogger<OpenBaoDirectSecretStore> logger)
    {
        if (tenant == Guid.Empty || connection == Guid.Empty || slot is not ("inbound-hmac" or "outbound-api-key"))
            throw new ArgumentException("Invalid direct credential scope.");
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        this.logger = logger;
        scope = $"direct/{tenant:D}/{connection:D}/{slot}";
    }

    public Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct) => ExecuteAsync(operation, false, default, ct);
    public Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct) => ExecuteAsync(operation, true, value, ct);

    private async Task<SecretResult> ExecuteAsync(Guid operation, bool create, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        SecretResult Fail(SecretStatus status, string reason)
        {
            logger.LogWarning("Direct secret operation failed {Reason} {CorrelationId}", reason, correlation);
            return new(status, reason, correlation);
        }
        if (operation == Guid.Empty) return Fail(SecretStatus.Denied, "SECRET_REFERENCE_INVALID");
        using var request = new HttpRequestMessage(create ? HttpMethod.Post : HttpMethod.Get, $"v1/secret/data/{scope}/{operation:D}");
        if (create) request.Content = JsonContent.Create(new { data = new { operation_id = operation, value = Convert.ToBase64String(value.Span) }, options = new { cas = 0 } });
        try
        {
            using var response = await (create ? writer : reader).SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return Fail(SecretStatus.NotFound, "SECRET_NOT_FOUND");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return Fail(SecretStatus.Denied, "SECRET_ACCESS_DENIED");
            if (!response.IsSuccessStatusCode) return Fail(SecretStatus.Unavailable, "OPENBAO_UNAVAILABLE");
            if (create) return new(SecretStatus.Success, "OK", correlation);
            var entry = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data");
            var data = entry.GetProperty("data");
            var bytes = data.GetProperty("value").GetBytesFromBase64();
            var owner = data.GetProperty("operation_id").GetGuid();
            return new(SecretStatus.Success, "OK", correlation, bytes, owner, entry.GetProperty("metadata").GetProperty("version").GetInt32());
        }
        catch (BaoFailure ex) { return Fail(ex.Status, ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail(SecretStatus.Unavailable, "OPENBAO_TIMEOUT"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        { return Fail(SecretStatus.Unavailable, "OPENBAO_UNAVAILABLE"); }
    }
}
