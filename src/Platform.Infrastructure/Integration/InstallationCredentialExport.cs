using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// This is a file-writing primitive, not an authorization or delivery decision.
// Its caller must establish the operator's authority and protect the directory.
internal static class InstallationCredentialExport
{
    // This validates the installation's current authority, not the identity of
    // the local operator or the recipient. No production entry point is granted.
    internal static async Task<bool> ExportForCurrentInstallationAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,VaultKv2SecretStore store,string path,CancellationToken ct)
    {
        var pin=await store.ReadProviderPinAsync(ct);
        async Task<CredentialIntent?> CurrentAsync(NpgsqlTransaction transaction)
        {
            await InstallationCredentialIntentStore.SetProviderPinAsync(connection,transaction,"challenge",pin,ct);
            var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
            if (proof is null) return null;
            _=InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,"challenge",proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
            var intent=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
            return intent is not null && intent.State=="stored" && intent.VaultVersion==1 && intent.ApprovalRevision==proof.ApprovalRevision &&
                intent.Fingerprint==InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof) ? intent : null;
        }

        CredentialIntent? initial;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            initial=await CurrentAsync(transaction);
            if (initial is null) return false;
            await transaction.CommitAsync(ct);
        }
        using var secret=await store.ReadExactAsync(new(initial.OperationId,initial.GenerationId,"challenge",initial.Fingerprint),1,ct);
        if (pin!=await store.ReadProviderPinAsync(ct)) return false;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            var current=await CurrentAsync(transaction);
            if (current!=initial) return false;
            await WriteSecretAsync(secret,path,ct);
            // Read-only transaction; the exported key remains provisional until
            // delivery is independently confirmed and activation is guarded.
        }
        return true;
    }

    internal static async Task WriteAsync(VaultKv2SecretStore store,VaultSecretBinding binding,string path,CancellationToken ct)
    {
        using var secret=await store.ReadExactAsync(binding,1,ct);
        await WriteSecretAsync(secret,path,ct);
    }

    private static async Task WriteSecretAsync(VaultSecret secret,string path,CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path)!=path)
            throw new ArgumentException("INSTALL_EXPORT_CONFIGURATION_INVALID",nameof(path));
        var parent=Path.GetDirectoryName(path);
        if (parent is null || new DirectoryInfo(parent).LinkTarget is not null ||
            (File.GetUnixFileMode(parent) & (UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|
                UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0)
            throw new ArgumentException("INSTALL_EXPORT_CONFIGURATION_INVALID",nameof(path));

        var created=false;
        try
        {
            await using var file=new FileStream(path,new FileStreamOptions {
                Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
                Options=FileOptions.Asynchronous|FileOptions.WriteThrough,
                UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite
            });
            created=true;
            await file.WriteAsync(secret.Bytes,ct);
            file.Flush(flushToDisk:true);
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
    }
}
