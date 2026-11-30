using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record IssuerProvisionIntent(Guid OperationId,Guid GenerationId,Guid ChallengeOperationId,long ApprovalRevision,string Fingerprint,
    string AdminOrigin,string Realm,string Audience,string GateAudience,string[] Scopes,Guid CorrelationId,string State)
{ public override string ToString() => nameof(IssuerProvisionIntent); }

// Unregistered durable intent. Proof and work lease are locked in the same
// transaction; it creates no Vault key, Keycloak client, grant or activation.
internal static class InstallationIssuerIntentStore
{
    internal static async Task<bool> AdvanceAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        IssuerProvisionIntent expected,string from,string to,CancellationToken ct,bool issuerWorker=false,IssuerAuthorityPeer? authority=null,string? providerPin=null)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await InstallationCredentialIntentStore.SetProviderPinAsync(connection,transaction,"issuer-client",providerPin,ct);
        if (authority is not null)
        {
            var bound=await authority.ReadLockedAsync(connection,transaction,ct);
            if (bound is null || bound.ActorIssuer!=issuer || bound.ActorSubject!=subject) return false;
        }
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,issuerWorker);
        if (proof is null) return false;
        var challenge=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        if (challenge is null || challenge.State!="stored" || challenge.VaultVersion!=1 || challenge.OperationId!=expected.ChallengeOperationId ||
            challenge.GenerationId!=expected.GenerationId || challenge.ApprovalRevision!=expected.ApprovalRevision || proof.ApprovalRevision!=expected.ApprovalRevision ||
            challenge.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof)) return false;
        await using var command=new NpgsqlCommand(authority is null ? "SELECT platform.advance_installation_issuer_provision_intent(@tenant,@installation,@work,@token,@issuer,@subject,@operation,@fingerprint,@from,@to)" :
            "SELECT platform.advance_bound_issuer_intent(@tenant,@installation,@work,@token,@peer,@operation,@fingerprint,@from,@to)",connection,transaction);
        if (authority is not null) command.Parameters.AddWithValue("peer",authority.Fingerprint());
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("work",work); command.Parameters.AddWithValue("token",token);
        command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("operation",expected.OperationId);
        command.Parameters.AddWithValue("fingerprint",expected.Fingerprint); command.Parameters.AddWithValue("from",from); command.Parameters.AddWithValue("to",to);
        if (await command.ExecuteScalarAsync(ct) is not true) return false;
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",expected.CorrelationId,error); }
        return true;
    }

    internal static async Task<IssuerProvisionIntent?> PrepareAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,string adminOrigin,string realm,string gateAudience,Guid correlation,CancellationToken ct,string? actionAudience=null,bool issuerWorker=false,IssuerAuthorityPeer? authority=null,string? providerPin=null)
    {
        if (tenant==Guid.Empty || installation==Guid.Empty || work==Guid.Empty || token<=0 || correlation==Guid.Empty ||
            string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject) || realm is "." or ".." ||
            !Regex.IsMatch(realm ?? "","\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(gateAudience) || gateAudience.Length>512 || gateAudience.Any(char.IsControl) ||
            !Uri.TryCreate(adminOrigin,UriKind.Absolute,out var admin) || admin.Scheme!=Uri.UriSchemeHttps || admin.UserInfo.Length!=0 || admin.AbsolutePath!="/" || admin.Query.Length!=0 || admin.Fragment.Length!=0)
            return null;
        try { if (InstallationManifestProjection.Origin(admin)!=adminOrigin) return null; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or ManifestFetchException) { return null; }
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await InstallationCredentialIntentStore.SetProviderPinAsync(connection,transaction,"issuer-client",providerPin,ct);
        if (authority is not null)
        {
            var bound=await authority.ReadLockedAsync(connection,transaction,ct);
            if (bound is null || bound.ActorIssuer!=issuer || bound.ActorSubject!=subject) return null;
        }
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,issuerWorker);
        if (proof is null) return null;
        var challenge=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        if (challenge is null || challenge.State!="stored" || challenge.VaultVersion!=1 || challenge.ApprovalRevision!=proof.ApprovalRevision ||
            challenge.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof)) return null;
        var baseAudience=InstallationManifestProjection.Origin(proof.Proof.Manifest.BaseUrl);
        var audience=actionAudience ?? baseAudience;
        if (!proof.Proof.AllowedOrigins.Contains(audience,StringComparer.Ordinal) ||
            (audience!=baseAudience && !proof.ApprovedOrigins.Contains(audience,StringComparer.Ordinal))) return null;
        var granted=proof.GrantedScopes.ToHashSet(StringComparer.Ordinal);
        var scopes=new HashSet<string>(StringComparer.Ordinal); var matchingAction=false;
        if (proof.Proof.Manifest.Document.TryGetProperty("actions",out var actions))
            foreach (var action in actions.EnumerateArray())
            {
                var endpoint=new Uri(action.GetProperty("endpoint").GetString()!,UriKind.Absolute);
                if (InstallationManifestProjection.Origin(endpoint)!=audience) continue;
                var required=action.GetProperty("requiredScopes").EnumerateArray().Select(scope => scope.GetString()!).ToArray();
                if (required.Any(scope => !granted.Contains(scope))) continue;
                matchingAction=true;
                foreach (var scope in required) scopes.Add(scope);
            }
        if (actionAudience is not null && !matchingAction) return null;
        var ordered=scopes.Order(StringComparer.Ordinal).ToArray();
        using var fingerprintStream=new MemoryStream();
        using (var writer=new BinaryWriter(fingerprintStream,Encoding.UTF8,leaveOpen:true))
        {
            writer.Write("crm-issuer-intent-v1"); writer.Write(challenge.Fingerprint); writer.Write(challenge.OperationId.ToString("D"));
            writer.Write(challenge.GenerationId.ToString("D")); writer.Write(adminOrigin); writer.Write(realm); writer.Write(audience); writer.Write(gateAudience);
            writer.Write(ordered.Length); foreach (var value in ordered) writer.Write(value);
        }
        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(fingerprintStream.ToArray()));
        async Task<IssuerProvisionIntent?> ReadAsync()
        {
            await using var read=new NpgsqlCommand("SELECT * FROM platform.get_installation_issuer_provision_intent(@tenant,@installation,@work,@token,@issuer,@subject,@audience)",connection,transaction);
            read.Parameters.AddWithValue("tenant",tenant); read.Parameters.AddWithValue("installation",installation); read.Parameters.AddWithValue("work",work); read.Parameters.AddWithValue("token",token);
            read.Parameters.AddWithValue("issuer",issuer); read.Parameters.AddWithValue("subject",subject); read.Parameters.AddWithValue("audience",audience);
            await using var rows=await read.ExecuteReaderAsync(ct); if (!await rows.ReadAsync(ct)) return null;
            return new(rows.GetGuid(0),rows.GetGuid(1),rows.GetGuid(2),rows.GetInt64(3),rows.GetString(4),rows.GetString(5),rows.GetString(6),rows.GetString(7),rows.GetString(8),rows.GetFieldValue<string[]>(9),rows.GetGuid(10),rows.GetString(11));
        }
        var result=await ReadAsync();
        if (result is null)
        {
            await using var create=new NpgsqlCommand(authority is null ? "SELECT platform.create_installation_issuer_provision_intent(@tenant,@installation,@work,@token,@issuer,@subject,@operation,@fingerprint,@origin,@realm,@audience,@gate,@scopes,@correlation)" :
                "SELECT platform.create_bound_issuer_intent(@tenant,@installation,@work,@token,@peer,@operation,@fingerprint,@origin,@realm,@audience,@gate,@scopes,@correlation)",connection,transaction);
            if (authority is not null) create.Parameters.AddWithValue("peer",authority.Fingerprint());
            create.Parameters.AddWithValue("tenant",tenant); create.Parameters.AddWithValue("installation",installation); create.Parameters.AddWithValue("work",work); create.Parameters.AddWithValue("token",token);
            create.Parameters.AddWithValue("issuer",issuer); create.Parameters.AddWithValue("subject",subject); create.Parameters.AddWithValue("operation",Guid.NewGuid()); create.Parameters.AddWithValue("fingerprint",fingerprint);
            create.Parameters.AddWithValue("origin",adminOrigin); create.Parameters.AddWithValue("realm",realm); create.Parameters.AddWithValue("audience",audience); create.Parameters.AddWithValue("gate",gateAudience);
            create.Parameters.AddWithValue("scopes",ordered); create.Parameters.AddWithValue("correlation",correlation);
            if (await create.ExecuteScalarAsync(ct) is not true) return null;
            result=await ReadAsync();
        }
        if (result is null || result.Fingerprint!=fingerprint || result.ChallengeOperationId!=challenge.OperationId || result.GenerationId!=challenge.GenerationId ||
            result.ApprovalRevision!=proof.ApprovalRevision || result.AdminOrigin!=adminOrigin || result.Realm!=realm || result.Audience!=audience || result.GateAudience!=gateAudience ||
            !result.Scopes.SequenceEqual(ordered,StringComparer.Ordinal)) return null;
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return result;
    }
}
