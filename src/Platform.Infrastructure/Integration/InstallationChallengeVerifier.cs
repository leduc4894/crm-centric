using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Platform.Infrastructure.Integration;

internal sealed record InstallationChallengeBinding(string ModuleId,Guid ChallengeId,Guid InstallationId,string ManifestHash,string Nonce,long IssuedAt,long ExpiresAt)
{
    public override string ToString() => nameof(InstallationChallengeBinding);
}

// Pure cryptographic verification only. The caller must obtain the secret from
// the provider and atomically consume the challenge under current trust and
// approval before activation; this method does not provide replay protection.
internal static class InstallationChallengeVerifier
{
    internal static bool Verify(ReadOnlyMemory<byte> response,ReadOnlySpan<byte> key,InstallationChallengeBinding binding,long now)
    {
        if (response.Length is <1 or >4096 || key.Length!=32 || binding.ChallengeId==Guid.Empty || binding.InstallationId==Guid.Empty ||
            !ValidModule(binding.ModuleId) || !ValidHash(binding.ManifestHash) || !Decode32(binding.Nonce,out _) ||
            binding.IssuedAt<=0 || binding.ExpiresAt<=binding.IssuedAt || binding.ExpiresAt-binding.IssuedAt>120 ||
            now<binding.IssuedAt || now>=binding.ExpiresAt) return false;
        try
        {
            using var document=JsonDocument.Parse(response,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
            var root=document.RootElement;
            if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=7) return false;
            string challenge=root.GetProperty("challengeId").GetString()!;
            string installation=root.GetProperty("installationId").GetString()!;
            string hash=root.GetProperty("manifestHash").GetString()!;
            string source=root.GetProperty("source").GetString()!;
            string nonce=root.GetProperty("nonce").GetString()!;
            string signature=root.GetProperty("signature").GetString()!;
            if (!root.GetProperty("expiresAt").TryGetInt64(out var expiry) ||
                challenge!=binding.ChallengeId.ToString("D") || installation!=binding.InstallationId.ToString("D") ||
                hash!=binding.ManifestHash || source!=$"/modules/{binding.ModuleId}/installations/{installation}" ||
                nonce!=binding.Nonce || expiry!=binding.ExpiresAt || !Decode32(signature,out var supplied)) return false;
            var framed=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{challenge}\n{installation}\n{hash}\n{source}\n{nonce}\n{expiry.ToString(CultureInfo.InvariantCulture)}\n";
            var mac=HMACSHA256.HashData(key,Encoding.ASCII.GetBytes(framed));
            try { return CryptographicOperations.FixedTimeEquals(mac,supplied); }
            finally { CryptographicOperations.ZeroMemory(mac); }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return false; }
    }

    internal static bool Decode32(string? value,out byte[] decoded)
    {
        decoded=new byte[32];
        return value is { Length:43 } && Base64Url.IsValid(value) && Base64Url.TryDecodeFromChars(value,decoded,out var written) &&
            written==32 && Base64Url.EncodeToString(decoded)==value;
    }

    internal static bool ValidHash(string? value) => value is { Length:64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool ValidModule(string? value)
    {
        if (value is null || value.Length is <3 or >128) return false;
        var parts=value.Split('.');
        return parts.Length>=2 && parts[0].Length>0 && parts[0].All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9') &&
            parts.Skip(1).All(part => part.Length>0 && part.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'));
    }
}
