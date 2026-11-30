using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Npgsql;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

// Trusted authority composition owns the introspection credential. The worker presents only its TLS connection and token.
internal sealed class EnrolledIssuerObservation : IDisposable
{
    private readonly string issuer,gate;
    private readonly byte[] secret;
    private readonly IntegrationJwksClient keys;
    private readonly IntegrationIntrospectionClient live;
    internal EnrolledIssuerObservation(string origin,string realm,string gate,ReadOnlyMemory<byte> secret,IReadOnlyCollection<IPNetwork> networks)
        :this(origin,realm,gate,secret,networks,null,null) { }
    internal static EnrolledIssuerObservation ForFixture(string origin,string realm,string gate,ReadOnlyMemory<byte> secret,
        IReadOnlyCollection<IPNetwork> networks,Uri bridge,X509Certificate2 root)=>new(origin,realm,gate,secret,networks,bridge,root);

    private EnrolledIssuerObservation(string origin,string realm,string gate,ReadOnlyMemory<byte> secret,IReadOnlyCollection<IPNetwork> networks,
        Uri? bridge,X509Certificate2? root)
    {
        if (!Uri.TryCreate(origin,UriKind.Absolute,out var uri) || InstallationManifestProjection.Origin(uri)!=origin ||
            realm is "." or ".." || !Regex.IsMatch(realm,"\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(gate) || gate.Length>512 || gate.Any(char.IsControl) || secret.Length is <1 or >4096)
            throw new ArgumentException("INSTALL_ISSUER_CONFIGURATION_INVALID");
        issuer=origin+"/realms/"+realm; this.gate=gate;
        var transportOrigin=bridge?.GetLeftPart(UriPartial.Authority) ?? origin;
        var prefix=transportOrigin+"/realms/"+realm+"/protocol/openid-connect/";
        keys=new(new Uri(prefix+"certs"),[transportOrigin],networks,Dns.GetHostAddressesAsync,root);
        live=new(new Uri(prefix+"token/introspect"),[transportOrigin],networks,Dns.GetHostAddressesAsync,root);
        this.secret=secret.ToArray();
    }

    internal async Task ObserveAsync(PrimaryIssuerObservationGrant grant,NpgsqlConnection reader,SslStream peer,IReadOnlyCollection<X509Certificate2> roots,
        string token,CancellationToken ct)
    {
        BootstrapProcessingException Denied()=>new("INSTALL_ISSUER_OBSERVATION_DENIED",grant.Correlation,new InvalidOperationException());
        var before=await grant.ReadAsync(reader,peer,roots,ct);
        if (before.Issuer!=issuer || before.Gate!=gate) throw Denied();
        var started=Stopwatch.GetTimestamp();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget=before.Remaining;
        if (budget<=TimeSpan.Zero) throw Denied();
        deadline.CancelAfter(budget);
        DateTimeOffset expiry;
        try { expiry=await PreparedIssuerTokenObservation.ObserveAsync(before.Installation,before.Generation,issuer,before.Audience,gate,
            before.Scopes,token,keys,live,secret,grant.Correlation,deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { throw Denied(); }
        var after=await grant.ReadAsync(reader,peer,roots,ct);
        if (!CryptographicOperations.FixedTimeEquals(before.Evidence,after.Evidence) ||
            Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(5) || expiry<=DateTimeOffset.UtcNow) throw Denied();
    }
    public void Dispose() { CryptographicOperations.ZeroMemory(secret); keys.Dispose(); live.Dispose(); }
}
