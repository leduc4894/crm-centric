using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Platform.Infrastructure.Secrets;

namespace Platform.Api.Integrations;

internal sealed class DirectReviewDecryptor(IConfiguration config) : IDisposable
{
    private readonly object gate = new();
    private ProtectedBaoIdentityProvider? provider;
    private X509Certificate2? authority;
    private string Setting(string key) => config["DirectEvents:Review:" + key] is { Length: > 0 } value
        ? value : throw new InvalidOperationException("EVENT_REVIEW_UNAVAILABLE");

    private static string Read(string path)
    {
        var bytes = DirectWorkerSecretFile.Read(path);
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n'); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal Task<DirectInboxTransitResult> DecryptAsync(Guid tenant, Guid connection, Guid inbox, string cipher, CancellationToken ct)
    {
        lock (gate)
        {
            if (provider is null)
            {
                var address = new Uri(Setting("BaoOrigin"), UriKind.Absolute);
                var role = Setting("DecryptRole");
                var roleId = Read(Setting("DecryptRoleIdFile"));
                var wrapper = Setting("DecryptWrapperFile");
                if (config["DirectEvents:Review:AuthorityFile"] is { Length: > 0 } path)
                    authority = X509Certificate2.CreateFromPem(Read(path));
                provider = new(address, authority, role, roleId, wrapper);
            }
            var identity = provider.Get();
            return new DirectInboxTransit(identity, identity).DecryptAsync(tenant, connection, inbox, cipher, ct);
        }
    }

    public void Dispose() { provider?.Dispose(); authority?.Dispose(); }
}
