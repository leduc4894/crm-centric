using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Platform.Infrastructure.Secrets;

// The operator supplies a fresh response-wrapped SecretID through an owner-only file.
// The workload cannot issue SecretIDs. Replacing the file retires the previous identity.
public sealed class ProtectedBaoIdentityProvider(Uri address, X509Certificate2? authority, string role, string roleId, string wrapperFile) : IDisposable
{
    private readonly object gate = new();
    private OpenBaoIdentity? current;
    private byte[]? digest;
    private bool disposed;

    public OpenBaoIdentity Get()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            byte[] wrapper;
            try { wrapper=DirectWorkerSecretFile.Read(wrapperFile); }
            catch (FileNotFoundException) when (current is not null) { return current; }
            catch (DirectoryNotFoundException) when (current is not null) { return current; }
            try
            {
                var nextDigest=SHA256.HashData(wrapper);
                if (digest is not null && CryptographicOperations.FixedTimeEquals(digest,nextDigest))
                { CryptographicOperations.ZeroMemory(nextDigest); return current!; }
                var token=new UTF8Encoding(false,true).GetString(wrapper).TrimEnd('\r','\n');
                if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
                { CryptographicOperations.ZeroMemory(nextDigest); throw new InvalidOperationException("DIRECT_WORKER_SECRET_INVALID"); }
                var replacement=new OpenBaoIdentity(address,authority,role,roleId,token);
                var previous=current;
                current=replacement;
                if (digest is not null) CryptographicOperations.ZeroMemory(digest);
                digest=nextDigest;
                previous?.Dispose();
                return replacement;
            }
            finally { CryptographicOperations.ZeroMemory(wrapper); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed=true;
            current?.Dispose(); current=null;
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
            digest=null;
        }
    }
}

public static class DirectWorkerSecretFile
{
    public static byte[] Read(string path)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path)) throw new InvalidOperationException("DIRECT_WORKER_SECRET_INVALID");
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        var mode=File.GetUnixFileMode(file.SafeFileHandle);
        if ((mode & ~(UnixFileMode.UserRead|UnixFileMode.UserWrite))!=0 || !mode.HasFlag(UnixFileMode.UserRead))
            throw new UnauthorizedAccessException("DIRECT_WORKER_SECRET_INVALID");
        var length=file.Length;
        if (length is <= 0 or > 65536) throw new InvalidOperationException("DIRECT_WORKER_SECRET_INVALID");
        var bytes=new byte[checked((int)length)];
        try
        {
            file.ReadExactly(bytes);
            if (file.ReadByte()!=-1) throw new IOException("DIRECT_WORKER_SECRET_INVALID");
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }
}
