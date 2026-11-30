using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

internal sealed record InstallationPreflightPending(Guid Correlation,Guid Challenge,string Reason);

internal sealed class EnrolledInstallationPreflight : IDisposable
{
    internal sealed record Runtime(NpgsqlConnection ReceiverReader,NpgsqlConnection IssuerReader,IReadOnlyCollection<X509Certificate2> Roots,
        InstallationActivationHttpClient Http,VaultKv2SecretStore ScopedVault,EnrolledIssuerObservation Provider);

    private readonly Runtime runtime;
    private readonly ActivationChallengeDelegation receiver;
    private readonly PrimaryIssuerObservationGrant clients;
    private EnrolledInstallationPreflight(ActivationChallengeDelegation receiver,PrimaryIssuerObservationGrant clients,Runtime runtime)
    { this.receiver=receiver; this.clients=clients; this.runtime=runtime with { Roots=runtime.Roots.ToArray() }; }

    internal static async Task<EnrolledInstallationPreflight?> EnrollAsync(NpgsqlConnection owner,Guid tenant,Guid installation,Guid work,
        long lease,Guid generation,string receiverRole,string observerRole,string appRole,byte[] peer,Runtime runtime,CancellationToken ct)
    {
        if (receiverRole==observerRole) return null;
        var receiver=await ActivationChallengeDelegation.EnrollAsync(owner,tenant,installation,work,lease,generation,receiverRole,appRole,
            peer,ct,verifyResponse:true,sendChallenge:true,checkHealth:true,holdActivation:true);
        if (receiver is null) return null;
        try
        {
            var clients=await PrimaryIssuerObservationGrant.EnrollAsync(owner,tenant,installation,generation,work,lease,observerRole,appRole,peer,ct,complete:true);
            if (clients is not null) return new(receiver,clients,runtime);
            receiver.Dispose();
            return null;
        }
        catch { receiver.Dispose(); throw; }
    }

    // All observations belong to the same operator enrollment. Provider samples are sequential.
    // No successful observation provides the missing recovery or retirement barrier.
    internal async Task<InstallationPreflightPending> RunAsync(SslStream peer,IReadOnlyList<string> tokens,CancellationToken ct)
    {
        if (tokens.Count is <1 or >128) throw new BootstrapProcessingException("INSTALL_ISSUER_OBSERVATION_DENIED",clients.Correlation,new InvalidOperationException());
        var supplied=tokens.ToArray();
        var expected=await clients.ReadSubjectsAsync(runtime.IssuerReader,peer,runtime.Roots,true,ct);
        if (supplied.Length!=expected.Count)
            throw new BootstrapProcessingException("INSTALL_ISSUER_OBSERVATION_DENIED",clients.Correlation,new InvalidOperationException());
        var issued=await receiver.IssueAsync(runtime.ReceiverReader,peer,runtime.Roots,ct);
        using var answer=await receiver.SendChallengeAsync(runtime.ReceiverReader,peer,runtime.Roots,runtime.Http,issued,ct);
        await receiver.VerifyResponseAsync(runtime.ReceiverReader,peer,runtime.Roots,runtime.ScopedVault,issued,answer.Bytes,ct);
        await receiver.CheckHealthAsync(runtime.ReceiverReader,peer,runtime.Roots,runtime.Http,issued,ct);
        await runtime.Provider.ObserveCompleteAsync(clients,runtime.IssuerReader,peer,runtime.Roots,supplied,ct);
        return new(clients.Correlation,issued.ChallengeId,"INSTALL_ACTIVATION_BARRIERS_PENDING");
    }
    public void Dispose() { receiver.Dispose(); clients.Dispose(); }
}
