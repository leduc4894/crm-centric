using System.Data;
using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed record PrimaryIssuerObservationSubject(Guid Installation,Guid Generation,string Issuer,string Audience,string Gate,string[] Scopes,byte[] Evidence,long SampleStarted,long RemainingMicros)
{
    internal TimeSpan Remaining=>TimeSpan.FromMicroseconds(RemainingMicros)-Stopwatch.GetElapsedTime(SampleStarted);
}
internal sealed class PrimaryIssuerObservationGrant : IDisposable
{
    private readonly Guid id=Guid.NewGuid();
    private readonly byte[] capability=RandomNumberGenerator.GetBytes(32);
    private readonly string role,appRole;
    private readonly byte[] peer;
    private PrimaryIssuerObservationGrant(string role,string appRole,byte[] peer)
    { this.role=role; this.appRole=appRole; this.peer=peer.ToArray(); }

    internal static async Task<PrimaryIssuerObservationGrant?> EnrollAsync(NpgsqlConnection owner,Guid tenant,Guid installation,Guid generation,
        Guid work,long lease,string role,string appRole,byte[] peer,CancellationToken ct)
    {
        if (peer.Length!=32) return null;
        var grant=new PrimaryIssuerObservationGrant(role,appRole,peer);
        try
        {
            if (await PreparedIssuerBindings.RegisterAsync(owner,tenant,installation,generation,work,lease,grant.id,ct,grant)) return grant;
            grant.Dispose(); return null;
        }
        catch { grant.Dispose(); throw; }
    }

    internal async Task<bool> SaveAsync(NpgsqlConnection owner,NpgsqlTransaction tx,Guid tenant,Guid installation,Guid work,long lease,
        Guid generation,string primaryAudience,CancellationToken ct)
    {
        await DatabaseRoleGrants.ValidateIssuerObservationAsync(owner,tx,role,appRole,false,ct);
        await using var save=new NpgsqlCommand("""
            INSERT INTO platform.primary_issuer_observation_grants(id,tenant,installation,work,lease,generation,login_oid,login_name,peer,cap_hash,evidence,expires_at)
              SELECT $1,$2,$3,$4,$5,$6,r.oid,r.rolname,$7,$8,p.digest,least(p.deadline,clock_timestamp()+interval '60 seconds')
              FROM platform.primary_issuer_observation_snapshot($2,$3,$4,$5,$6,$7) p,pg_roles r
              WHERE p.audience=$9 AND r.rolname=$10 AND p.deadline>clock_timestamp()
            """,owner,tx);
        foreach (object value in new object[]{id,tenant,installation,work,lease,generation,peer,SHA256.HashData(capability),primaryAudience,role})
            save.Parameters.Add(new NpgsqlParameter {Value=value});
        return await save.ExecuteNonQueryAsync(ct)==1;
    }

    internal async Task<PrimaryIssuerObservationSubject> ReadAsync(NpgsqlConnection executor,SslStream tls,IReadOnlyCollection<X509Certificate2> roots,CancellationToken ct)
    {
        BootstrapProcessingException Denied()=>new("INSTALL_ISSUER_OBSERVATION_DENIED",id,new InvalidOperationException());
        var identity=IssuerAuthorityLeaseReader.VerifyPeer(id,tls,roots);
        try
        {
            await using var tx=await executor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await DatabaseRoleGrants.ValidateIssuerObservationAsync(executor,tx,role,appRole,true,ct);
            await using (var safe=new NpgsqlCommand("SELECT current_setting('log_parameter_max_length')='0' AND current_setting('log_parameter_max_length_on_error')='0'",executor,tx))
                if (await safe.ExecuteScalarAsync(ct) is not true) throw Denied();
            await using var command=new NpgsqlCommand("SELECT * FROM platform.read_primary_issuer_observation($1,$2,$3)",executor,tx);
            foreach (object value in new object[]{id,capability,Convert.FromHexString(identity.CertificateSha256)})
                command.Parameters.Add(new NpgsqlParameter {Value=value});
            var started=Stopwatch.GetTimestamp();
            PrimaryIssuerObservationSubject result;
            await using (var rows=await command.ExecuteReaderAsync(ct))
            {
                if (!await rows.ReadAsync(ct)) throw Denied();
                result=new(rows.GetGuid(0),rows.GetGuid(1),rows.GetString(2),rows.GetString(3),rows.GetString(4),rows.GetFieldValue<string[]>(5),rows.GetFieldValue<byte[]>(6),started,rows.GetInt64(7));
                if (await rows.ReadAsync(ct)) throw Denied();
            }
            await tx.CommitAsync(ct);
            IssuerAuthorityLeaseReader.VerifyPeer(id,tls,roots);
            if (result.Remaining<=TimeSpan.Zero) throw Denied();
            return result;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
        { throw new BootstrapProcessingException("INSTALL_ISSUER_OBSERVATION_UNAVAILABLE",id,error); }
    }
    internal Guid Correlation=>id;
    public void Dispose()=>CryptographicOperations.ZeroMemory(capability);
}
