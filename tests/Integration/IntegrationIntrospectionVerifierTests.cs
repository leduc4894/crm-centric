using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Api.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationIntrospectionVerifierTests
{
    private const string Issuer="https://issuer.example",Audience="https://receiver.example";
    private static async Task<VerifiedIntegrationActionToken> Verified()
    {
        using var rsa=RSA.Create(2048); var key=new RsaSecurityKey(rsa) { KeyId="key-1" };
        var payload=new JsonObject { ["iss"]=Issuer,["aud"]=Audience,["typ"]="Bearer",["client_id"]="client-1",["exp"]=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),["scope"]="demo.read demo.write" };
        var token=new JsonWebTokenHandler().CreateToken(payload.ToJsonString(),new SigningCredentials(key,SecurityAlgorithms.RsaSha256));
        return (await IntegrationActionTokenValidator.ValidateAsync(token,Issuer,Audience,[key],[SecurityAlgorithms.RsaSha256]))!;
    }
    private static JsonObject Response(VerifiedIntegrationActionToken token) => new()
    { ["active"]=true,["iss"]=Issuer,["client_id"]="client-1",["aud"]=Audience,["exp"]=token.ExpiresAt.ToUnixTimeSeconds(),["scope"]="demo.write demo.read" };
    private static byte[] Encode(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());

    [Theory]
    [InlineData(null, false)]
    [InlineData("other", false)]
    [InlineData("client-1", true)]
    public async Task Module_introspection_requires_matching_authorized_party(string? party, bool expected)
    {
        var token = (await Verified()) with { RequiresAuthorizedParty = true };
        var response = Response(token);
        if (party is not null) response["azp"] = party;
        Assert.Equal(expected, IntegrationIntrospectionVerifier.Matches(Encode(response),token));
    }

    [Fact]
    public async Task Accepts_active_exact_binding_and_scope_set()
    {
        var token=await Verified(); Assert.True(IntegrationIntrospectionVerifier.Matches(Encode(Response(token)),token));
    }

    [Theory]
    [InlineData("active")]
    [InlineData("iss")]
    [InlineData("client_id")]
    [InlineData("aud")]
    [InlineData("exp")]
    [InlineData("scope")]
    public async Task Rejects_inactive_or_inconsistent_binding(string field)
    {
        var token=await Verified(); var response=Response(token);
        response[field]=field switch { "active" => JsonValue.Create(false),"exp" => JsonValue.Create(token.ExpiresAt.ToUnixTimeSeconds()+1), _ => JsonValue.Create("other") };
        Assert.False(IntegrationIntrospectionVerifier.Matches(Encode(response),token));
    }

    [Fact]
    public async Task Rejects_duplicate_missing_and_oversized_response()
    {
        var token=await Verified(); var response=Response(token); var json=response.ToJsonString();
        Assert.False(IntegrationIntrospectionVerifier.Matches(Encoding.UTF8.GetBytes(json.Insert(1,"\"active\":true,")),token));
        response.Remove("client_id"); Assert.False(IntegrationIntrospectionVerifier.Matches(Encode(response),token));
        Assert.False(IntegrationIntrospectionVerifier.Matches(new byte[16385],token));
    }
}
