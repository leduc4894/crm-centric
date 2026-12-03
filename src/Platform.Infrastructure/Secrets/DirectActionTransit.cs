using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Platform.Infrastructure.Secrets;

// Never log this result: plaintext and ciphertext are sensitive.
internal sealed record DirectActionTransitResult(bool Success, string Reason, Guid CorrelationId,
    string? Ciphertext = null, byte[]? Plaintext = null)
{
    public override string ToString() => $"DirectActionTransitResult {{ Success = {Success}, Reason = {Reason}, CorrelationId = {CorrelationId} }}";
}

// This boundary does not provision keys, authorize tenants, store payloads or rotate ciphertext.
internal sealed class DirectActionTransit(OpenBaoIdentity encryptIdentity, OpenBaoIdentity decryptIdentity)
{
    private const int MaximumBytes = 256 * 1024;
    private const int MaximumCiphertextCharacters = 512 * 1024;

    internal Task<DirectActionTransitResult> EncryptAsync(Guid tenant, Guid connection, Guid inbox, int catalogVersion, byte[] plaintext, CancellationToken ct)
    {
        if (plaintext is null || plaintext.Length > MaximumBytes)
            return Task.FromResult(Failure("PAYLOAD_TOO_LARGE"));
        return ExecuteAsync(encryptIdentity, "encrypt", tenant, connection, inbox, catalogVersion, Convert.ToBase64String(plaintext), ct);
    }

    internal Task<DirectActionTransitResult> DecryptAsync(Guid tenant, Guid connection, Guid inbox, int catalogVersion, string ciphertext, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(ciphertext) || ciphertext.Length > MaximumCiphertextCharacters)
            return Task.FromResult(Failure("PAYLOAD_PROTECTION_INVALID"));
        return ExecuteAsync(decryptIdentity, "decrypt", tenant, connection, inbox, catalogVersion, ciphertext, ct);
    }

    private static DirectActionTransitResult Failure(string reason) => new(false, reason, Guid.NewGuid());

    private static byte[] Binding(Guid tenant, Guid connection, Guid inbox, int catalogVersion)
    {
        using var output = new MemoryStream();
        foreach (var part in new[] { "crm-direct-action-v1", tenant.ToString("D"), connection.ToString("D"), inbox.ToString("D"), catalogVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) })
        {
            var encoded = Encoding.ASCII.GetBytes(part);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, encoded.Length);
            output.Write(length);
            output.Write(encoded);
        }
        return output.ToArray();
    }

    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maximum, CancellationToken ct)
    {
        if (maximum < 0 || maximum > MaximumCiphertextCharacters) throw new ArgumentOutOfRangeException(nameof(maximum));
        var scratch = new byte[maximum + 1];
        try
        {
            var count = 0;
            while (count < scratch.Length)
            {
                var read = await stream.ReadAsync(scratch.AsMemory(count), ct);
                if (read == 0) return scratch.AsSpan(0, count).ToArray();
                count += read;
            }
            return null;
        }
        finally { CryptographicOperations.ZeroMemory(scratch); }
    }

    internal static async Task<DirectActionTransitResult> WithDeadlineAsync(
        Func<CancellationToken, Task<DirectActionTransitResult>> action, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Failure("PAYLOAD_PROTECTION_UNAVAILABLE"); }
    }

    private static Task<DirectActionTransitResult> ExecuteAsync(OpenBaoIdentity identity, string operation,
        Guid tenant, Guid connection, Guid inbox, int catalogVersion, string input, CancellationToken ct) =>
        WithDeadlineAsync(token => ExecuteCoreAsync(identity, operation, tenant, connection, inbox, catalogVersion, input, token),
            TimeSpan.FromSeconds(15), ct);

    private static async Task<DirectActionTransitResult> ExecuteCoreAsync(OpenBaoIdentity identity, string operation,
        Guid tenant, Guid connection, Guid inbox, int catalogVersion, string input, CancellationToken ct)
    {
        if (tenant == Guid.Empty || connection == Guid.Empty || inbox == Guid.Empty || catalogVersion <= 0 || identity is null)
            return Failure("PAYLOAD_PROTECTION_INVALID");
        var associatedData = Convert.ToBase64String(Binding(tenant, connection, inbox, catalogVersion));
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/action-transit/" + operation + "/action");
        request.Content = operation == "encrypt"
            ? JsonContent.Create(new { plaintext = input, associated_data = associatedData })
            : JsonContent.Create(new { ciphertext = input, associated_data = associatedData });
        try
        {
            using var response = await identity.SendAsync(request, ct, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                return Failure("PAYLOAD_PROTECTION_DENIED");
            if (!response.IsSuccessStatusCode) return Failure("PAYLOAD_PROTECTION_UNAVAILABLE");
            if (response.Content.Headers.ContentLength is > MaximumCiphertextCharacters)
                return Failure("PAYLOAD_PROTECTION_UNAVAILABLE");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = await ReadBoundedAsync(stream, MaximumCiphertextCharacters, ct);
            if (bytes is null) return Failure("PAYLOAD_PROTECTION_UNAVAILABLE");
            try
            {
                using var document = JsonDocument.Parse(bytes);
                var data = document.RootElement.GetProperty("data");
                if (operation == "encrypt")
                {
                    var cipher = data.GetProperty("ciphertext").GetString();
                    return string.IsNullOrEmpty(cipher) || cipher.Length > MaximumCiphertextCharacters
                        ? Failure("PAYLOAD_PROTECTION_UNAVAILABLE") : new(true, "OK", Guid.NewGuid(), Ciphertext: cipher);
                }
                var decoded = data.GetProperty("plaintext").GetBytesFromBase64();
                if (decoded.Length <= MaximumBytes) return new(true, "OK", Guid.NewGuid(), Plaintext: decoded);
                CryptographicOperations.ZeroMemory(decoded);
                return Failure("PAYLOAD_PROTECTION_UNAVAILABLE");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (BaoFailure) { return Failure("PAYLOAD_PROTECTION_UNAVAILABLE"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Failure("PAYLOAD_PROTECTION_UNAVAILABLE"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException or IOException)
        { return Failure("PAYLOAD_PROTECTION_UNAVAILABLE"); }
    }
}
