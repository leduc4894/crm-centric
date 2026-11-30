using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

// Operator-controlled, short-lived local profile. This does not itself prove
// IdP claim immutability, receiver enforcement, independent Vault recovery or
// trusted time; those remain deployment/activation prerequisites.
internal sealed class IntegrationGateProfile : IDisposable
{
    private readonly Dictionary<string,byte[]> hashes;
    private readonly RSA? signing;
    private readonly IntegrationJwksClient? jwks;
    private readonly X509Certificate2 receiverRoot;
    private readonly IntegrationIntrospectionClient introspection;
    private readonly VaultKv2SecretStore vault;
    private readonly byte[] introspectionSecret;
    private readonly string database,role,applicationRole,issuer,audience,keyId,introspectionClientId;
    private readonly long validUntil,loaded=Stopwatch.GetTimestamp();
    private readonly Guid recoveryEpoch;
    private readonly long recoveryVersion;
    private readonly bool requireAuthorizedParty;

    private IntegrationGateProfile(Dictionary<string,byte[]> hashes,RSA? signing,IntegrationJwksClient? jwks,X509Certificate2 receiverRoot,IntegrationIntrospectionClient introspection,
        VaultKv2SecretStore vault,byte[] secret,string database,string role,string appRole,string issuer,string audience,string keyId,string clientId,long until,Guid recoveryEpoch,long recoveryVersion,bool requireAuthorizedParty)
    {
        this.hashes=hashes; this.signing=signing; this.jwks=jwks; this.receiverRoot=receiverRoot; this.introspection=introspection; this.vault=vault; introspectionSecret=secret;
        this.database=database; this.role=role; applicationRole=appRole; this.issuer=issuer; this.audience=audience; this.keyId=keyId; introspectionClientId=clientId; validUntil=until;
        this.recoveryEpoch=recoveryEpoch; this.recoveryVersion=recoveryVersion; this.requireAuthorizedParty=requireAuthorizedParty;
    }

