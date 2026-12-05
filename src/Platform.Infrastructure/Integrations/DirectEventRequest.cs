namespace Platform.Infrastructure.Integrations;

// Checks the transport framing and MAC only. The caller must independently bind
// the key to a tenant/connection and fence revocation before durable admission.
internal static class DirectEventRequest
{
    internal static bool Verify(string method, string rawTarget, string contentType, string? contentEncoding,
        IReadOnlyDictionary<string, string[]> headers, byte[] body, byte[] key, long now)
    {
        if (method != "POST" || rawTarget != "/api/v1/integrations/direct-events" ||
            !string.Equals(contentType, "application/cloudevents+json", StringComparison.OrdinalIgnoreCase) ||
            (contentEncoding is not null && !string.Equals(contentEncoding, "identity", StringComparison.OrdinalIgnoreCase)) ||
            !One(headers, "X-Connection-Id", out var connection) ||
            !One(headers, "X-Webhook-Key-Id", out var keyId) ||
            !One(headers, "X-Event-Timestamp", out var timestamp) ||
            !One(headers, "X-Event-Id", out var eventId) ||
            !One(headers, "X-Event-Schema-Version", out var version) ||
            !One(headers, "X-Event-Signature", out var signature)) return false;
        return DirectEventSignature.Verify(key, connection, keyId, timestamp, eventId, version, signature, body, now);
    }

    private static bool One(IReadOnlyDictionary<string, string[]> headers, string name, out string value)
    {
        value = string.Empty;
        var found = false;
        foreach (var header in headers)
        {
            if (!string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || header.Value.Length != 1 || header.Value[0] is null) return false;
            found = true;
            value = header.Value[0];
        }
        return found;
    }
}
