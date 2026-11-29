using System.Text;
using System.Text.Json.Nodes;
using Platform.Api.Integration;
using Xunit;

namespace Integration;

public sealed class AuthorizationGateInputTests
{
    private static JsonObject Input() => new()
    {
        ["checkId"]=Guid.NewGuid().ToString("D"), ["actionRunId"]=Guid.NewGuid().ToString("D"),
        ["actionId"]="demo.send.v1", ["actionEndpoint"]="https://module.example/actions/send?x=1&x=2",
        ["requestHash"]=new string('a',64), ["token"]="sensitive-token-marker"
    };
    private static bool Parse(JsonObject value,out AuthorizationGateInput? input) => AuthorizationGateInput.TryParse(Encoding.UTF8.GetBytes(value.ToJsonString()),out input);

    [Fact]
    public void Parses_exact_shape_without_disclosing_token()
    {
        var data=Input(); Assert.True(Parse(data,out var parsed)); Assert.NotNull(parsed);
        Assert.Equal(data["actionEndpoint"]!.GetValue<string>(),parsed.ActionEndpoint.OriginalString);
        Assert.Equal(data["requestHash"]!.GetValue<string>(),parsed.RequestHash);
        Assert.DoesNotContain("sensitive-token-marker",parsed.ToString());
        Assert.DoesNotContain("sensitive-token-marker",System.Text.Json.JsonSerializer.Serialize(parsed));
    }

    [Theory]
    [InlineData("checkId","00000000-0000-0000-0000-000000000000")]
    [InlineData("checkId","ABCDEF01-0000-4000-8000-000000000000")]
    [InlineData("actionRunId","not-a-uuid")]
    [InlineData("actionId","demo.send")]
    [InlineData("actionEndpoint","http://module.example/action")]
    [InlineData("actionEndpoint","https://user@module.example/action")]
    [InlineData("actionEndpoint","https://module.example/action#fragment")]
    [InlineData("actionEndpoint","https://module.example/a b")]
    [InlineData("requestHash","AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("token","")]
    public void Rejects_invalid_fields(string field,string value)
    {
        var data=Input(); data[field]=value; Assert.False(Parse(data,out _));
    }

    [Fact]
    public void Rejects_duplicate_unknown_oversized_and_invalid_json()
    {
        var data=Input(); var encoded=data.ToJsonString();
        Assert.False(AuthorizationGateInput.TryParse(Encoding.UTF8.GetBytes(encoded.Insert(1,"\"checkId\":\"00000000-0000-0000-0000-000000000001\",")),out _));
        data["tenantId"]=Guid.NewGuid().ToString("D"); Assert.False(Parse(data,out _));
        Assert.False(AuthorizationGateInput.TryParse(new byte[32769],out _));
        Assert.False(AuthorizationGateInput.TryParse(new byte[] { 0xff },out _));
        data=Input(); data["token"]=new string('a',16385); Assert.False(Parse(data,out _));
    }
}
