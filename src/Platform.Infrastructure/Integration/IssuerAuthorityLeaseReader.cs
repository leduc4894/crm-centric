using System.Data;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed class IssuerAuthorityRequest
{
    internal Guid Tenant { get; }
    internal Guid Installation { get; }
    internal Guid Work { get; }
    internal long Lease { get; }
    internal Guid Correlation { get; }
    private IssuerAuthorityRequest(Guid tenant, Guid installation, Guid work, long lease, Guid correlation)
    { Tenant=tenant; Installation=installation; Work=work; Lease=lease; Correlation=correlation; }

    internal static IssuerAuthorityRequest Parse(ReadOnlyMemory<byte> body)
    {
        var correlation = Guid.NewGuid();
        BootstrapProcessingException Invalid() => new("INSTALL_ISSUER_REQUEST_INVALID",correlation,new InvalidDataException());
        if (body.Length is <1 or >2048) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(body,new JsonDocumentOptions { AllowDuplicateProperties=false, MaxDepth=2 });
            var root = document.RootElement;
            Guid Id(string name)
            {
                var value = root.GetProperty(name);
                if (value.ValueKind != JsonValueKind.String || !value.TryGetGuid(out var id) ||
                    id == Guid.Empty || !value.ValueEquals(id.ToString("D"))) throw Invalid();
                return id;
            }
            correlation = Id("correlationId");
            if (root.GetPropertyCount()!=6 || !root.GetProperty("operation").ValueEquals("prepare") ||
                !root.GetProperty("leaseToken").TryGetInt64(out var lease) || lease<1) throw Invalid();
            return new(Id("tenantId"),Id("installationId"),Id("workId"),lease,correlation);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { throw Invalid(); }
    }
}

internal sealed record IssuerAuthorityLeaseEvidence(string ActorIssuer,string ActorSubject,long ApprovalRevision,long TrustRevision,Guid ClaimCorrelation)
{
    public override string ToString() => nameof(IssuerAuthorityLeaseEvidence);
}

// An authenticated lease lookup only. This result is not authorization to issue credentials.
internal static class IssuerAuthorityLeaseReader
{
    internal static IntegrationReceiverCertificateEvidence VerifyPeer(IssuerAuthorityRequest request,SslStream server,IReadOnlyCollection<X509Certificate2> trustedRoots)
        => VerifyPeer(request.Correlation,server,trustedRoots);

    internal static IntegrationReceiverCertificateEvidence VerifyPeer(Guid correlation,SslStream server,IReadOnlyCollection<X509Certificate2> trustedRoots)
    {
        BootstrapProcessingException Denied(string reason) => new(reason,correlation,new InvalidOperationException());
        if (!server.IsAuthenticated || !server.IsServer || !server.IsMutuallyAuthenticated ||
            server.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) || server.RemoteCertificate is not X509Certificate2 peer)
            throw Denied("INSTALL_ISSUER_PEER_INVALID");
        var identity = IntegrationReceiverCertificateVerifier.VerifyChain(peer,trustedRoots,DateTimeOffset.UtcNow);
        if (identity is null) throw Denied("INSTALL_ISSUER_PEER_INVALID");

        return identity;
    }

    internal static async Task<IssuerAuthorityLeaseEvidence> ResolveAsync(NpgsqlConnection database,string role,string applicationRole,
        IssuerAuthorityRequest request,SslStream server,IReadOnlyCollection<X509Certificate2> trustedRoots,CancellationToken ct)
    {
        BootstrapProcessingException Denied(string reason) => new(reason,request.Correlation,new InvalidOperationException());
        var identity = VerifyPeer(request,server,trustedRoots);

        try
        {
            await using var tx = await database.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await DatabaseRoleGrants.ValidateIssuerAuthorityReaderAsync(database,tx,role,applicationRole,ct);
            await using var command = new NpgsqlCommand(
                "SELECT actor_issuer,actor_subject,approval_revision,trust_revision,correlation_id FROM platform.resolve_issuer_authority_lease($1,$2,$3,$4,$5)",database,tx);
            command.Parameters.Add(new NpgsqlParameter { Value=request.Tenant });
            command.Parameters.Add(new NpgsqlParameter { Value=request.Installation });
            command.Parameters.Add(new NpgsqlParameter { Value=request.Work });
            command.Parameters.Add(new NpgsqlParameter { Value=request.Lease });
            command.Parameters.Add(new NpgsqlParameter { Value=Convert.FromHexString(identity.CertificateSha256) });
            IssuerAuthorityLeaseEvidence evidence;
            await using (var rows=await command.ExecuteReaderAsync(ct))
            {
                if (!await rows.ReadAsync(ct)) throw Denied("INSTALL_ISSUER_LEASE_INVALID");
                evidence=new(rows.GetString(0),rows.GetString(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetGuid(4));
            }
            await tx.CommitAsync(ct);
            if (identity.ExpiresAt<=DateTimeOffset.UtcNow) throw Denied("INSTALL_ISSUER_PEER_INVALID");
            return evidence;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
        { throw Denied("INSTALL_ISSUER_AUTHORITY_UNAVAILABLE"); }
    }
}
