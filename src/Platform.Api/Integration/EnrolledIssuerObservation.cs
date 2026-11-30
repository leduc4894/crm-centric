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
        => await ObserveSubjectsAsync(grant,reader,peer,roots,[token],false,ct);

    internal Task ObserveCompleteAsync(PrimaryIssuerObservationGrant grant,NpgsqlConnection reader,SslStream peer,IReadOnlyCollection<X509Certificate2> roots,
        IReadOnlyList<string> tokens,CancellationToken ct)=>ObserveSubjectsAsync(grant,reader,peer,roots,tokens,true,ct);

    private async Task ObserveSubjectsAsync(PrimaryIssuerObservationGrant grant,NpgsqlConnection reader,SslStream peer,IReadOnlyCollection<X509Certificate2> roots,
        IReadOnlyList<string> tokens,bool all,CancellationToken ct)
    {
        BootstrapProcessingException Denied()=>new("INSTALL_ISSUER_OBSERVATION_DENIED",grant.Correlation,new InvalidOperationException());
        if (tokens.Count is <1 or >128) throw Denied();
        var supplied=tokens.ToArray();
        var before=await grant.ReadSubjectsAsync(reader,peer,roots,all,ct);
        if (before.Count!=supplied.Length || before.Any(s=>s.Issuer!=issuer || s.Gate!=gate)) throw Denied();
        var started=Stopwatch.GetTimestamp();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget=before.Min(s=>s.Remaining);
        if (budget<=TimeSpan.Zero) throw Denied();
        deadline.CancelAfter(budget<TimeSpan.FromSeconds(5) ? budget : TimeSpan.FromSeconds(5));
        var earliestExpiry=DateTimeOffset.MaxValue;
        try
        {
            for (var i=0;i<before.Count;i++)
            {
                var subject=before[i];
                var expiry=await PreparedIssuerTokenObservation.ObserveAsync(subject.Installation,subject.Generation,issuer,subject.Audience,gate,
                    subject.Scopes,supplied[i],keys,live,secret,grant.Correlation,deadline.Token);
                if (expiry<earliestExpiry) earliestExpiry=expiry;
            }
            var after=await grant.ReadSubjectsAsync(reader,peer,roots,all,deadline.Token);
            if (before.Count!=after.Count || !CryptographicOperations.FixedTimeEquals(before[0].Evidence,after[0].Evidence) ||
                Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(5) || earliestExpiry<=DateTimeOffset.UtcNow) throw Denied();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { throw Denied(); }
    }
    public void Dispose() { CryptographicOperations.ZeroMemory(secret); keys.Dispose(); live.Dispose(); }
}
