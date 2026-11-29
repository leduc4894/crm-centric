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

public sealed class VaultPinnedTransportTests
{
    [Fact]
    public async Task Replay_reservation_uses_pinned_https_and_rejects_mixed_dns()
    {
        await using var network=new PostgresFixture(); await network.InitializeAsync();
        var ranges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse).ToArray();
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && ranges.Any(range => range.Contains(a)));
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=vault-fixture.test",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddDnsName("vault-fixture.test"); request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var calls=0; var connections=new HashSet<string>(StringComparer.Ordinal); var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server=builder.Build();
        server.Run(async context => { Interlocked.Increment(ref calls); lock (connections) connections.Add(context.Connection.Id); context.Response.ContentType="application/json";
            await context.Response.WriteAsync("{\"data\":{\"version\":1,\"destroyed\":false,\"deletion_time\":\"\"}}"); });
        await server.StartAsync(); var port=new Uri(server.Urls.Single()).Port;
        var origin=new Uri($"https://vault-fixture.test:{port}/"); var allowed=new[] { origin.GetLeftPart(UriPartial.Authority) };
        var networks=new[] { System.Net.IPNetwork.Parse(address+"/32") }; const string token="fixture-token";
        using (var untrusted=VaultKv2SecretStore.CreatePinned(origin,"fixture",token,allowed,networks,(_,_) => Task.FromResult(new[] { address })))
        {
            await Assert.ThrowsAsync<VaultSecretException>(() => untrusted.ReserveAuthorizationCheckAsync(Guid.NewGuid(),Guid.NewGuid(),default));
            Assert.Equal(0,calls);
        }
        using (var denied=VaultKv2SecretStore.CreatePinned(origin,"fixture",token,allowed,networks,(_,_) => Task.FromResult(new[] { address,IPAddress.Loopback }),certificate))
        {
            var error=await Assert.ThrowsAsync<VaultSecretException>(() => denied.ReserveAuthorizationCheckAsync(Guid.NewGuid(),Guid.NewGuid(),default));
            Assert.DoesNotContain(token,error.ToString()); Assert.Equal(0,calls);
        }
        using var trusted=VaultKv2SecretStore.CreatePinned(origin,"fixture",token,allowed,networks,(_,_) => Task.FromResult(new[] { address }),certificate);
        Assert.Equal(VaultCreateResult.Created,await trusted.ReserveAuthorizationCheckAsync(Guid.NewGuid(),Guid.NewGuid(),default));
        Assert.Equal(VaultCreateResult.Created,await trusted.ReserveAuthorizationCheckAsync(Guid.NewGuid(),Guid.NewGuid(),default));
        Assert.Equal(2,calls); lock (connections) Assert.Equal(calls,connections.Count);
    }
}
