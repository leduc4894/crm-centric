using System.Net.Security;
using System.Text.Json;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IssuerAuthorityRequestTests
{
    [Theory]
    [InlineData("target")]
    [InlineData("cert_sha256")]
    [InlineData("actor")]
    [InlineData("realm")]
    [InlineData("scope")]
    public void Preparation_rejects_caller_supplied_authority_fields(string extra)
    {
        var body = Request();
        body[extra] = "fixture";
        var denial = Assert.Throws<BootstrapProcessingException>(() =>
            IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(body)));
        Assert.Equal("INSTALL_ISSUER_REQUEST_INVALID", denial.Reason);
        Assert.NotEqual(Guid.Empty, denial.CorrelationId);
    }

    [Fact]
    public void Preparation_uses_only_identifiers_and_a_positive_lease()
    {
        var body = Request();
        var parsed = IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(body));
        Assert.Equal(body["tenantId"], parsed.Tenant);
        Assert.Equal(body["workId"], parsed.Work);
        Assert.Equal(body["correlationId"], parsed.Correlation);
        body["operation"] = "enable";
        Assert.Throws<BootstrapProcessingException>(() => IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(body)));
        body["operation"] = "prepare";
        body["leaseToken"] = 0;
        Assert.Throws<BootstrapProcessingException>(() => IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(body)));
    }

    [Fact]
    public async Task Unauthenticated_connection_is_rejected_before_opening_the_database()
    {
        var request = IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(Request()));
        using var stream = new SslStream(new MemoryStream());
        using var connection = new Npgsql.NpgsqlConnection();
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() =>
            IssuerAuthorityLeaseReader.ResolveAsync(connection, "authority", "app", request, stream, [], default));
        Assert.Equal("INSTALL_ISSUER_PEER_INVALID", error.Reason);
        Assert.Equal(request.Correlation, error.CorrelationId);
    }

    private static Dictionary<string,object> Request() => new() {
        ["tenantId"]=Guid.NewGuid(), ["installationId"]=Guid.NewGuid(), ["workId"]=Guid.NewGuid(),
        ["leaseToken"]=1L, ["operation"]="prepare", ["correlationId"]=Guid.NewGuid()
    };
}
