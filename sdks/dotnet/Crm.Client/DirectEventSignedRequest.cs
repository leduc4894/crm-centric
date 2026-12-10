// Versioned source facade copied into the CRM .NET SDK by generate.py.
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Crm.Client;

/// <summary>Low-level request builder. Prefer <see cref="DirectEventSender"/> for safe delivery.</summary>
public static class DirectEventSignedRequest
{
    private const string Target = "/api/v1/integrations/direct-events";
    private const int MaximumBodyLength = 256 * 1024;

    /// <summary>
    /// Creates a signed request. Retain the original body bytes and event ID for retries;
    /// create a new request with a fresh timestamp and current key on each retry.
    /// Send only through a trusted HttpClient configured not to follow redirects.
    /// The caller owns and must dispose the returned request and its content.
    /// </summary>
    public static HttpRequestMessage Create(Uri origin, Guid connectionId, string keyId, string eventId,
        int schemaVersion, DateTimeOffset timestamp, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> rawBody)
    {
        if (origin is null || !origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrEmpty(origin.Host) || origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new ArgumentException("DIRECT_EVENT_ORIGIN_INVALID", nameof(origin));
        if (!Characters(keyId, 64, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            !Characters(eventId, 128, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':') ||
            schemaVersion is < 1 or > 999999999 || timestamp.ToUnixTimeSeconds() < 0 ||
            key.Length != 32 || rawBody.Length > MaximumBodyLength)
            throw new ArgumentException("DIRECT_EVENT_REQUEST_INVALID");

        // Copy before signing so mutations of the caller's buffer cannot alter
        // bytes sent after HMAC computation.
        var bytes = rawBody.ToArray();
        var connection = connectionId.ToString("D");
        var seconds = timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var version = schemaVersion.ToString(CultureInfo.InvariantCulture);
        var prefix = Encoding.UTF8.GetBytes($"crm-direct-webhook-v1\nPOST\n{Target}\n{connection}\n{keyId}\n{seconds}\n{eventId}\n{version}\n");
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key.Span);
        mac.AppendData(prefix);
        mac.AppendData(bytes);
        var signature = "v1=" + Convert.ToHexStringLower(mac.GetHashAndReset());
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, Target)) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cloudevents+json");
        request.Headers.Add("X-Connection-Id", connection);
        request.Headers.Add("X-Webhook-Key-Id", keyId);
        request.Headers.Add("X-Event-Timestamp", seconds);
        request.Headers.Add("X-Event-Id", eventId);
        request.Headers.Add("X-Event-Schema-Version", version);
        request.Headers.Add("X-Event-Signature", signature);
        return request;
    }

    private static bool Characters(string? value, int maximum, Func<char, bool> allowed) =>
        value is { Length: > 0 } && value.Length <= maximum && value.All(allowed);
}

/// <summary>Sends direct events with an owned HTTP transport that does not follow redirects.</summary>
public sealed class DirectEventSender : IDisposable
{
    private readonly Uri origin;
    private readonly HttpClient client;

    /// <summary>Creates a sender for a trusted HTTPS CRM origin.</summary>
    public DirectEventSender(Uri origin) : this(origin, new HttpClientHandler()) { }

    // Test seam: public callers cannot replace the redirect policy or handler.
    internal DirectEventSender(Uri origin, HttpClientHandler handler)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(handler);
        handler.AllowAutoRedirect = false;
        this.origin = origin;
        client = new HttpClient(handler, disposeHandler: true);
    }

    /// <summary>
    /// Signs and sends the exact bytes. On retry pass the same bytes and event ID,
    /// with the current credential and a fresh timestamp. The caller owns the response.
    /// Redirects are returned to the caller and never followed.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(Guid connectionId, string keyId, string eventId,
        int schemaVersion, DateTimeOffset timestamp, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> rawBody,
        CancellationToken cancellationToken = default)
    {
        using var request = DirectEventSignedRequest.Create(origin, connectionId, keyId, eventId, schemaVersion, timestamp, key, rawBody);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => client.Dispose();
}
