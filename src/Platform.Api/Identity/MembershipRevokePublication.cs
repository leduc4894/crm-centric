using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Platform.Api.Identity;

internal sealed record MembershipRevokeRequest(Guid Tenant, Guid Target, long Version, Guid RequestId)
{
    internal byte[] Content() => JsonSerializer.SerializeToUtf8Bytes(new { action="membership.revoke.other.v2", Tenant, Target, Version, RequestId });
    internal byte[] Digest() => SHA256.HashData(Content());
}

internal enum MembershipPublicationStatus { Confirmed, AccessDenied, Unverified }

internal sealed record MembershipPublicationResult(MembershipPublicationStatus Status, Guid Correlation)
{
    internal string Reason => Status switch
    {
        MembershipPublicationStatus.Confirmed => "MEMBERSHIP_REVOKE_CONFIRMED",
        MembershipPublicationStatus.AccessDenied => "MEMBERSHIP_REVOKE_ACCESS_DENIED",
        _ => "MEMBERSHIP_REVOKE_OUTCOME_UNVERIFIED"
    };
}

// Called only by a trusted authority after independent user and TLS authentication.
// An indeterminate claim with no CRM receipt requires independent recovery.
internal static class MembershipRevokePublication
{
    private sealed record State(byte[] Digest,bool Eligible,Guid? Claim,byte[]? Prior,byte[]? After,byte[] Origin,byte[] History);

    internal static async Task<MembershipPublicationResult> PublishAsync(string registrar,string writer,string witness,Guid stream,MembershipRevokeRequest request,
        MembershipAuthorityUser user,byte[] peer,MembershipAuthorityChallenge lease,string challenge,CancellationToken ct)
    {
        var op=SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            action="membership.revoke.other.v2",stream,request.Tenant,request.Target,request.Version,request.RequestId,user.Issuer,user.Subject
        }));
        var correlation=new Guid(op.AsSpan(0,16),bigEndian:true);
        var denied=new MembershipPublicationResult(MembershipPublicationStatus.AccessDenied,correlation);
        var unverified=new MembershipPublicationResult(MembershipPublicationStatus.Unverified,correlation);
        if (stream==Guid.Empty || request.Tenant==Guid.Empty || request.Target==Guid.Empty || request.RequestId==Guid.Empty || request.Version<1 ||
            !lease.Consume(challenge,user,peer,request.Digest())) return denied;

        async Task<State?> ReadLocal()
        {
            await using var connection=new NpgsqlConnection(registrar);
            await connection.OpenAsync(ct);
            await using var read=new NpgsqlCommand("SELECT * FROM membership_cutover.revoke_state($1,$2,$3,$4,$5,$6)",connection);
            Bind(read,request.Tenant,request.Target,request.Version,user.Issuer,user.Subject,op);
            await using var rows=await read.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct) || rows.IsDBNull(0)) return null;
            return new(rows.GetFieldValue<byte[]>(0),rows.GetBoolean(1),rows.IsDBNull(2)?null:rows.GetGuid(2),
                rows.IsDBNull(3)?null:rows.GetFieldValue<byte[]>(3),rows.IsDBNull(4)?null:rows.GetFieldValue<byte[]>(4),rows.GetFieldValue<byte[]>(5),rows.GetFieldValue<byte[]>(6));
        }

        async Task<object?> Call(string profile,bool mutation,string sql,params object?[] values)
        {
            await using var connection=new NpgsqlConnection(profile);
            await connection.OpenAsync(ct);
            await using var tx=mutation ? await connection.BeginTransactionAsync(ct) : null;
            await using var command=new NpgsqlCommand(sql,connection,tx);
            Bind(command,values);
            var result=await command.ExecuteScalarAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return result;
        }

        async Task<bool> Observed(Guid id,byte[] prior,byte[]? after) =>
            await Call(witness,false,"SELECT membership_witness.revoke_observed($1,$2,$3,$4,$5,$6)",
                stream,request.Tenant,op,id,prior,after) is true;

        try
        {
            var state=await ReadLocal();
            if (state is null) return denied;
            if (state.Claim is null)
            {
                if (!state.Eligible || await Call(witness,true,"SELECT membership_witness.claim_revoke($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",
                    stream,request.Tenant,op,state.Digest,state.Origin,state.History,request.Target,request.Version,user.Issuer,user.Subject) is not Guid fresh ||
                    !await Observed(fresh,state.Digest,null)) return unverified;
                await Call(registrar,true,"SELECT membership_cutover.install_revoke($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",
                    request.Tenant,request.Target,request.Version,user.Issuer,user.Subject,op,fresh,state.Digest,lease.ValidUntil,state.Origin);
                await Call(writer,true,"SELECT membership_cutover.apply_revoke($1,$2,$3,$4,$5,$6,$7,$8,$9)",
                    request.Tenant,request.Target,request.Version,user.Issuer,user.Subject,op,fresh,state.Digest,lease.ValidUntil);
                state=await ReadLocal();
            }
            if (state?.Claim is not Guid claim || state.Prior is null || state.After is null ||
                !state.Digest.AsSpan().SequenceEqual(state.After) ||
                await Call(registrar,false,"SELECT membership_cutover.revoke_observed($1,$2,$3,$4)",request.Tenant,op,claim,state.After) is not true)
                return unverified;

            if (!await Observed(claim,state.Prior,state.After))
            {
                if (!await Observed(claim,state.Prior,null)) return unverified;
                await Call(witness,true,"SELECT membership_witness.confirm_revoke($1,$2,$3,$4,$5,$6,$7)",
                    stream,request.Tenant,op,claim,state.Prior,state.After,state.History);
                if (!await Observed(claim,state.Prior,state.After)) return unverified;
            }
            var final=await ReadLocal();
            return final?.Claim==claim && final.Digest.AsSpan().SequenceEqual(state.After) &&
                await Platform.Infrastructure.Persistence.MembershipHistory.ReconcileAsync(registrar,witness,request.Tenant,stream,ct) is not null &&
                user.ExpiresAt>DateTimeOffset.UtcNow
                ? new MembershipPublicationResult(MembershipPublicationStatus.Confirmed,correlation) : unverified;
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException) { return unverified; }
    }

    private static void Bind(NpgsqlCommand command,params object?[] values)
    {
        foreach (var value in values)
            command.Parameters.Add(value is null
                ? new NpgsqlParameter{NpgsqlDbType=NpgsqlDbType.Bytea,Value=DBNull.Value}
                : new NpgsqlParameter{Value=value});
    }
}
