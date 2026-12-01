using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integrations;

internal sealed record InstallationChallenge(Guid TenantId, Guid InstallationId, Guid ChallengeId,
    string Source, string KeyId, string Origin, string ManifestHash, string Nonce, long IssuedAt, long ExpiresAt)
{
    internal string? Validate(long now)
    {
        if (IssuedAt < 0 || ExpiresAt < 300 || ExpiresAt - 300 != IssuedAt ||
            !Regex.IsMatch(Source, @"\A/modules/[a-z0-9]+(?:\.[a-z0-9-]+)+/installations/" + InstallationId + @"\z") ||
            !Regex.IsMatch(KeyId, @"\A[A-Za-z0-9_-]{1,64}\z") ||
            !Regex.IsMatch(Origin, @"\Ahttps://(?:[a-z0-9.-]+|\[[a-f0-9:]+\])(?::[0-9]+)?\z") ||
            !Uri.TryCreate(Origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            EndpointPolicy.CanonicalOrigin(uri) != Origin || !IsDigest(ManifestHash) || !IsDigest(Nonce))
            return "CHALLENGE_BINDING_INVALID";
        if (now < IssuedAt || now >= ExpiresAt) return "CHALLENGE_EXPIRED";
        return null;
    }

    internal string? Verify(ReadOnlyMemory<byte> response, ReadOnlySpan<byte> key, long now)
    {
        if (Validate(now) is { } reason) return reason;
        if (key.Length < 32) return "CHALLENGE_BINDING_INVALID";
        var reasonCode = ReadProof(response, out var supplied);
        if (reasonCode != null) return reasonCode;
        return CryptographicOperations.FixedTimeEquals(ExpectedProof(key), supplied!) ? null : "CHALLENGE_PROOF_INVALID";
    }

    internal string? ReadProof(ReadOnlyMemory<byte> response, out byte[]? result)
    {
        result = null;
        if (response.Length > 4096) return "CHALLENGE_RESPONSE_INVALID";

        string? id = null, proof = null;
        try
        {
            using var parsed = JsonDocument.Parse(response);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) return "CHALLENGE_RESPONSE_INVALID";
            foreach (var field in parsed.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String) return "CHALLENGE_RESPONSE_INVALID";
                if (field.NameEquals("challengeId"u8) && id is null) id = field.Value.GetString();
                else if (field.NameEquals("proof"u8) && proof is null) proof = field.Value.GetString();
                else return "CHALLENGE_RESPONSE_INVALID";
            }
        }
        catch (JsonException) { return "CHALLENGE_RESPONSE_INVALID"; }
        catch (InvalidOperationException) { return "CHALLENGE_RESPONSE_INVALID"; }
        if (!Guid.TryParseExact(id, "D", out var suppliedId) || suppliedId.ToString() != id || !IsDigest(proof))
            return "CHALLENGE_RESPONSE_INVALID";
        if (suppliedId != ChallengeId) return "CHALLENGE_PROOF_INVALID";

        result = Convert.FromHexString(proof!);
        return null;
    }

    internal byte[] ExpectedProof(ReadOnlySpan<byte> key)
    {
        var frame = FormattableString.Invariant($"crm-install-proof-v1\n{TenantId}\n{InstallationId}\n{ChallengeId}\n{Source}\n{KeyId}\n{Origin}\n{ManifestHash}\n{Nonce}\n{IssuedAt}\n{ExpiresAt}\n");
        return HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(frame));
    }

    internal static byte[] AttemptTicket(Guid operation, Guid fence, ReadOnlySpan<byte> proof)
    {
        // Keep raw peer HMACs out of SQL parameters. Each database preimage is specific to one reservation.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes($"crm-install-attempt-v1\n{operation:D}\n{fence:D}\n"));
        hash.AppendData(proof);
        return hash.GetHashAndReset();
    }

    private static bool IsDigest(string? text) =>
        text is { Length: 64 } && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
