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

    [Fact]
    public async Task Mutual_tls_verifies_the_current_crl_peer_and_pinned_server()
    {
        await using var tls = await Integration.Fixtures.IssuerAuthorityTlsFixture.StartAsync();
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyChain(tls.Client,[tls.Root],DateTimeOffset.UtcNow));
        var unavailable = await Record.ExceptionAsync(() => tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,(_,_) => Task.FromResult(true)));
        Assert.True(unavailable is System.Security.Authentication.AuthenticationException or IOException);
        tls.PrimeCurrentCrl();
        Assert.NotNull(IntegrationReceiverCertificateVerifier.VerifyChain(tls.Client,[tls.Root],DateTimeOffset.UtcNow));
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyChain(tls.Revoked,[tls.Root],DateTimeOffset.UtcNow));
        var revoked = await Record.ExceptionAsync(() => tls.ExchangeAsync(tls.Revoked,tls.ServerFingerprint,(_,_) => Task.FromResult(true)));
        Assert.True(revoked is System.Security.Authentication.AuthenticationException or IOException);
        var observed = await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,
            (stream, _) => Task.FromResult(stream.RemoteCertificate!.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)));
        Assert.Equal(tls.Client.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), observed);
        await Assert.ThrowsAnyAsync<System.Security.Authentication.AuthenticationException>(() =>
            tls.ExchangeAsync(tls.Client,new byte[32],(_,_) => Task.FromResult(true)));
    }

    private static Dictionary<string,object> Request() => new() {
        ["tenantId"]=Guid.NewGuid(), ["installationId"]=Guid.NewGuid(), ["workId"]=Guid.NewGuid(),
        ["leaseToken"]=1L, ["operation"]="prepare", ["correlationId"]=Guid.NewGuid()
    };
}
