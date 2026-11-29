using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

// Bound to a token already verified before any DB transaction. Live-key
// evidence is short-lived and may be rechecked without network I/O.
internal sealed class ReceiverTokenEvidence(long expiry,long? notBefore,long profileExpiry,long started,TimeSpan maximumAge)
{
    internal bool IsFresh => DateTimeOffset.UtcNow.ToUnixTimeSeconds()<expiry && (notBefore is null || DateTimeOffset.UtcNow.ToUnixTimeSeconds()>=notBefore) &&
        DateTimeOffset.UtcNow.ToUnixTimeSeconds()<profileExpiry && Stopwatch.GetElapsedTime(started)<maximumAge;
    public override string ToString() => nameof(ReceiverTokenEvidence);
}

internal sealed class ReceiverTokenProfile : IDisposable
{
    private readonly string issuer,audience,clientId,keyId;
    private readonly byte[]? publicKey;
    private readonly long validUntil,loaded=Stopwatch.GetTimestamp();
    private readonly ReceiverJwksClient? jwks;
    private ReceiverTokenProfile(string issuer,string audience,string clientId,string keyId,byte[]? publicKey,long validUntil,ReceiverJwksClient? jwks)
    { this.issuer=issuer; this.audience=audience; this.clientId=clientId; this.keyId=keyId; this.publicKey=publicKey; this.validUntil=validUntil; this.jwks=jwks; }

