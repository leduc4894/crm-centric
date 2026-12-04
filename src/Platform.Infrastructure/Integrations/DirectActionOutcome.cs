using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corvus.Text.Json.Validator;

namespace Platform.Infrastructure.Integrations;

// Status alone is never proof that a receiver committed an effect.
internal static class DirectActionOutcome
{
    private static readonly JsonSchema.Options Offline = new(allowFileSystemAndHttpResolution: false);

    internal static string Classify(int status, string completionGuarantee, byte[] schemaBytes, byte[] response, bool priorPotentiallySent)
    {
        if (status is 200 or 201 && completionGuarantee == "synchronous_effect" && Validate(schemaBytes, response))
            return "succeeded";
        if (status is >= 400 and < 500 && status != 429) return priorPotentiallySent ? "outcome_unknown" : "terminal_failed";
        return "outcome_unknown";
    }

    // firstPermit anchors both the 24-hour retry horizon and the receiver's attested retention.
    // The caller must persist the chosen delay and preserve the original action ID and ciphertext.
    internal static TimeSpan? RetryDelay(string guarantee, int status, int attempt, DateTimeOffset firstPermit,
        DateTimeOffset now, int retentionSeconds, double random, TimeSpan? retryAfter)
    {
        if (guarantee != "receiver_idempotent" || status != 0 && status != 429 && status is not (>= 500 and <= 599) ||
            attempt is < 1 or >= 5 || retentionSeconds < 86400 || random is < 0 or > 1 || double.IsNaN(random) || now < firstPermit)
            return null;
        var maxSeconds = Math.Min(300, Math.Pow(2, attempt - 1));
        var delay = TimeSpan.FromSeconds(random * maxSeconds);
        if (retryAfter.HasValue && retryAfter.Value > delay)
            delay = TimeSpan.FromSeconds(Math.Clamp(retryAfter.Value.TotalSeconds, 0, 300));
        var expiry = firstPermit.AddSeconds(Math.Min(86400, retentionSeconds));
        // The complete network timeout must fit inside the deduplication guarantee window.
        return now + delay + TimeSpan.FromSeconds(10) <= expiry ? delay : null;
    }

    // Permanent receiver tombstones make wall-clock time irrelevant to deduplication safety.
    // The database, not the worker clock, decides whether the policy horizon remains open.
    internal static TimeSpan? PermanentRetryDelay(int status, int attempt, double random, TimeSpan? retryAfter)
    {
        if (status != 0 && status != 429 && status is not (>= 500 and <= 599) ||
            attempt is < 1 or >= 5 || random is < 0 or > 1 || double.IsNaN(random)) return null;
        var delay = TimeSpan.FromSeconds(random * Math.Min(300, Math.Pow(2, attempt - 1)));
        return retryAfter.HasValue && retryAfter.Value > delay
            ? TimeSpan.FromSeconds(Math.Clamp(retryAfter.Value.TotalSeconds, 0, 300)) : delay;
    }

    internal static bool Validate(byte[] schemaBytes, byte[] body)
    {
        if (schemaBytes is null || body is null || body.Length > 256 * 1024 || !DirectEventSchemaPolicy.IsValid(schemaBytes, "/action")) return false;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
            var uri = "https://contracts.invalid/direct-action/" + Convert.ToHexStringLower(SHA256.HashData(schemaBytes)) + ".json";
            return JsonSchema.FromText(Encoding.UTF8.GetString(schemaBytes), uri, Offline).Validate(body);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or UriFormatException or FormatException)
        { return false; }
    }
}
