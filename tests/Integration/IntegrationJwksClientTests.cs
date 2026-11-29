using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Api.Integration;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationJwksClientTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("duplicate")]
    [InlineData("private")]
    [InlineData("redirect")]
    [InlineData("mixed-dns")]
    public async Task Issuer_keys_are_fetched_live_over_pinned_tls(string scenario)
    {
        await using var network=new PostgresFixture(); await network.InitializeAsync();
        var ranges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse).ToArray();
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && ranges.Any(range => range.Contains(a)));
        using var tlsKey=RSA.Create(2048); var tlsRequest=new CertificateRequest("CN=issuer-fixture.test",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddDnsName("issuer-fixture.test"); tlsRequest.CertificateExtensions.Add(names.Build());
        tlsRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        tlsRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var certificate=tlsRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        using var signing=RSA.Create(2048); var parameters=signing.ExportParameters(false);
        var key=new Dictionary<string,string> { ["kty"]="RSA",["kid"]="key-1",["alg"]="RS256",["use"]="sig",["n"]=Base64UrlEncoder.Encode(parameters.Modulus),["e"]=Base64UrlEncoder.Encode(parameters.Exponent) };
        if (scenario=="private") key["d"]="AA";
        var body=JsonSerializer.Serialize(new { keys=scenario=="duplicate" ? new[] { key,key } : new[] { key } });
        var calls=0; var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server=builder.Build();
        server.Run(async context => { Interlocked.Increment(ref calls); if (scenario=="redirect") { context.Response.StatusCode=302; context.Response.Headers.Location="/other"; return; }
            context.Response.ContentType="application/json"; await context.Response.WriteAsync(body); });
        await server.StartAsync(); var port=new Uri(server.Urls.Single()).Port; var origin=$"https://issuer-fixture.test:{port}";
        var networks=new[] { System.Net.IPNetwork.Parse(address+"/32") };
        Task<IPAddress[]> Resolve(string _,CancellationToken __) => Task.FromResult(scenario=="mixed-dns" ? new[] { address,IPAddress.Loopback } : new[] { address });
        using var client=new IntegrationJwksClient(new Uri(origin+"/jwks"),[origin],networks,Resolve,certificate);
        if (scenario!="valid")
        {
            var error=await Assert.ThrowsAsync<IntegrationIntrospectionException>(() => client.FetchAsync(Guid.NewGuid(),default));
            Assert.Equal("INTEGRATION_AUTH_UNAVAILABLE",error.Reason); if (scenario=="mixed-dns") Assert.Equal(0,calls);
            return;
        }
        using var evidence=await client.FetchAsync(Guid.NewGuid(),default); Assert.True(evidence.IsFresh); Assert.Single(evidence.Keys);
        var token=new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(new { iss="https://issuer.example",aud="https://receiver.example",typ="Bearer",client_id="module",exp=DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds() }),new SigningCredentials(new RsaSecurityKey(signing) { KeyId="key-1" },SecurityAlgorithms.RsaSha256));
        Assert.NotNull(await IntegrationActionTokenValidator.ValidateAsync(token,"https://issuer.example","https://receiver.example",evidence.Keys,[SecurityAlgorithms.RsaSha256]));
        using var rotated=RSA.Create(2048); var next=rotated.ExportParameters(false);
        key["n"]=Base64UrlEncoder.Encode(next.Modulus); key["e"]=Base64UrlEncoder.Encode(next.Exponent); body=JsonSerializer.Serialize(new { keys=new[] { key } });
        using var updated=await client.FetchAsync(Guid.NewGuid(),default);
        Assert.Null(await IntegrationActionTokenValidator.ValidateAsync(token,"https://issuer.example","https://receiver.example",updated.Keys,[SecurityAlgorithms.RsaSha256]));
        var replacement=new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(new { iss="https://issuer.example",aud="https://receiver.example",typ="Bearer",client_id="module",exp=DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds() }),new SigningCredentials(new RsaSecurityKey(rotated) { KeyId="key-1" },SecurityAlgorithms.RsaSha256));
        Assert.NotNull(await IntegrationActionTokenValidator.ValidateAsync(replacement,"https://issuer.example","https://receiver.example",updated.Keys,[SecurityAlgorithms.RsaSha256]));
    }
}
