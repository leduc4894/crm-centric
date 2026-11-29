using System.Text.Json;

namespace Platform.Infrastructure.Integration;

// Serializes a committed challenge only. Sending it requires a separately
// authorized, origin-bound transport; this type does not activate anything.
internal static class InstallationChallengeRequest
{
    internal static byte[] Serialize(IssuedInstallationChallenge challenge)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        if (challenge.ChallengeId==Guid.Empty || challenge.InstallationId==Guid.Empty ||
            !InstallationChallengeVerifier.ValidModule(challenge.ModuleId) ||
            !InstallationChallengeVerifier.ValidHash(challenge.ManifestHash) ||
            !InstallationChallengeVerifier.Decode32(challenge.Nonce,out _) ||
            challenge.IssuedAt<=0 || challenge.ExpiresAt<=challenge.IssuedAt || challenge.ExpiresAt-challenge.IssuedAt>120)
            throw new ArgumentException("INSTALL_CHALLENGE_INVALID",nameof(challenge));
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            challengeId=challenge.ChallengeId.ToString("D"),
            installationId=challenge.InstallationId.ToString("D"),
            manifestHash=challenge.ManifestHash,
            source=$"/modules/{challenge.ModuleId}/installations/{challenge.InstallationId:D}",
            nonce=challenge.Nonce,
            expiresAt=challenge.ExpiresAt
        });
    }
}
