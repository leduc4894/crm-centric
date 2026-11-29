using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Integration.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class KeycloakClientDisableTests
{
    [Fact]
    public async Task Pinned_https_disables_only_the_expected_client_and_requires_trusted_tls()
    {
        await using var network=new PostgresFixture(); await network.InitializeAsync();
        var ranges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse).ToArray();
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && ranges.Any(range => range.Contains(a)));
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=issuer-fixture.test",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddDnsName("issuer-fixture.test"); request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var id=Guid.NewGuid(); var enabled=true; var writes=0; var calls=0; var connections=new HashSet<string>(StringComparer.Ordinal);
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server=builder.Build();
        server.Run(async context => {
            Interlocked.Increment(ref calls);
            lock (connections) connections.Add(context.Connection.Id);
            if (context.Request.Method=="PUT") { Interlocked.Increment(ref writes); enabled=false; context.Response.StatusCode=204; return; }
            context.Response.ContentType="application/json";
            await context.Response.WriteAsync($"{{\"id\":\"{id:D}\",\"clientId\":\"module\",\"enabled\":{enabled.ToString().ToLowerInvariant()}}}");
        });
        await server.StartAsync(); var port=new Uri(server.Urls.Single()).Port;
        var origin=new Uri($"https://issuer-fixture.test:{port}/"); var permitted=new[] { origin.GetLeftPart(UriPartial.Authority) };
        var privateNetwork=new[] { System.Net.IPNetwork.Parse(address+"/32") };
        Task<IPAddress[]> Resolve(string _,CancellationToken __) => Task.FromResult(new[] { address });
        using (var untrusted=KeycloakClientDisable.Create(origin,permitted,privateNetwork,Resolve))
            await Assert.ThrowsAsync<KeycloakClientDisableException>(() => untrusted.DisableAsync("fixture.header.signature","realm",id,"module",Guid.NewGuid(),default));
        Assert.Equal(0,calls);
        using var trusted=KeycloakClientDisable.Create(origin,permitted,privateNetwork,Resolve,certificate);
        var target=new InstallationDisableIssuer(permitted[0]+"/realms/realm","module","audience",permitted[0],"realm",id,Guid.NewGuid());
        Assert.False(await InstallationDisableIssuerAdapter.DisableAsync(target with { AdminOrigin="https://other.example" },permitted[0],"realm",trusted,"fixture.header.signature",default));
        Assert.False(await InstallationDisableIssuerAdapter.DisableAsync(target with { Issuer=permitted[0]+"/realms/other" },permitted[0],"realm",trusted,"fixture.header.signature",default));
        Assert.False(await InstallationDisableIssuerAdapter.DisableAsync(target with { Issuer="https://other.example/realms/realm",AdminOrigin="https://other.example" },"https://other.example","realm",trusted,"fixture.header.signature",default));
        Assert.Equal(0,calls);
        Assert.True(await InstallationDisableIssuerAdapter.DisableAsync(target,permitted[0],"realm",trusted,"fixture.header.signature",default));
        Assert.Equal(1,writes); Assert.False(enabled);
        lock (connections) Assert.Equal(calls,connections.Count);
    }

    [Fact]
    public async Task Lost_disable_response_is_unknown_and_retry_rechecks_the_same_client()
    {
        var id=Guid.NewGuid(); var enabled=true; var writes=0;
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0));
        await using var server=builder.Build();
        server.Run(async context => {
            if (context.Request.Method=="PUT") { Interlocked.Increment(ref writes); enabled=false; context.Abort(); return; }
            context.Response.ContentType="application/json";
            await context.Response.WriteAsync($"{{\"id\":\"{id:D}\",\"clientId\":\"module\",\"enabled\":{enabled.ToString().ToLowerInvariant()}}}");
        });
        await server.StartAsync();
        var port=new Uri(server.Urls.Single()).Port;
        using var client=KeycloakClientDisable.CreateLoopbackFixture(new Uri($"http://127.0.0.1:{port}/"));
        var correlation=Guid.NewGuid(); const string token="fixture.header.signature";
        var error=await Assert.ThrowsAsync<KeycloakClientDisableException>(() => client.DisableAsync(token,"realm",id,"module",correlation,default));
        Assert.Equal(correlation,error.CorrelationId); Assert.Equal("INSTALL_ISSUER_UNAVAILABLE",error.Reason);
        Assert.True(await client.DisableAsync(token,"realm",id,"module",Guid.NewGuid(),default));
        Assert.Equal(1,writes);
    }

    [Fact]
    public async Task Production_connector_rejects_loopback_dns_without_exposing_token()
    {
        var correlation=Guid.NewGuid(); const string token="fixture.header.signature";
        using var client=KeycloakClientDisable.Create(new Uri("https://issuer.example/"),["https://issuer.example"],[],(_,_) => Task.FromResult(new[] { IPAddress.Loopback }));
        var error=await Assert.ThrowsAsync<KeycloakClientDisableException>(() => client.DisableAsync(token,"realm",Guid.NewGuid(),"module",correlation,default));
        Assert.Equal("INSTALL_ISSUER_UNAVAILABLE",error.Reason); Assert.Equal(correlation,error.CorrelationId); Assert.DoesNotContain(token,error.ToString());
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    public async Task Invalid_issuer_responses_never_trigger_client_mutation(string scenario)
    {
        var id=Guid.NewGuid(); var calls=0; var writes=0; var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0));
        await using var server=builder.Build();
        server.Run(async context => {
            Interlocked.Increment(ref calls);
            if (context.Request.Method!="GET") { Interlocked.Increment(ref writes); context.Response.StatusCode=204; return; }
            if (scenario=="redirect") { context.Response.StatusCode=302; context.Response.Headers.Location="/other"; return; }
            context.Response.ContentType="application/json";
            var body=scenario=="oversized" ? new string('x',65537) : $"{{\"id\":\"{id:D}\",\"clientId\":\"module\",\"enabled\":true,\"enabled\":false}}";
            await context.Response.WriteAsync(body);
        });
        await server.StartAsync();
        var port=new Uri(server.Urls.Single()).Port;
        using var client=KeycloakClientDisable.CreateLoopbackFixture(new Uri($"http://127.0.0.1:{port}/"));
        var correlation=Guid.NewGuid(); const string token="fixture.header.signature";
        var error=await Assert.ThrowsAsync<KeycloakClientDisableException>(() => client.DisableAsync(token,"realm",id,"module",correlation,default));
        Assert.Equal(correlation,error.CorrelationId); Assert.DoesNotContain(token,error.ToString()); Assert.Equal(1,calls); Assert.Equal(0,writes);
    }
}
