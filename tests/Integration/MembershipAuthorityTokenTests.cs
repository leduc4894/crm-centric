using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;
using Platform.Api.Identity;
using Xunit;

namespace Integration;

public sealed class MembershipAuthorityTokenTests
{
    [Fact]
    public async Task Membership_authority_token_denies_duplicate_claims_wrong_keys_and_invalid_lifetimes()
    {
        using var rsa=RSA.Create(2048);
        var key=new RsaSecurityKey(rsa){KeyId="fixture"};
        const string issuer="https://fixture.invalid/realm";
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims=new JsonObject {["iss"]=issuer,["aud"]="membership-authority",["azp"]="crm-api",["sub"]="user",
            ["sid"]="session",["typ"]="Bearer",["iat"]=now,["exp"]=now+55};
        const string header="""{"alg":"RS256","kid":"fixture"}""";
        string Sign(string h,string body)
        {
            var signed=Base64UrlEncoder.Encode(h)+"."+Base64UrlEncoder.Encode(body);
            return signed+"."+Base64UrlEncoder.Encode(rsa.SignData(Encoding.ASCII.GetBytes(signed),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
        }
        var good=Sign(header,claims.ToJsonString());
        Assert.NotNull(await MembershipAuthorityToken.VerifyAsync(good,issuer,[key]));
        Assert.Null(await MembershipAuthorityToken.VerifyAsync(good,issuer,[]));
        Assert.Null(await MembershipAuthorityToken.VerifyAsync(Sign(header,claims.ToJsonString()[..^1]+",\"azp\":\"crm-api\"}"),issuer,[key]));
        Assert.Null(await MembershipAuthorityToken.VerifyAsync(Sign(header[..^1]+",\"kid\":\"fixture\"}",claims.ToJsonString()),issuer,[key]));
        foreach (var clone in new[]{
            With("aud",new JsonArray("membership-authority","crm-api")), With("azp","peer"), With("sid",""),
            With("exp",now+61),With("exp",now-1),With("iat",now+2),With("typ","ID")})
            Assert.Null(await MembershipAuthorityToken.VerifyAsync(Sign(header,clone.ToJsonString()),issuer,[key]));

        JsonObject With(string name,JsonNode? value)
        {
            var copy=claims.DeepClone().AsObject(); copy[name]=value; return copy;
        }
    }
}
