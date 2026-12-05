using Microsoft.Extensions.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Platform.Infrastructure.Integrations;

// This verifier is not an admission fence. A production resolver and a transaction
// that rechecks current credential and connection authority are required before use.
internal sealed record DirectRequest(string Method, string RawTarget, string ContentType, string? ContentEncoding,
    IReadOnlyDictionary<string, string[]> Headers, byte[] Body, long Now);
internal enum DirectBindingStatus { Found, NotFound, Unavailable }
internal sealed record DirectBindingResult(DirectBindingStatus Status, Guid TenantId = default, Guid ConnectionId = default,
    Guid CredentialReference = default, long CredentialVersion = 0, byte[]? Key = null);
internal interface IDirectEventBindingResolver
{
    Task<DirectBindingResult> ResolveAsync(Guid connection, string keyId, CancellationToken ct);
}
// Verified bytes remain privately owned across verification and admission. Every
// caller-visible copy can be mutated without changing the authenticated snapshot.
internal sealed class DirectVerificationResult
{
    private readonly byte[]? body;
    internal DirectVerificationResult(bool success, int statusCode, string reason, Guid correlationId,
        Guid tenantId = default, Guid connectionId = default, Guid credentialReference = default, long credentialVersion = 0,
        byte[]? body = null, string? eventId = null, int schemaVersion = 0)
    {
        Success=success; StatusCode=statusCode; Reason=reason; CorrelationId=correlationId;
        TenantId=tenantId; ConnectionId=connectionId; CredentialReference=credentialReference; CredentialVersion=credentialVersion;
        this.body=body?.ToArray(); EventId=eventId; SchemaVersion=schemaVersion;
    }
    internal bool Success { get; }
    internal int StatusCode { get; }
    internal string Reason { get; }
    internal Guid CorrelationId { get; }
    internal Guid TenantId { get; }
    internal Guid ConnectionId { get; }
    internal Guid CredentialReference { get; }
    internal long CredentialVersion { get; }
    internal byte[]? Body => body?.ToArray();
    internal string? EventId { get; }
    internal int SchemaVersion { get; }
    public override string ToString() => $"DirectVerificationResult {{ Success = {Success}, StatusCode = {StatusCode}, Reason = {Reason}, CorrelationId = {CorrelationId} }}";
}

