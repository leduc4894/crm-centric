using System.Net.Http;
using System.Text.Json;

namespace Platform.Infrastructure.Secrets;

// Dedicated read-only workload identity. The returned byte array is owned by
// the caller and must be erased after use; never log or persist it.
internal sealed class DirectInboxDedupOpenBao(OpenBaoIdentity identity)
{
    internal async Task<byte[]?> ReadAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "v1/secret/data/platform/direct-inbox-dedup/v1");
            using var response = await identity.SendAsync(request, deadline.Token, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 16384) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await ReadSecretAsync(stream, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is BaoFailure or HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { return null; }
    }
    internal static async Task<byte[]?> ReadSecretAsync(Stream stream, CancellationToken ct)
    {
        const int maximum = 16384;
        var buffer = new byte[maximum + 1];
        try
        {
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count), ct);
                if (read == 0) break;
                count += read;
            }
            if (count > maximum) return null;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            var entry = json.RootElement.GetProperty("data");
            if (entry.GetProperty("metadata").GetProperty("version").GetInt32() != 1) return null;
            var key = entry.GetProperty("data").GetProperty("value").GetBytesFromBase64();
            if (key.Length is >= 32 and <= 128) return key;
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            return null;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
    }
}