    internal static ReceiverTokenProfile? Load(IConfiguration configuration,IHostEnvironment environment)
    {
        var issuer=configuration["DemoModule:Auth:Issuer"]; var audience=configuration["DemoModule:Auth:Audience"]; var clientId=configuration["DemoModule:Auth:ClientId"];
        var jwksUrl=configuration["DemoModule:Auth:JwksUrl"]; var keyId=configuration["DemoModule:Auth:KeyId"];
        var path=configuration["DemoModule:Auth:PublicKeyFile"]; var expiry=configuration["DemoModule:Auth:KeyValidUntil"];
        if (new[] { issuer,audience,clientId,jwksUrl,keyId,path,expiry }.All(string.IsNullOrEmpty)) return null;
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) || string.IsNullOrWhiteSpace(clientId) ||
            !Uri.TryCreate(issuer,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps || uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0 ||
            issuer.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || audience.Length>2048 || clientId.Length>512 || new[] { audience,clientId }.Any(value => value.Any(char.IsControl))) throw new ArgumentException();
        if (!string.IsNullOrEmpty(jwksUrl))
        {
            if (!string.IsNullOrEmpty(keyId) || !string.IsNullOrEmpty(path) || !string.IsNullOrEmpty(expiry)) throw new ArgumentException();
            var client=new ReceiverJwksClient(jwksUrl,configuration["DemoModule:Auth:PrivateNetworks"],configuration["DemoModule:Auth:TestJwksRootFile"],environment);
            return new(issuer,audience,clientId,"",null,long.MaxValue,client);
        }
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (string.IsNullOrWhiteSpace(keyId) || keyId.Length>256 || keyId.Any(char.IsControl) || string.IsNullOrEmpty(path) ||
            !Path.IsPathFullyQualified(path) || new FileInfo(path).Length is <1 or >8192 || !long.TryParse(expiry,out var until) || until<=now || until>now+300) throw new ArgumentException();
        return new(issuer,audience,clientId,keyId,ReadPublicKey(path),until,null);
    }

    private static byte[] ReadPublicKey(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var writable=UnixFileMode.GroupWrite|UnixFileMode.OtherWrite; var directory=Path.GetDirectoryName(path) ?? throw new ArgumentException();
        if ((File.GetUnixFileMode(path)&writable)!=0 || (File.GetUnixFileMode(directory)&writable)!=0) throw new ArgumentException();
        var bytes=new byte[8193];
        try
        {
            using var file=File.OpenRead(path); var count=0; int read;
            while (count<bytes.Length && (read=file.Read(bytes,count,bytes.Length-count))!=0) count+=read;
            if (count is <1 or >8192 || bytes.AsSpan(0,count).IndexOf("PRIVATE KEY"u8)>=0) throw new ArgumentException();
            using var rsa=RSA.Create(); rsa.ImportFromPem(new UTF8Encoding(false,true).GetString(bytes,0,count));
            if (rsa.KeySize<2048) throw new ArgumentException(); return rsa.ExportSubjectPublicKeyInfo();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<ReceiverTokenEvidence?> ValidateAsync(string token,CancellationToken ct=default)
    {
        if ((jwks is null && (DateTimeOffset.UtcNow.ToUnixTimeSeconds()>=validUntil || Stopwatch.GetElapsedTime(loaded)>=TimeSpan.FromMinutes(5))) ||
            string.IsNullOrEmpty(token) || token.Length>16384 || token.Count(c => c=='.')!=2) return null;
        byte[]? headerBytes=null,payloadBytes=null;
        try
        {
            var handler=new JsonWebTokenHandler(); if (!handler.CanReadToken(token)) return null;
            var jwt=handler.ReadJsonWebToken(token); headerBytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedHeader); payloadBytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload);
            using var header=JsonDocument.Parse(headerBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
            using var payload=JsonDocument.Parse(payloadBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var h=header.RootElement; var p=payload.RootElement;
            if (h.ValueKind!=JsonValueKind.Object || p.ValueKind!=JsonValueKind.Object ||
                !h.TryGetProperty("alg",out var alg) || alg.ValueKind!=JsonValueKind.String || !alg.ValueEquals("RS256") ||
                !h.TryGetProperty("kid",out var kid) || kid.ValueKind!=JsonValueKind.String || kid.GetString() is not { Length:>0 } tokenKey ||
                (jwks is null && tokenKey!=keyId) || h.TryGetProperty("crit",out _) || h.TryGetProperty("jku",out _) || h.TryGetProperty("jwk",out _) || h.TryGetProperty("x5u",out _) ||
                !p.TryGetProperty("iss",out var iss) || iss.ValueKind!=JsonValueKind.String || !iss.ValueEquals(issuer) ||
                !p.TryGetProperty("typ",out var typ) || typ.ValueKind!=JsonValueKind.String || !typ.ValueEquals("Bearer") ||
                !p.TryGetProperty("client_id",out var client) || client.ValueKind!=JsonValueKind.String || !client.ValueEquals(clientId) ||
                !p.TryGetProperty("aud",out var aud) || !ValidAudience(aud,audience) ||
                !p.TryGetProperty("exp",out var exp) || exp.ValueKind!=JsonValueKind.Number || !exp.TryGetInt64(out var expiry) ||
                (p.TryGetProperty("nbf",out var nbf) && (nbf.ValueKind!=JsonValueKind.Number || !nbf.TryGetInt64(out _))) ||
                !p.TryGetProperty("scope",out var scope) || scope.ValueKind!=JsonValueKind.String || scope.GetString() is not { Length:>0 } scopeText) return null;
            var scopes=scopeText.Split(' ');
            if (scopes.Any(part => part.Length==0 || part.Any(c => c<'!' || c>'~' || c is '"' or '\\')) || !scopes.Contains("demo.actions.invoke",StringComparer.Ordinal)) return null;
            using var live=jwks is null ? null : await jwks.FetchAsync(ct);
            if (jwks is not null && live is null) return null;
            using var rsa=jwks is null ? RSA.Create() : null;
            SecurityKey? selected;
            if (rsa is not null)
            {
                rsa.ImportSubjectPublicKeyInfo(publicKey!,out var read); if (read!=publicKey!.Length) return null;
                selected=new RsaSecurityKey(rsa) { KeyId=keyId };
            }
            else selected=live!.Keys.SingleOrDefault(key => key.KeyId==tokenKey);
            if (selected is null) return null;
            var result=await handler.ValidateTokenAsync(token,new TokenValidationParameters {
                ValidateIssuer=true,ValidIssuer=issuer,IssuerValidator=(value,_,_) => string.Equals(value,issuer,StringComparison.Ordinal) ? value : throw new SecurityTokenInvalidIssuerException(),
                ValidateAudience=true,ValidAudience=audience,IgnoreTrailingSlashWhenValidatingAudience=false,
                ValidateIssuerSigningKey=true,IssuerSigningKey=selected,RequireSignedTokens=true,TryAllIssuerSigningKeys=false,
                ValidateLifetime=true,RequireExpirationTime=true,ClockSkew=TimeSpan.Zero,ValidAlgorithms=[SecurityAlgorithms.RsaSha256],CryptoProviderFactory=new CryptoProviderFactory { CacheSignatureProviders=false }
            });
            var evidence=new ReceiverTokenEvidence(expiry,nbf.ValueKind==JsonValueKind.Number ? nbf.GetInt64() : null,validUntil,live?.Started ?? loaded,live is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(5));
            return result.IsValid && evidence.IsFresh && (live is null || live.IsFresh) ? evidence : null;
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or InvalidOperationException or SecurityTokenException or CryptographicException) { return null; }
        finally { if (headerBytes is not null) CryptographicOperations.ZeroMemory(headerBytes); if (payloadBytes is not null) CryptographicOperations.ZeroMemory(payloadBytes); }
    }
    private static bool ValidAudience(JsonElement value,string expected)
    {
        if (value.ValueKind==JsonValueKind.String) return value.ValueEquals(expected);
        if (value.ValueKind!=JsonValueKind.Array) return false;
        var set=new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray()) if (item.ValueKind!=JsonValueKind.String || item.GetString() is not { Length:>0 } text || !set.Add(text)) return false;
        return set.Contains(expected);
    }
    public void Dispose() => jwks?.Dispose();
    public override string ToString() => nameof(ReceiverTokenProfile);
}