    internal static IntegrationGateProfile Load(string profilePath)
    {
        var hashes=new Dictionary<string,byte[]>(StringComparer.Ordinal); RSA? signing=null; X509Certificate2? root=null;
        IntegrationIntrospectionClient? introspection=null; IntegrationJwksClient? jwks=null; VaultKv2SecretStore? vault=null; byte[]? secret=null;
        try
        {
            byte[] Read(string path,int limit)
            {
                if (hashes.ContainsKey(path)) throw Invalid();
                var data=ReadProtected(path,limit); hashes.Add(path,SHA256.HashData(data)); return data;
            }
            var data=Read(profilePath,16384);
            try
            {
                using var json=JsonDocument.Parse(data,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=5 });
                var item=json.RootElement;
                var liveKeys=item.TryGetProperty("jwksUrl",out _);
                string[] fields=liveKeys ? ["issuer","audience","jwksUrl","receiverCaFile","databaseFile","databaseRole","applicationRole",
                    "introspectionUrl","introspectionClientId","introspectionSecretFile","vaultUrl","vaultMount","vaultTokenFile","recoveryEpoch","recoveryVersion","privateNetworks"] :
                    ["issuer","audience","keyId","keyValidUntil","publicKeyFile","receiverCaFile","databaseFile","databaseRole","applicationRole",
                    "introspectionUrl","introspectionClientId","introspectionSecretFile","vaultUrl","vaultMount","vaultTokenFile","recoveryEpoch","recoveryVersion","privateNetworks"];
                var moduleProfile = item.TryGetProperty("issuerTokenProfile",out var tokenProfile);
                if (moduleProfile)
                {
                    if (tokenProfile.ValueKind != JsonValueKind.String || !tokenProfile.ValueEquals("keycloak-module-native-v1")) throw Invalid();
                    fields = [..fields, "issuerTokenProfile"];
                }
                if (item.ValueKind!=JsonValueKind.Object || item.GetPropertyCount()!=fields.Length || item.EnumerateObject().Any(p => !fields.Contains(p.Name,StringComparer.Ordinal))) throw Invalid();
                string Text(string name,int max)
                {
                    var value=item.GetProperty(name);
                    if (value.ValueKind!=JsonValueKind.String || value.GetString() is not { Length:>0 } text || text.Length>max || text.Any(char.IsControl)) throw Invalid();
                    return text;
                }
                var issuer=Text("issuer",2048); var audience=Text("audience",2048); var keyId=liveKeys ? "" : Text("keyId",256);
                var role=Text("databaseRole",63); var appRole=Text("applicationRole",63); var clientId=Text("introspectionClientId",512);
                var recoveryText=Text("recoveryEpoch",36);
                if (!Guid.TryParseExact(recoveryText,"D",out var recoveryEpoch) || recoveryEpoch==Guid.Empty || recoveryText!=recoveryEpoch.ToString("D") ||
                    !item.GetProperty("recoveryVersion").TryGetInt64(out var recoveryVersion) || recoveryVersion<1) throw Invalid();
                if (!Uri.TryCreate(issuer,UriKind.Absolute,out var issuerUri) || issuerUri.Scheme!=Uri.UriSchemeHttps || issuerUri.UserInfo.Length!=0 || issuerUri.Fragment.Length!=0 || issuerUri.Query.Length!=0 ||
                    issuer.Any(char.IsWhiteSpace) || string.IsNullOrWhiteSpace(audience) || (!liveKeys && string.IsNullOrWhiteSpace(keyId)) || string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(appRole) || role==appRole) throw Invalid();
                long until=long.MaxValue;
                if (!liveKeys)
                {
                    if (!item.GetProperty("keyValidUntil").TryGetInt64(out until)) throw Invalid();
                    var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds(); if (until<=now || until>now+300) throw Invalid();
                }
                var networkJson=item.GetProperty("privateNetworks");
                if (networkJson.ValueKind!=JsonValueKind.Array || networkJson.GetArrayLength()>256) throw Invalid();
                var networks=networkJson.EnumerateArray().Select(n => n.ValueKind==JsonValueKind.String ? IPNetwork.Parse(n.GetString()!) : throw Invalid()).ToArray();
                if (!liveKeys)
                {
                    var publicKey=Read(Text("publicKeyFile",4096),8192);
                    try
                    {
                        var pem=new UTF8Encoding(false,true).GetString(publicKey); if (pem.Contains("PRIVATE KEY",StringComparison.Ordinal)) throw Invalid();
                        signing=RSA.Create(); signing.ImportFromPem(pem); if (signing.KeySize<2048) throw Invalid();
                    }
                    finally { CryptographicOperations.ZeroMemory(publicKey); }
                }
                var rootBytes=Read(Text("receiverCaFile",4096),8192);
                try
                {
                    root=X509Certificate2.CreateFromPem(new UTF8Encoding(false,true).GetString(rootBytes));
                    if (root.HasPrivateKey || root.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()?.CertificateAuthority!=true ||
                        root.NotBefore.ToUniversalTime()>DateTime.UtcNow || root.NotAfter.ToUniversalTime()<=DateTime.UtcNow) throw Invalid();
                }
                finally { CryptographicOperations.ZeroMemory(rootBytes); }
                var databaseBytes=Read(Text("databaseFile",4096),8192); string database;
                try
                {
                    database=new UTF8Encoding(false,true).GetString(databaseBytes);
                    var options=new NpgsqlConnectionStringBuilder(database);
                    if (options.SslMode!=SslMode.VerifyFull || options.LogParameters || options.Username!=role || string.IsNullOrWhiteSpace(options.Host) || options.Host.Contains(',') || string.IsNullOrWhiteSpace(options.Database)) throw Invalid();
                    options.Pooling=false; options.IncludeErrorDetail=false; options.LogParameters=false; options.Enlist=false; options.Multiplexing=false; database=options.ConnectionString;
                }
                finally { CryptographicOperations.ZeroMemory(databaseBytes); }
                secret=Read(Text("introspectionSecretFile",4096),4096);
                var vaultBytes=Read(Text("vaultTokenFile",4096),4096); string vaultToken;
                try { vaultToken=new UTF8Encoding(false,true).GetString(vaultBytes); }
                finally { CryptographicOperations.ZeroMemory(vaultBytes); }
                var introspectionUri=new Uri(Text("introspectionUrl",2048),UriKind.Absolute); var vaultUri=new Uri(Text("vaultUrl",2048),UriKind.Absolute);
                var introspectionOrigin=InstallationManifestProjection.Origin(introspectionUri); var vaultOrigin=InstallationManifestProjection.Origin(vaultUri);
                introspection=new IntegrationIntrospectionClient(introspectionUri,[introspectionOrigin],networks,Dns.GetHostAddressesAsync);
                if (liveKeys)
                {
                    var jwksUri=new Uri(Text("jwksUrl",2048),UriKind.Absolute);
                    jwks=new IntegrationJwksClient(jwksUri,[InstallationManifestProjection.Origin(jwksUri)],networks,Dns.GetHostAddressesAsync);
                }
                vault=VaultKv2SecretStore.CreatePinned(vaultUri,Text("vaultMount",64),vaultToken,[vaultOrigin],networks,Dns.GetHostAddressesAsync);
                var result=new IntegrationGateProfile(hashes,signing,jwks,root,introspection,vault,secret,database,role,appRole,issuer,audience,keyId,clientId,until,recoveryEpoch,recoveryVersion,moduleProfile);
                signing=null; jwks=null; root=null; introspection=null; vault=null; secret=null; return result;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException or IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or VaultSecretException or ManifestFetchException or FormatException or KeyNotFoundException or NotSupportedException or System.Security.SecurityException)
        {
            signing?.Dispose(); jwks?.Dispose(); root?.Dispose(); introspection?.Dispose(); vault?.Dispose(); if (secret is not null) CryptographicOperations.ZeroMemory(secret);
            foreach (var hash in hashes.Values) CryptographicOperations.ZeroMemory(hash);
            throw Invalid();
        }
    }

    internal bool IsFresh()
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds()>=validUntil || Stopwatch.GetElapsedTime(loaded)>=TimeSpan.FromMinutes(5)) return false;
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

    internal IntegrationGateRuntime CreateRuntime() => jwks is not null
        ? IntegrationGateRuntime.CreateOperatorWithJwks(database,role,applicationRole,issuer,audience,jwks,introspection,introspectionClientId,introspectionSecret,vault,receiverRoot,IsFresh,ct => vault.RecoveryBarrierMatchesAsync(recoveryEpoch,recoveryVersion,ct),requireAuthorizedParty)
        : IntegrationGateRuntime.CreateOperator(database,role,applicationRole,issuer,audience,[new RsaSecurityKey(signing!) { KeyId=keyId }],introspection,introspectionClientId,introspectionSecret,vault,receiverRoot,IsFresh,ct => vault.RecoveryBarrierMatchesAsync(recoveryEpoch,recoveryVersion,ct),requireAuthorizedParty);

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
            if (count is <1 || count>limit) throw Invalid();
            return buffer.AsSpan(0,count).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static ArgumentException Invalid() => new("INTEGRATION_GATE_CONFIGURATION_INVALID");
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(introspectionSecret); foreach (var hash in hashes.Values) CryptographicOperations.ZeroMemory(hash);
        signing?.Dispose(); jwks?.Dispose(); receiverRoot.Dispose(); introspection.Dispose(); vault.Dispose();
    }
    public override string ToString() => nameof(IntegrationGateProfile);
}
