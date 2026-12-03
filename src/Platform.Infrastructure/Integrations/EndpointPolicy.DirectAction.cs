using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integrations;

// Only the dispatcher may supply values read from a permitted immutable outbox snapshot.
internal sealed record DirectActionHttpResponse(int StatusCode, byte[] Body);

public sealed partial class EndpointPolicy
{
    private static bool ValidDirectActionPath(string? value) => value is { Length: > 0 and <= 2048 } &&
        Regex.IsMatch(value, @"^/[A-Za-z0-9._~/-]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) &&
        !value.Contains("//", StringComparison.Ordinal) && value.Split('/').All(segment => segment is not ("." or ".."));

    internal async Task<DirectActionHttpResponse> SendDirectActionAsync(Uri origin, string method, string path,
        byte[] body, byte[] credential, Guid actionId, bool receiverIdempotent, CancellationToken ct)
    {
        const int limit = 256 * 1024;
        if (origin is null || !origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            origin.OriginalString.Contains('\\') || method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE") ||
            !ValidDirectActionPath(path) ||
            body is null || body.Length > limit || credential is null || credential.Length is < 1 or > 4096 ||
            credential.Any(value => value is < 0x20 or > 0x7e) || actionId == Guid.Empty)
            throw new HttpRequestException("DIRECT_ACTION_ARGUMENT_INVALID");
        // Inspect the original path before Uri normalizes dot segments. A catalog path is appended
        // to the fixed base path; percent encoding and ambiguous separators are rejected.
        var raw = origin.OriginalString;
        var firstSlash = raw.IndexOf('/', raw.IndexOf("://", StringComparison.Ordinal) + 3);
        var basePath = firstSlash < 0 ? "/" : raw[firstSlash..];
        if (!ValidDirectActionPath(basePath)) throw new HttpRequestException("DIRECT_ACTION_ARGUMENT_INVALID");
        var target = new Uri(origin.GetLeftPart(UriPartial.Authority) + basePath.TrimEnd('/') + path);
        RequireOrigin(target, [origin]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var handler = CreateHandler();
        handler.MaxResponseHeadersLength = 16;
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        request.Headers.TryAddWithoutValidation("X-API-Key", Encoding.ASCII.GetString(credential));
        if (receiverIdempotent) request.Headers.TryAddWithoutValidation("Idempotency-Key", actionId.ToString("D"));
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is >= 300 and < 400) throw new HttpRequestException("DIRECT_ACTION_REDIRECT_DENIED");
            if (response.Content.Headers.ContentLength > limit) throw new HttpRequestException("DIRECT_ACTION_RESPONSE_TOO_LARGE");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var bytes = new MemoryStream();
            var chunk = new byte[8192];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
                {
                    if (bytes.Length + read > limit) throw new HttpRequestException("DIRECT_ACTION_RESPONSE_TOO_LARGE");
                    bytes.Write(chunk, 0, read);
                }
                return new((int)response.StatusCode, bytes.ToArray());
            }
            finally { CryptographicOperations.ZeroMemory(chunk); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new HttpRequestException("DIRECT_ACTION_TIMEOUT"); }
        catch (HttpRequestException ex) when (ex.Message is "DIRECT_ACTION_REDIRECT_DENIED" or "DIRECT_ACTION_RESPONSE_TOO_LARGE") { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw new HttpRequestException("DIRECT_ACTION_TRANSPORT_FAILED"); }
    }
}
