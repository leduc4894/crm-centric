using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationChallengeVerifierTests
{
    private static (byte[] Key,JsonNode Response,InstallationChallengeBinding Binding) Fixture()
    {
        var path=Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/installation-challenge-public.json");
        var root=JsonNode.Parse(File.ReadAllBytes(path))!;
        var response=root["response"]!.DeepClone();
        var expiry=response["expiresAt"]!.GetValue<long>();
        return (Convert.FromHexString(root["keyHex"]!.GetValue<string>()),response,
            new("com.example.demo",Guid.Parse(response["challengeId"]!.GetValue<string>()),Guid.Parse(response["installationId"]!.GetValue<string>()),
                response["manifestHash"]!.GetValue<string>(),response["nonce"]!.GetValue<string>(),expiry-120,expiry));
    }

    [Fact]
    public void Accepts_public_independent_vector_only_for_exact_live_binding()
    {
        var (key,response,binding)=Fixture();
        var bytes=Encoding.UTF8.GetBytes(response.ToJsonString());
        Assert.DoesNotContain(binding.Nonce,binding.ToString());
        Assert.True(InstallationChallengeVerifier.Verify(bytes,key,binding,binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key,binding,binding.ExpiresAt));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key,binding,binding.IssuedAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,new byte[32],binding,binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key,binding with { InstallationId=Guid.NewGuid() },binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key,binding with { ModuleId="other.module" },binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key,binding with { IssuedAt=binding.ExpiresAt-121 },binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key.AsSpan(0,31),binding,binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(bytes,key,binding with { Nonce=binding.Nonce+"=" },binding.ExpiresAt-1));
    }

    [Fact]
    public void Challenge_request_contains_only_exact_contract_fields_and_rejects_invalid_binding()
    {
        var (_,response,binding)=Fixture();
        var issued=new IssuedInstallationChallenge(binding.ChallengeId,binding.ModuleId,binding.InstallationId,binding.ManifestHash,binding.Nonce,binding.IssuedAt,binding.ExpiresAt);
        using var document=JsonDocument.Parse(InstallationChallengeRequest.Serialize(issued));
        var root=document.RootElement;
        Assert.Equal(6,root.GetPropertyCount());
        foreach (var property in new[] { "challengeId","installationId","manifestHash","source","nonce","expiresAt" })
            Assert.Equal(response[property]!.ToJsonString(),root.GetProperty(property).GetRawText());
        Assert.Throws<ArgumentException>(() => InstallationChallengeRequest.Serialize(issued with { ModuleId="bad/module" }));
        Assert.Throws<ArgumentException>(() => InstallationChallengeRequest.Serialize(issued with { Nonce=issued.Nonce+"=" }));
        Assert.Throws<ArgumentException>(() => InstallationChallengeRequest.Serialize(issued with { ExpiresAt=issued.IssuedAt+121 }));
    }

    [Theory]
    [InlineData("challengeId","e731e675-71c1-4bac-9ee7-c30cf3d9156f")]
    [InlineData("installationId","75629fa8-bcb4-47d7-938f-393236a7cc02")]
    [InlineData("manifestHash","bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("source","/modules/com.example.other/installations/75629fa8-bcb4-47d7-938f-393236a7cc01")]
    [InlineData("nonce","BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA")]
    [InlineData("signature","AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Rejects_changed_fields(string field,string value)
    {
        var (key,response,binding)=Fixture(); response[field]=value;
        Assert.False(InstallationChallengeVerifier.Verify(Encoding.UTF8.GetBytes(response.ToJsonString()),key,binding,binding.ExpiresAt-1));
    }

    [Fact]
    public void Rejects_duplicate_unknown_noncanonical_and_oversized_response()
    {
        var (key,response,binding)=Fixture();
        var text=response.ToJsonString();
        var duplicate=text.Insert(1,"\"challengeId\":\"e731e675-71c1-4bac-9ee7-c30cf3d9156e\",");
        Assert.False(InstallationChallengeVerifier.Verify(Encoding.UTF8.GetBytes(duplicate),key,binding,binding.ExpiresAt-1));
        response["extra"]="x";
        Assert.False(InstallationChallengeVerifier.Verify(Encoding.UTF8.GetBytes(response.ToJsonString()),key,binding,binding.ExpiresAt-1));
        response.AsObject().Remove("extra"); response["signature"]=response["signature"]!.GetValue<string>()+"=";
        Assert.False(InstallationChallengeVerifier.Verify(Encoding.UTF8.GetBytes(response.ToJsonString()),key,binding,binding.ExpiresAt-1));
        var (_,changedExpiry,_)=Fixture(); changedExpiry["expiresAt"]=binding.ExpiresAt+1;
        Assert.False(InstallationChallengeVerifier.Verify(Encoding.UTF8.GetBytes(changedExpiry.ToJsonString()),key,binding,binding.ExpiresAt-1));
        var (_,uppercase,_)=Fixture(); uppercase["challengeId"]=binding.ChallengeId.ToString("D").ToUpperInvariant();
        Assert.False(InstallationChallengeVerifier.Verify(Encoding.UTF8.GetBytes(uppercase.ToJsonString()),key,binding,binding.ExpiresAt-1));
        Assert.False(InstallationChallengeVerifier.Verify(new byte[4097],key,binding,binding.ExpiresAt-1));
    }
}
