using System.Text;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationHealthVerifierTests
{
    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("Application/JSON; charset=\"UTF-8\"")]
    public void Accepts_exact_healthy_json(string contentType) =>
        Assert.True(InstallationHealthVerifier.IsHealthy(200,contentType,"{\"status\":\"ok\"}"u8.ToArray()));

    [Theory]
    [InlineData(201,"application/json","{\"status\":\"ok\"}")]
    [InlineData(302,"application/json","{\"status\":\"ok\"}")]
    [InlineData(200,"text/plain","{\"status\":\"ok\"}")]
    [InlineData(200,"application/json; charset=ascii","{\"status\":\"ok\"}")]
    [InlineData(200,"application/json; charset=utf-8; charset=utf-8","{\"status\":\"ok\"}")]
    [InlineData(200,"application/json; x=y","{\"status\":\"ok\"}")]
    [InlineData(200,"application/json","{\"status\":\"bad\"}")]
    [InlineData(200,"application/json","{\"status\":\"ok\",\"extra\":true}")]
    [InlineData(200,"application/json","{\"status\":\"ok\",\"status\":\"ok\"}")]
    [InlineData(200,"application/json","[]")]
    public void Rejects_unhealthy_or_ambiguous_response(int status,string contentType,string body) =>
        Assert.False(InstallationHealthVerifier.IsHealthy(status,contentType,Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void Rejects_missing_type_invalid_utf8_and_oversized_body()
    {
        Assert.False(InstallationHealthVerifier.IsHealthy(200,null,"{\"status\":\"ok\"}"u8.ToArray()));
        Assert.False(InstallationHealthVerifier.IsHealthy(200,"application/json",new byte[] { 0xff }));
        Assert.False(InstallationHealthVerifier.IsHealthy(200,"application/json",new byte[4097]));
    }
}
