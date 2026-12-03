using Microsoft.Extensions.Configuration;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventIngressTests
{
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly Guid Connection = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string Signature = "v1=433fb927c95331e03de7cf9e93a84dd3bebd502785f0ec699ba377bc70dbb770";
    private static Dictionary<string, string[]> Headers() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["X-Connection-Id"] = [Connection.ToString("D")], ["X-Webhook-Key-Id"] = ["key_1"],
        ["X-Event-Timestamp"] = ["1700000000"], ["X-Event-Id"] = ["evt-1"],
        ["X-Event-Schema-Version"] = ["1"], ["X-Event-Signature"] = [Signature]
    };
    private static DirectRequest Request(Dictionary<string, string[]>? headers = null, byte[]? body = null, string target = "/api/v1/integrations/direct-events", string contentType = "application/cloudevents+json", string? encoding = null) =>
        new("POST", target, contentType, encoding, headers ?? Headers(), body ?? "{}"u8.ToArray(), 1700000000);

    private sealed class Binding : IDirectEventBindingResolver
    {
        public int Calls { get; private set; }
        public DirectBindingResult Result { get; set; } = new(DirectBindingStatus.Found, Tenant, Connection, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), 1, Key);
        public Task<DirectBindingResult> ResolveAsync(Guid connection, string keyId, CancellationToken ct) { Calls++; return Task.FromResult(Result); }
    }

    private sealed class BarrierBinding : IDirectEventBindingResolver
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => started.Task;
        public void Release() => release.TrySetResult();
        public async Task<DirectBindingResult> ResolveAsync(Guid connection, string keyId, CancellationToken ct)
        {
            started.TrySetResult(); await release.Task.WaitAsync(ct);
            return new(DirectBindingStatus.Found, Tenant, Connection, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), 1, Key);
        }
    }

    [Fact]
    public async Task Authenticated_body_and_headers_are_snapshotted_before_resolver_await()
    {
        var binding = new BarrierBinding(); var verifier = new DirectEventVerifier(binding, new DirectEventRateLimiter(2, TimeSpan.FromMinutes(1)));
        var body = "{}"u8.ToArray(); var headers = Headers();
        var pending = verifier.VerifyAsync(Request(headers, body), default);
        await binding.Started.WaitAsync(TimeSpan.FromSeconds(5));
        headers["X-Event-Id"][0] = "tampered"; headers["X-Event-Schema-Version"][0] = "2"; body[1] = (byte)'x';
        binding.Release();
        var result = await pending;
        Assert.True(result.Success); Assert.Equal("{}"u8.ToArray(), result.Body);
        Assert.Equal("evt-1", result.EventId); Assert.Equal(1, result.SchemaVersion);
    }

    [Fact]
    public async Task Known_signature_vector_and_tampering()
    {
        var binding = new Binding();
        var verifier = new DirectEventVerifier(binding, new DirectEventRateLimiter(20, TimeSpan.FromMinutes(1)));
        var good = await verifier.VerifyAsync(Request(), default);
        Assert.True(good.Success); Assert.Equal(Tenant, good.TenantId); Assert.Equal(Connection, good.ConnectionId);
        var bad = await verifier.VerifyAsync(Request(body: "{ }"u8.ToArray()), default);
        Assert.Equal("WEBHOOK_AUTH_INVALID", bad.Reason); Assert.Equal(401, bad.StatusCode);
    }

    [Fact]
    public async Task Unknown_binding_and_wrong_mac_have_same_public_error()
    {
        var binding = new Binding(); var verifier = new DirectEventVerifier(binding, new DirectEventRateLimiter(20, TimeSpan.FromMinutes(1)));
        var wrong = await verifier.VerifyAsync(Request(body: "{ }"u8.ToArray()), default);
        binding.Result = new(DirectBindingStatus.NotFound);
        var unknown = await verifier.VerifyAsync(Request(), default);
        Assert.Equal(wrong.StatusCode, unknown.StatusCode); Assert.Equal(wrong.Reason, unknown.Reason);
        Assert.NotEqual(Guid.Empty, unknown.CorrelationId); Assert.False(unknown.Success);
    }

    [Fact]
    public async Task Rate_limit_returns_429_before_schema_validation()
    {
        var binding = new Binding(); var verifier = new DirectEventVerifier(binding, new DirectEventRateLimiter(1, TimeSpan.FromMinutes(1)));
        await verifier.VerifyAsync(Request(), default);
        var limited = await verifier.VerifyAsync(Request(body: [0xff]), default);
        Assert.Equal(429, limited.StatusCode); Assert.Equal("RATE_LIMITED", limited.Reason); Assert.NotEqual(Guid.Empty, limited.CorrelationId);
        Assert.Equal(1, binding.Calls);
    }

    [Fact]
    public async Task Invalid_utf8_bom_encoding_and_oversize_are_rejected()
    {
        var verifier = new DirectEventVerifier(new Binding(), new DirectEventRateLimiter(20, TimeSpan.FromMinutes(1)));
        foreach (var body in new byte[][] { [0xef, 0xbb, 0xbf, 0x7b, 0x7d], [0xff] })
        {
            var headers = Headers();
            var prefix = System.Text.Encoding.UTF8.GetBytes($"crm-direct-webhook-v1\nPOST\n/api/v1/integrations/direct-events\n{Connection:D}\nkey_1\n1700000000\nevt-1\n1\n");
            var bytes = prefix.Concat(body).ToArray();
            headers["X-Event-Signature"] = ["v1=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(Key, bytes))];
            var result = await verifier.VerifyAsync(Request(headers, body), default);
            Assert.Equal("EVENT_SCHEMA_INVALID", result.Reason);
        }
        Assert.Equal(413, (await verifier.VerifyAsync(Request(body: new byte[262145]), default)).StatusCode);
        Assert.Equal(415, (await verifier.VerifyAsync(Request(encoding: "gzip"), default)).StatusCode);
    }

    [Fact]
    public async Task Timestamp_boundaries_are_inclusive_and_target_must_be_exact()
    {
        var verifier = new DirectEventVerifier(new Binding(), new DirectEventRateLimiter(20, TimeSpan.FromMinutes(1)));
        var original = Request();
        foreach (var offset in new long[] { -300, 300 })
            Assert.True((await verifier.VerifyAsync(original with { Now = original.Now + offset }, default)).Success);
        foreach (var offset in new long[] { -301, 301 })
            Assert.Equal("WEBHOOK_TIMESTAMP_INVALID", (await verifier.VerifyAsync(original with { Now = original.Now + offset }, default)).Reason);
        foreach (var target in new[] { "/api/v1/integrations/%64irect-events", "/api/v1/integrations/direct-events?x=1", "/api/v1/integrations//direct-events" })
            Assert.Equal(400, (await verifier.VerifyAsync(Request(target: target), default)).StatusCode);
    }

    [Fact]
    public async Task Duplicate_headers_are_rejected_before_binding()
    {
        var binding = new Binding(); var verifier = new DirectEventVerifier(binding, new DirectEventRateLimiter(10, TimeSpan.FromMinutes(1)));
        var headers = Headers(); headers["X-Event-Id"] = ["evt-1", "evt-1"];
        var result = await verifier.VerifyAsync(Request(headers), default);
        Assert.Equal(400, result.StatusCode); Assert.Equal("WEBHOOK_HEADER_INVALID", result.Reason); Assert.Equal(0, binding.Calls);
        var caseVariant = new Dictionary<string, string[]>(Headers(), StringComparer.Ordinal) { ["x-event-id"] = ["evt-1"] };
        result = await verifier.VerifyAsync(Request(caseVariant), default);
        Assert.Equal(400, result.StatusCode); Assert.Equal("WEBHOOK_HEADER_INVALID", result.Reason); Assert.Equal(0, binding.Calls);
    }

    [Fact]
    public async Task Raw_body_limit_accepts_exact_boundary_after_signature_verification()
    {
        var body = Enumerable.Repeat((byte)'x', 262144).ToArray(); var headers = Headers();
        var prefix = System.Text.Encoding.UTF8.GetBytes($"crm-direct-webhook-v1\nPOST\n/api/v1/integrations/direct-events\n{Connection:D}\nkey_1\n1700000000\nevt-1\n1\n");
        headers["X-Event-Signature"] = ["v1=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(Key, prefix.Concat(body).ToArray()))];
        var result = await new DirectEventVerifier(new Binding(), new DirectEventRateLimiter(5, TimeSpan.FromMinutes(1))).VerifyAsync(Request(headers, body), default);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task Missing_limiter_configuration_fails_closed()
    {
        var binding = new Binding();
        var result = await new DirectEventVerifier(binding, null!).VerifyAsync(Request(), default);
        Assert.Equal(503, result.StatusCode); Assert.Equal("INGEST_UNAVAILABLE", result.Reason);
        Assert.NotEqual(Guid.Empty, result.CorrelationId); Assert.Equal(0, binding.Calls);
        Assert.Throws<ArgumentOutOfRangeException>(() => new DirectEventRateLimiter(0, TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DirectEventRateLimiter(1, TimeSpan.Zero));
    }

    [Fact]
    public async Task Operator_rate_limit_configuration_is_required_and_bounded()
    {
        var missing = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Null(DirectEventRateLimiter.FromConfiguration(missing));
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DirectEvents:RateLimit:Requests"] = "1", ["DirectEvents:RateLimit:WindowSeconds"] = "60"
        }).Build();
        var verifier = new DirectEventVerifier(new Binding(), DirectEventRateLimiter.FromConfiguration(config)!);
        Assert.True((await verifier.VerifyAsync(Request(), default)).Success);
        Assert.Equal("RATE_LIMITED", (await verifier.VerifyAsync(Request(), default)).Reason);
        config["DirectEvents:RateLimit:Requests"] = "0";
        Assert.Null(DirectEventRateLimiter.FromConfiguration(config));
    }

    [Fact]
    public async Task Failed_result_contains_neither_secret_nor_raw_body()
    {
        const string sensitiveBody = "synthetic-private-payload";
        var binding = new Binding(); var verifier = new DirectEventVerifier(binding, new DirectEventRateLimiter(5, TimeSpan.FromMinutes(1)));
        var result = await verifier.VerifyAsync(Request(body: System.Text.Encoding.UTF8.GetBytes(sensitiveBody)), default);
        Assert.Equal("WEBHOOK_AUTH_INVALID", result.Reason); Assert.Null(result.Body);
        var representation = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.DoesNotContain(sensitiveBody, representation, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(Key), representation, StringComparison.Ordinal);
        Assert.DoesNotContain(Signature, representation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provider_outage_returns_503()
    {
        var binding = new Binding { Result = new(DirectBindingStatus.Unavailable) };
        var result = await new DirectEventVerifier(binding, new DirectEventRateLimiter(1, TimeSpan.FromMinutes(1))).VerifyAsync(Request(), default);
        Assert.Equal(503, result.StatusCode); Assert.Equal("INGEST_UNAVAILABLE", result.Reason); Assert.False(result.Success);
    }
}
