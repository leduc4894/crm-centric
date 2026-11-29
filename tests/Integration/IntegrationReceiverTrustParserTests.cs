using System.Text;
using System.Text.Json.Nodes;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationReceiverTrustParserTests
{
    private static JsonObject Snapshot()
    {
        var receiver=Guid.NewGuid();
        return new JsonObject
        {
            ["receivers"]=new JsonArray(new JsonObject { ["id"]=receiver.ToString("D"),["certificateSha256"]=new string('a',64),["status"]="active" }),
            ["bindings"]=new JsonArray(new JsonObject { ["issuer"]="https://issuer.example/",["clientId"]="module-client",["audience"]="receiver-audience",["receiverId"]=receiver.ToString("D"),
                ["tenantId"]=Guid.NewGuid().ToString("D"),["installationId"]=Guid.NewGuid().ToString("D"),["generationId"]=Guid.NewGuid().ToString("D"),["scopes"]=new JsonArray("demo.read"),["status"]="active" })
        };
    }
    private static byte[] Bytes(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());
    [Fact]
    public void Parses_unique_operator_mapping_without_disclosing_contents()
    {
        var data=Snapshot(); var snapshot=IntegrationReceiverTrustParser.Parse(Bytes(data));
        Assert.Single(snapshot.Receivers); Assert.Single(snapshot.Bindings);
        Assert.DoesNotContain("module-client",snapshot.ToString());
    }
    [Fact]
    public void Rejects_ambiguous_bindings_duplicate_certificates_and_unknown_receivers()
    {
        var data=Snapshot(); var bindings=data["bindings"]!.AsArray(); bindings.Add(bindings[0]!.DeepClone());
        Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
        data=Snapshot(); var receivers=data["receivers"]!.AsArray(); var duplicate=receivers[0]!.DeepClone(); duplicate["id"]=Guid.NewGuid().ToString("D"); receivers.Add(duplicate);
        Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
        data=Snapshot(); data["bindings"]![0]!["receiverId"]=Guid.NewGuid().ToString("D");
        Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
    }
    [Theory]
    [InlineData("tenantId")]
    [InlineData("installationId")]
    [InlineData("generationId")]
    public void One_issuer_client_cannot_belong_to_different_installations_or_generations(string changed)
    {
        var data=Snapshot(); var bindings=data["bindings"]!.AsArray();
        var second=bindings[0]!.DeepClone(); second["audience"]="another-audience"; second[changed]=Guid.NewGuid().ToString("D");
        bindings.Add(second);
        Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
    }

    [Fact]
    public void One_client_may_have_multiple_audiences_for_the_same_installation_and_generation()
    {
        var data=Snapshot(); var bindings=data["bindings"]!.AsArray();
        var second=bindings[0]!.DeepClone(); second["audience"]="another-audience"; bindings.Add(second);
        Assert.Equal(2,IntegrationReceiverTrustParser.Parse(Bytes(data)).Bindings.Length);
    }
    [Fact]
    public void Rejects_duplicate_unknown_invalid_and_oversized_fields()
    {
        var data=Snapshot(); var json=data.ToJsonString();
        Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Encoding.UTF8.GetBytes(json.Insert(1,"\"receivers\":[],"))));
        data["unexpected"]=true; Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
        data=Snapshot(); data["receivers"]![0]!["certificateSha256"]=new string('A',64); Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
        data=Snapshot(); data["bindings"]![0]!["tenantId"]=Guid.Empty.ToString("D"); Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
        data=Snapshot(); data["bindings"]![0]!["scopes"]!.AsArray().Add("demo.read"); Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(Bytes(data)));
        Assert.Throws<InvalidDataException>(() => IntegrationReceiverTrustParser.Parse(new byte[262145]));
    }
}