// One fixed, bounded global budget: no untrusted input creates partitions.
internal sealed class DirectEventRateLimiter
{
    private readonly object gate = new();
    private readonly int limit;
    private readonly long intervalTicks;
    private long window = Stopwatch.GetTimestamp();
    private int count;
    internal DirectEventRateLimiter(int limit, TimeSpan interval)
    {
        if (limit <= 0 || interval <= TimeSpan.Zero || interval.TotalSeconds > long.MaxValue / (double)Stopwatch.Frequency)
            throw new ArgumentOutOfRangeException(nameof(limit));
        this.limit = limit;
        intervalTicks = Math.Max(1, (long)(interval.TotalSeconds * Stopwatch.Frequency));
    }
    internal static DirectEventRateLimiter? FromConfiguration(IConfiguration configuration)
    {
        if (!int.TryParse(configuration["DirectEvents:RateLimit:Requests"], NumberStyles.None, CultureInfo.InvariantCulture, out var requests) || requests <= 0 ||
            !int.TryParse(configuration["DirectEvents:RateLimit:WindowSeconds"], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
            return null;
        return new DirectEventRateLimiter(requests, TimeSpan.FromSeconds(seconds));
    }
    internal bool TryAcquire()
    {
        lock (gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (now - window >= intervalTicks) { window = now; count = 0; }
            if (count >= limit) return false;
            count++;
            return true;
        }
    }
}

internal sealed class DirectEventVerifier(IDirectEventBindingResolver resolver, DirectEventRateLimiter limiter)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal Task<DirectVerificationResult> VerifyAsync(DirectRequest request, CancellationToken ct) => VerifyCoreAsync(request,true,ct);
    // HTTP ingress must consume the same singleton limiter before reading its body.
    internal Task<DirectVerificationResult> VerifyAfterRateLimitAsync(DirectRequest request, CancellationToken ct) => VerifyCoreAsync(request,false,ct);
    private async Task<DirectVerificationResult> VerifyCoreAsync(DirectRequest request, bool acquireLimit, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        DirectVerificationResult Fail(int code, string reason) => new(false, code, reason, correlation);
        if (resolver is null || limiter is null) return Fail(503, "INGEST_UNAVAILABLE");
        if (acquireLimit && !limiter.TryAcquire()) return Fail(429, "RATE_LIMITED");
        if (request.Body.Length > 262144) return Fail(413, "PAYLOAD_TOO_LARGE");
        // Own exactly the authenticated bytes and header values before any async boundary.
        request = request with
        {
            Body = request.Body.ToArray(),
            Headers = request.Headers.ToDictionary(h => h.Key, h => h.Value?.ToArray()!, StringComparer.Ordinal)
        };
        if (!string.Equals(request.ContentType, "application/cloudevents+json", StringComparison.OrdinalIgnoreCase) ||
            (request.ContentEncoding is not null && !string.Equals(request.ContentEncoding, "identity", StringComparison.OrdinalIgnoreCase)))
            return Fail(415, "CONTENT_TYPE_UNSUPPORTED");
        if (request.Method != "POST" || request.RawTarget != "/api/v1/integrations/direct-events" ||
            !One(request.Headers, "X-Connection-Id", out var connection) || !Guid.TryParseExact(connection, "D", out var id) || connection != id.ToString("D") ||
            !One(request.Headers, "X-Webhook-Key-Id", out var keyId) || !Chars(keyId, 64, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            !One(request.Headers, "X-Event-Id", out var eventId) || !Chars(eventId, 128, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':') ||
            !One(request.Headers, "X-Event-Schema-Version", out var version) || !Number(version, 9, false) ||
            !One(request.Headers, "X-Event-Timestamp", out var timestamp) || !Number(timestamp, 19, true) ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            !One(request.Headers, "X-Event-Signature", out var signature) || signature.Length != 67 || !signature.StartsWith("v1=", StringComparison.Ordinal) ||
            signature.AsSpan(3).ContainsAnyExcept("0123456789abcdef")) return Fail(400, "WEBHOOK_HEADER_INVALID");
        if (Math.Abs((decimal)seconds - request.Now) > 300) return Fail(401, "WEBHOOK_TIMESTAMP_INVALID");
        DirectBindingResult binding;
        try { binding = await resolver.ResolveAsync(id, keyId, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Fail(503, "INGEST_UNAVAILABLE"); }
        if (binding.Status == DirectBindingStatus.Unavailable) return Fail(503, "INGEST_UNAVAILABLE");
        if (binding.Status != DirectBindingStatus.Found || binding.TenantId == Guid.Empty || binding.ConnectionId != id ||
            binding.CredentialReference == Guid.Empty || binding.CredentialVersion <= 0 || binding.Key is null ||
            !DirectEventRequest.Verify(request.Method, request.RawTarget, request.ContentType, request.ContentEncoding, request.Headers, request.Body, binding.Key, request.Now))
            return Fail(401, "WEBHOOK_AUTH_INVALID");
        try
        {
            if (request.Body.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return Fail(400, "EVENT_SCHEMA_INVALID");
            StrictUtf8.GetCharCount(request.Body);
        }
        catch (DecoderFallbackException) { return Fail(400, "EVENT_SCHEMA_INVALID"); }
        return new(true, 200, "OK", correlation, binding.TenantId, binding.ConnectionId, binding.CredentialReference, binding.CredentialVersion, request.Body, eventId, int.Parse(version, CultureInfo.InvariantCulture));
    }
    private static bool One(IReadOnlyDictionary<string, string[]> headers, string name, out string value)
    {
        value = string.Empty; var found = false;
        foreach (var header in headers)
        {
            if (!string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || header.Value is null || header.Value.Length != 1 || header.Value[0] is null) return false;
            found = true; value = header.Value[0];
        }
        return found;
    }
    private static bool Number(string value, int max, bool allowZero) => value.Length > 0 && value.Length <= max &&
        (value[0] != '0' || (allowZero && value.Length == 1)) && value.All(char.IsAsciiDigit);
    private static bool Chars(string value, int max, Func<char, bool> allowed) => value.Length > 0 && value.Length <= max && value.All(allowed);
}
