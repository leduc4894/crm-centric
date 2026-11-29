using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Local operator-controlled profile. File integrity checks do not prove the
// issuer, Vault policy or process are independently administered and trusted.
internal sealed class InstallationDisableProfile : IDisposable
{
    private readonly Dictionary<string,byte[]> hashes;
    private readonly NpgsqlDataSource database;
    private readonly KeycloakClientDisable issuer;
    private readonly VaultKv2SecretStore vault;
    private readonly string role,appRole,origin,realm,adminToken;
    private readonly long loaded=Stopwatch.GetTimestamp();
    private InstallationDisableProfile(Dictionary<string,byte[]> hashes,NpgsqlDataSource database,KeycloakClientDisable issuer,VaultKv2SecretStore vault,
        string role,string appRole,string origin,string realm,string adminToken)
    { this.hashes=hashes; this.database=database; this.issuer=issuer; this.vault=vault; this.role=role; this.appRole=appRole; this.origin=origin; this.realm=realm; this.adminToken=adminToken; }

    internal static InstallationDisableProfile Load(string path)
    {
        var hashes=new Dictionary<string,byte[]>(StringComparer.Ordinal); NpgsqlDataSource? database=null;
        KeycloakClientDisable? issuer=null; VaultKv2SecretStore? vault=null;
        try
        {
            byte[] Read(string name,int limit)
            {
                if (hashes.ContainsKey(name)) throw Invalid();
                var bytes=ReadProtected(name,limit); hashes.Add(name,SHA256.HashData(bytes)); return bytes;
            }
            string Secret(string name,int limit)
            {
                var bytes=Read(name,limit);
                try { return new UTF8Encoding(false,true).GetString(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            var data=Read(path,16384);
            try
            {
                using var document=JsonDocument.Parse(data,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=5 });
                var root=document.RootElement;
                string[] fields=["issuerOrigin","realm","databaseFile","databaseRole","applicationRole","adminTokenFile","vaultUrl","vaultMount","vaultTokenFile","privateNetworks"];
                if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=fields.Length || root.EnumerateObject().Any(p => !fields.Contains(p.Name,StringComparer.Ordinal))) throw Invalid();
                string Text(string name,int max)
                {
                    var value=root.GetProperty(name);
                    if (value.ValueKind!=JsonValueKind.String || value.GetString() is not { Length:>0 } text || text.Length>max || text.Any(char.IsControl)) throw Invalid();
                    return text;
                }
                var origin=Text("issuerOrigin",2048); var realm=Text("realm",128); var role=Text("databaseRole",63); var app=Text("applicationRole",63);
                if (role==app || string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(app) || realm is "." or ".." ||
                    !Regex.IsMatch(realm,"\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant)) throw Invalid();
                var issuerUri=new Uri(origin+"/",UriKind.Absolute);
                if (issuerUri.Scheme!=Uri.UriSchemeHttps || InstallationManifestProjection.Origin(issuerUri)!=origin) throw Invalid();
                var networksElement=root.GetProperty("privateNetworks");
                if (networksElement.ValueKind!=JsonValueKind.Array || networksElement.GetArrayLength()>256) throw Invalid();
                var networks=networksElement.EnumerateArray().Select(n => n.ValueKind==JsonValueKind.String ? IPNetwork.Parse(n.GetString()!) : throw Invalid()).ToArray();
                var options=new NpgsqlConnectionStringBuilder(Secret(Text("databaseFile",4096),8192));
                if (options.SslMode!=SslMode.VerifyFull || options.LogParameters || options.Username!=role || string.IsNullOrWhiteSpace(options.Host) || options.Host.Contains(',') || string.IsNullOrWhiteSpace(options.Database)) throw Invalid();
                options.Pooling=false; options.IncludeErrorDetail=false; options.LogParameters=false; options.Enlist=false; options.Multiplexing=false;
                var source=new NpgsqlDataSourceBuilder(options.ConnectionString); source.UseLoggerFactory(NullLoggerFactory.Instance).EnableParameterLogging(false); database=source.Build();
                var admin=Secret(Text("adminTokenFile",4096),16384);
                if (string.IsNullOrWhiteSpace(admin) || admin.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))) throw Invalid();
                var vaultToken=Secret(Text("vaultTokenFile",4096),4096);
                var vaultUri=new Uri(Text("vaultUrl",2048),UriKind.Absolute);
                issuer=KeycloakClientDisable.Create(issuerUri,[origin],networks,Dns.GetHostAddressesAsync);
                vault=VaultKv2SecretStore.CreatePinned(vaultUri,Text("vaultMount",64),vaultToken,[InstallationManifestProjection.Origin(vaultUri)],networks,Dns.GetHostAddressesAsync);
                var result=new InstallationDisableProfile(hashes,database,issuer,vault,role,app,origin,realm,admin);
                database=null; issuer=null; vault=null; return result;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException or IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or VaultSecretException or ManifestFetchException or FormatException or KeyNotFoundException or NotSupportedException or System.Security.SecurityException)
        {
            database?.Dispose(); issuer?.Dispose(); vault?.Dispose(); foreach (var hash in hashes.Values) CryptographicOperations.ZeroMemory(hash); throw Invalid();
        }
    }

    internal bool IsFresh()
    {
        if (Stopwatch.GetElapsedTime(loaded)>=TimeSpan.FromMinutes(5)) return false;
        try
        {
            foreach (var (path,expected) in hashes)
            {
                var bytes=ReadProtected(path,16384); byte[]? actual=null;
                try { actual=SHA256.HashData(bytes); if (!CryptographicOperations.FixedTimeEquals(actual,expected)) return false; }
                finally { CryptographicOperations.ZeroMemory(bytes); if (actual is not null) CryptographicOperations.ZeroMemory(actual); }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return false; }
    }

    internal async Task<bool> RunAsync(Guid tenant,Guid installation,long revision,CancellationToken ct)
    {
        if (!IsFresh()) return false;
        await using var connection=await database.OpenConnectionAsync(ct);
        return await InstallationDisableWorker.RunAuthorizedAsync(connection,role,appRole,tenant,installation,revision,
            (target,token) => InstallationDisableIssuerAdapter.DisableAsync(target,origin,realm,issuer,adminToken,token),vault,IsFresh,ct);
    }

    internal async Task<InstallationDisablePage> ScanAsync(Guid? cursor,CancellationToken ct)
    {
        if (!IsFresh()) throw Invalid();
        await using var connection=await database.OpenConnectionAsync(ct);
        var page=await InstallationDisableScan.ReadPageAsync(connection,role,appRole,cursor,100,ct);
        if (!IsFresh()) throw Invalid();
        return page;
    }

    private static byte[] ReadProtected(string path,int limit)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) || new FileInfo(path).LinkTarget is not null) throw Invalid();
        var parent=Path.GetDirectoryName(path) ?? throw Invalid();
        const UnixFileMode unsafeFile=UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute;
        if ((File.GetUnixFileMode(path)&unsafeFile)!=0 || (File.GetUnixFileMode(parent)&(UnixFileMode.GroupWrite|UnixFileMode.OtherWrite))!=0) throw Invalid();
        var buffer=new byte[limit+1];
        try
        {
            using var stream=File.OpenRead(path); var count=0; int read;
            while (count<buffer.Length && (read=stream.Read(buffer,count,buffer.Length-count))!=0) count+=read;
            if (count is <1 || count>limit) throw Invalid(); return buffer.AsSpan(0,count).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    private static ArgumentException Invalid() => new("INSTALL_DISABLE_CONFIGURATION_INVALID");
    public void Dispose() { database.Dispose(); issuer.Dispose(); vault.Dispose(); foreach (var hash in hashes.Values) CryptographicOperations.ZeroMemory(hash); }
    public override string ToString() => nameof(InstallationDisableProfile);
}
