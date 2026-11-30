using Platform.Infrastructure.Integration;

namespace Integration.Fixtures;

internal sealed record VaultReplayWitness(VaultKv2SecretStore Store,Guid PrimaryCluster,Guid IndependentCluster,string PrimaryPin,string IndependentPin);

internal static class PairedVaultReplayFixture
{
    // The witness claim is irrevocable even if the primary write, clock check or response is lost.
    // Store identities are pinned by an external operator; different IDs alone do not prove independent custody.
    internal static async Task<VaultReplayTimeEvidence?> ReserveWitnessedAuthorizationCheckAsync(this VaultKv2SecretStore primary,VaultReplayWitness witness,
        Guid receiver,Guid check,CancellationToken ct)
    {
        if (witness.PrimaryCluster==Guid.Empty || witness.IndependentCluster==Guid.Empty ||
            witness.PrimaryCluster==witness.IndependentCluster || receiver==Guid.Empty || check==Guid.Empty) return null;
        async Task<bool> ProfilesMatch() =>
            await primary.ReadProviderIdentityAsync(ct)==(witness.PrimaryCluster,witness.PrimaryPin) &&
            await witness.Store.ReadProviderIdentityAsync(ct)==(witness.IndependentCluster,witness.IndependentPin) &&
            await primary.ReplayPolicyIsSafeAsync(receiver,check,ct) && await witness.Store.ReplayPolicyIsSafeAsync(receiver,check,ct);
        if (!await ProfilesMatch() || await witness.Store.ReserveAuthorizationCheckAsync(receiver,check,ct)!=VaultCreateResult.Created)
            return null;
        var evidence=await primary.ReserveAuthorizationCheckWithTimeAsync(receiver,check,ct);
        return evidence is not null && await ProfilesMatch() ? evidence : null;
    }
}
