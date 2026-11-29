using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

// This independent receiver validates only signature and claim evidence. The
// issuer's claim immutability, live revocation, CRM gate and atomic effect are
// separate mandatory checks; successful validation never authorizes an action.
internal sealed class ReceiverTokenProfile(string issuer,string audience,string clientId,string keyId,byte[] publicKey,long validUntil)
{
    private readonly long loaded=Stopwatch.GetTimestamp();

    internal static ReceiverTokenProfile? Load(IConfiguration configuration)
    {
        string[] names=["Issuer","Audience","ClientId","KeyId","PublicKeyFile","KeyValidUntil"];
        var values=names.Select(name => configuration["DemoModule:Auth:"+name]).ToArray();
        if (values.All(string.IsNullOrEmpty)) return null;
        if (values.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException();
        var issuer=values[0]!; var audience=values[1]!; var clientId=values[2]!; var keyId=values[3]!; var path=values[4]!;
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!Uri.TryCreate(issuer,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps || uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0 ||
            issuer.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || audience.Length>2048 || clientId.Length>512 || keyId.Length>256 ||
            new[] { audience,clientId,keyId }.Any(value => value.Any(char.IsControl)) || !Path.IsPathFullyQualified(path) || new FileInfo(path).Length is <1 or >8192 ||
            !long.TryParse(values[5],out var until) || until<=now || until>now+300) throw new ArgumentException();
        return new(issuer,audience,clientId,keyId,ReadPublicKey(path),until);
    }

    private static byte[] ReadPublicKey(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var writable=UnixFileMode.GroupWrite|UnixFileMode.OtherWrite;
        var directory=Path.GetDirectoryName(path) ?? throw new ArgumentException();
        if ((File.GetUnixFileMode(path)&writable)!=0 || (File.GetUnixFileMode(directory)&writable)!=0) throw new ArgumentException();
        var bytes=new byte[8193];
        try
        {
            using var file=File.OpenRead(path); var count=0; int read;
            while (count<bytes.Length && (read=file.Read(bytes,count,bytes.Length-count))!=0) count+=read;
            if (count is <1 or >8192 || bytes.AsSpan(0,count).IndexOf("PRIVATE KEY"u8)>=0) throw new ArgumentException();
            using var rsa=RSA.Create(); rsa.ImportFromPem(new UTF8Encoding(false,true).GetString(bytes,0,count));
            if (rsa.KeySize<2048) throw new ArgumentException();
            return rsa.ExportSubjectPublicKeyInfo();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<bool> ValidateAsync(string token)
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds()>=validUntil || Stopwatch.GetElapsedTime(loaded)>=TimeSpan.FromMinutes(5) ||
            string.IsNullOrEmpty(token) || token.Length>16384 || token.Count(c => c=='.')!=2) return false;
        byte[]? headerBytes=null,payloadBytes=null;
        try
        {
            var handler=new JsonWebTokenHandler();
            if (!handler.CanReadToken(token)) return false;
            var jwt=handler.ReadJsonWebToken(token);
            headerBytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedHeader); payloadBytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload);
            using var header=JsonDocument.Parse(headerBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
            using var payload=JsonDocument.Parse(payloadBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var h=header.RootElement; var p=payload.RootElement;
            if (h.ValueKind!=JsonValueKind.Object || p.ValueKind!=JsonValueKind.Object ||
                !h.TryGetProperty("alg",out var alg) || alg.ValueKind!=JsonValueKind.String || !alg.ValueEquals("RS256") ||
                !h.TryGetProperty("kid",out var kid) || kid.ValueKind!=JsonValueKind.String || !kid.ValueEquals(keyId) ||
                h.TryGetProperty("crit",out _) || h.TryGetProperty("jku",out _) || h.TryGetProperty("jwk",out _) || h.TryGetProperty("x5u",out _) ||
                !p.TryGetProperty("iss",out var iss) || iss.ValueKind!=JsonValueKind.String || !iss.ValueEquals(issuer) ||
                !p.TryGetProperty("typ",out var typ) || typ.ValueKind!=JsonValueKind.String || !typ.ValueEquals("Bearer") ||
                !p.TryGetProperty("client_id",out var client) || client.ValueKind!=JsonValueKind.String || !client.ValueEquals(clientId) ||
                !p.TryGetProperty("aud",out var aud) || !ValidAudience(aud,audience) ||
                !p.TryGetProperty("exp",out var exp) || exp.ValueKind!=JsonValueKind.Number || !exp.TryGetInt64(out var expiry) ||
                (p.TryGetProperty("nbf",out var nbf) && (nbf.ValueKind!=JsonValueKind.Number || !nbf.TryGetInt64(out _))) ||
                !p.TryGetProperty("scope",out var scope) || scope.ValueKind!=JsonValueKind.String || scope.GetString() is not { Length:>0 } scopeText) return false;
            var scopes=scopeText.Split(' ');
            if (scopes.Any(part => part.Length==0 || part.Any(c => c<'!' || c>'~' || c is '"' or '\\')) ||
                !scopes.Contains("demo.actions.invoke",StringComparer.Ordinal)) return false;
            using var rsa=RSA.Create(); rsa.ImportSubjectPublicKeyInfo(publicKey,out var read); if (read!=publicKey.Length) return false;
            var key=new RsaSecurityKey(rsa) { KeyId=keyId };
            var result=await handler.ValidateTokenAsync(token,new TokenValidationParameters {
                ValidateIssuer=true,ValidIssuer=issuer,IssuerValidator=(value,_,_) => string.Equals(value,issuer,StringComparison.Ordinal) ? value : throw new SecurityTokenInvalidIssuerException(),
                ValidateAudience=true,ValidAudience=audience,IgnoreTrailingSlashWhenValidatingAudience=false,
                ValidateIssuerSigningKey=true,IssuerSigningKey=key,RequireSignedTokens=true,TryAllIssuerSigningKeys=false,
                ValidateLifetime=true,RequireExpirationTime=true,ClockSkew=TimeSpan.Zero,ValidAlgorithms=[SecurityAlgorithms.RsaSha256],
                CryptoProviderFactory=new CryptoProviderFactory { CacheSignatureProviders=false }
            });
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return result.IsValid && now<expiry && now<validUntil && Stopwatch.GetElapsedTime(loaded)<TimeSpan.FromMinutes(5);
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or InvalidOperationException or SecurityTokenException or CryptographicException)
        { return false; }
        finally { if (headerBytes is not null) CryptographicOperations.ZeroMemory(headerBytes); if (payloadBytes is not null) CryptographicOperations.ZeroMemory(payloadBytes); }
    }

    private static bool ValidAudience(JsonElement value,string expected)
    {
        if (value.ValueKind==JsonValueKind.String) return value.ValueEquals(expected);
        if (value.ValueKind!=JsonValueKind.Array) return false;
        var set=new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind!=JsonValueKind.String || item.GetString() is not { Length:>0 } text || !set.Add(text)) return false;
        return set.Contains(expected);
    }
    public override string ToString() => nameof(ReceiverTokenProfile);
}
