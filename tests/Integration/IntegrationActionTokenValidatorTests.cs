using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Api.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationActionTokenValidatorTests
{
    private const string Issuer="https://issuer.example",Audience="https://receiver.example";
    private static string Payload(string? client="client-1",string? typ="Bearer",string? issuer=Issuer,string? audience=Audience,long? expiry=null,string? scope="demo.read demo.write") =>
        JsonSerializer.Serialize(new Dictionary<string,object?> { ["iss"]=issuer,["aud"]=audience,["typ"]=typ,["client_id"]=client,["exp"]=expiry ?? DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),["scope"]=scope });
    private static string Sign(string payload,SecurityKey key,string algorithm=SecurityAlgorithms.RsaSha256) => new JsonWebTokenHandler().CreateToken(payload,new SigningCredentials(key,algorithm));

    [Theory]
    [InlineData(null, false)]
    [InlineData("other", false)]
    [InlineData("client-1", true)]
    public async Task Module_identity_requires_the_signed_authorized_party(string? party, bool expected)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "module-key" };
        var payload = party is null ? Payload() : Payload().Insert(1, $"\"azp\":\"{party}\",");
        var result = await IntegrationActionTokenValidator.ValidateAsync(Sign(payload,key), Issuer, Audience,
            [key], [SecurityAlgorithms.RsaSha256], requireAuthorizedParty: true);
        Assert.Equal(expected, result is not null);
    }

    [Fact]
    public async Task Invalid_signature_does_not_poison_later_validation_with_reloaded_public_key()
    {
        using var signing=RSA.Create(2048); var signingKey=new RsaSecurityKey(signing) { KeyId="key-1" };
        var token=Sign(Payload(),signingKey); var parameters=signing.ExportParameters(false);
        using (var first=RSA.Create())
        {
            first.ImportParameters(parameters); var key=new RsaSecurityKey(first) { KeyId="key-1" };
            Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(token+"x",Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
        }
        using var second=RSA.Create(); second.ImportParameters(parameters);
        var reloaded=new RsaSecurityKey(second) { KeyId="key-1" };
        Assert.NotNull(await IntegrationActionTokenValidator.ValidateAsync(token,Issuer,Audience,[reloaded],[SecurityAlgorithms.RsaSha256]));
    }

    [Fact]
    public async Task Validates_signed_token_and_returns_only_verified_binding_claims()
    {
        using var rsa=RSA.Create(2048); var key=new RsaSecurityKey(rsa) { KeyId="key-1" };
        var token=Sign(Payload(),key);
        var result=await IntegrationActionTokenValidator.ValidateAsync(token,Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]);
        Assert.NotNull(result); Assert.Equal("client-1",result.ClientId); Assert.Equal(Issuer,result.Issuer); Assert.Equal(Audience,result.Audience);
        Assert.Equal(new[] { "demo.read","demo.write" },result.Scopes); Assert.Null(result.NotBefore);
        Assert.True(CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(token)),result.TokenHash.AsSpan()));
        var notBefore=DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        var withNotBefore=Payload().Insert(1,$"\"nbf\":{notBefore},");
        var timed=await IntegrationActionTokenValidator.ValidateAsync(Sign(withNotBefore,key),Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]);
        Assert.NotNull(timed); Assert.Equal(notBefore,timed.NotBefore?.ToUnixTimeSeconds());
        Assert.DoesNotContain(token,result.ToString());
    }

    [Fact]
    public async Task Rejects_wrong_identity_lifetime_purpose_and_untrusted_key()
    {
        using var rsa=RSA.Create(2048); using var other=RSA.Create(2048);
        var key=new RsaSecurityKey(rsa) { KeyId="key-1" }; var wrong=new RsaSecurityKey(other) { KeyId="key-1" };
        foreach (var payload in new[] { Payload(client:null),Payload(client:""),Payload(typ:"ID"),Payload(typ:null),Payload(issuer:"https://other.example"),Payload(audience:"https://other.example"),Payload(expiry:DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()),Payload(scope:"demo.read  demo.write") })
            Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(payload,key),Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(Payload(),key),Issuer,Audience,[wrong],[SecurityAlgorithms.RsaSha256]));
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(Payload(),key),Issuer,Audience,[key],["HS256"]));
    }

    [Fact]
    public async Task Rejects_duplicate_claims_ambiguous_keys_and_missing_kid()
    {
        using var rsa=RSA.Create(2048); using var second=RSA.Create(2048);
        var key=new RsaSecurityKey(rsa) { KeyId="key-1" }; var duplicateKey=new RsaSecurityKey(second) { KeyId="key-1" };
        var payload=Payload().Insert(1,"\"client_id\":\"other\",");
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(payload,key),Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(Payload(),key),Issuer,Audience,[key,duplicateKey],[SecurityAlgorithms.RsaSha256]));
        var noKid=new RsaSecurityKey(rsa);
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(Payload(),noKid),Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
    }
    [Fact]
    public async Task Rejects_duplicate_jose_headers_untrusted_key_id_and_symmetric_algorithms()
    {
        using var rsa=RSA.Create(2048); var key=new RsaSecurityKey(rsa) { KeyId="key-1" };
        static string Manual(RSA rsa,string header,string payload)
        {
            var encoded=Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(header))+"."+Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload));
            var signature=rsa.SignData(Encoding.ASCII.GetBytes(encoded),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            return encoded+"."+Base64UrlEncoder.Encode(signature);
        }
        var duplicate=Manual(rsa,"{\"alg\":\"RS256\",\"alg\":\"RS256\",\"kid\":\"key-1\"}",Payload());
        var critical=Manual(rsa,"{\"alg\":\"RS256\",\"kid\":\"key-1\",\"crit\":[\"custom\"],\"custom\":true}",Payload());
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(duplicate,Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(critical,Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
        var wrongKid=new RsaSecurityKey(rsa) { KeyId="different" };
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(Payload(),wrongKid),Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
        var symmetric=new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId="sym" };
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(Payload(),symmetric,SecurityAlgorithms.HmacSha256),Issuer,Audience,[symmetric],[SecurityAlgorithms.HmacSha256]));
    }

    [Fact]
    public async Task Rejects_non_scalar_identity_invalid_time_and_duplicate_audience()
    {
        using var rsa=RSA.Create(2048); var key=new RsaSecurityKey(rsa) { KeyId="key-1" };
        var invalid=new[]
        {
            Payload().Replace("\"client_id\":\"client-1\"","\"client_id\":[\"client-1\"]",StringComparison.Ordinal),
            Payload().Replace("\"aud\":\"https://receiver.example\"","\"aud\":[\"https://receiver.example\",\"https://receiver.example\"]",StringComparison.Ordinal),
            Payload().Insert(1,$"\"nbf\":{DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()},"),
            Payload().Insert(1,"\"unused\":1,\"unused\":2,")
        };
        foreach (var payload in invalid) Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(Sign(payload,key),Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]));
    }
}
