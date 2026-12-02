using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventSchemaPolicyTests
{
    [Fact]
    public void Accepts_bounded_schema_with_local_reference_and_valid_pointer()
    {
        var schema = """{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","properties":{"email":{"$ref":"#/$defs/address"}},"$defs":{"address":{"type":"string"}}}""";
        Assert.True(DirectEventSchemaPolicy.IsValid(Encoding.UTF8.GetBytes(schema), "/email"));
    }

    [Theory]
    [InlineData("{\"$ref\":\"https://outside.example/schema\"}", "/email")]
    [InlineData("{\"$ref\":\"#\"}", "/email")]
    [InlineData("{\"$id\":\"https://outside.example\"}", "/email")]
    [InlineData("{\"type\":\"not-a-type\"}", "/email")]
    [InlineData("{\"type\":\"string\",\"pattern\":\"(a+)+$\"}", "/email")]
    [InlineData("{\"patternProperties\":{\"(a+)+$\":{\"type\":\"string\"}}}", "/email")]
    [InlineData("{\"type\":\"object\",\"type\":\"string\"}", "/email")]
    [InlineData("{\"type\":\"object\"}", "email")]
    [InlineData("{\"type\":\"object\"}", "/email~2bad")]
    public void Rejects_unsafe_schema_or_pointer(string schema, string pointer)
    {
        Assert.False(DirectEventSchemaPolicy.IsValid(Encoding.UTF8.GetBytes(schema), pointer));
    }
}
