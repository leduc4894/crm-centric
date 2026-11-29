using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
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

public sealed class IntegrationIntrospectionClientTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("inactive")]
    [InlineData("duplicate")]
    [InlineData("redirect")]
    [InlineData("wrong-type")]
    [InlineData("oversized")]
    [InlineData("untrusted")]
    [InlineData("wrong-token")]
    [InlineData("address-denied")]
    [InlineData("mixed-dns")]
    [InlineData("duplicate-type")]
    [InlineData("stale")]
    [InlineData("evidence")]
    [InlineData("revocation-unknown")]
    public async Task Introspection_uses_bound_token_safe_https_and_live_response(string scenario)
    {
        await using var networkFixture=new PostgresFixture(); await networkFixture.InitializeAsync();
        var ranges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse).ToArray();
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && ranges.Any(range => range.Contains(a)));
        using var tlsKey=RSA.Create(2048); var request=new CertificateRequest("CN=introspection-fixture",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(address); names.AddDnsName("issuer-fixture.test"); request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        using var leafKey=RSA.Create(2048);
        var leafRequest=new CertificateRequest("CN=issuer-fixture.test",leafKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(names.Build());
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
        using var unsignedLeaf=leafRequest.Create(certificate,DateTimeOffset.UtcNow.AddSeconds(-30),DateTimeOffset.UtcNow.AddMinutes(30),RandomNumberGenerator.GetBytes(16));
        using var leaf=unsignedLeaf.CopyWithPrivateKey(leafKey);
        using var signing=RSA.Create(2048); var key=new RsaSecurityKey(signing) { KeyId="fixture" };
        const string issuer="https://issuer.example",audience="https://receiver.example",clientId="operator-client",secretText="fixture-only-secret";
        var payload=new JsonObject { ["iss"]=issuer,["aud"]=audience,["typ"]="Bearer",["client_id"]="module-client",["exp"]=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),["scope"]="demo.read" };
        var token=new JsonWebTokenHandler().CreateToken(payload.ToJsonString(),new SigningCredentials(key,SecurityAlgorithms.RsaSha256));
        var verified=await IntegrationActionTokenValidator.ValidateAsync(token,issuer,audience,[key],[SecurityAlgorithms.RsaSha256]); Assert.NotNull(verified);
        var response=new JsonObject { ["active"]=scenario!="inactive",["iss"]=issuer,["aud"]=audience,["client_id"]="module-client",["exp"]=verified.ExpiresAt.ToUnixTimeSeconds(),["scope"]="demo.read" }.ToJsonString();
        if (scenario=="duplicate") response=response.Insert(1,"\"active\":true,");
        var calls=0; var authenticated=false; var tokenMatched=false;
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(scenario=="revocation-unknown" ? leaf : certificate)));
        await using var server=builder.Build();
        server.Run(async http =>
        {
            Interlocked.Increment(ref calls);
            authenticated=http.Request.Headers.Authorization.ToString()=="Basic "+Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId+":"+secretText));
            using var reader=new StreamReader(http.Request.Body); var form=await reader.ReadToEndAsync(); tokenMatched=form=="token="+token;
            if (scenario=="redirect") { http.Response.StatusCode=302; http.Response.Headers.Location="/redirected"; return; }
            http.Response.ContentType=scenario=="wrong-type" ? "text/plain" : "application/json";
            if (scenario=="duplicate-type") http.Response.Headers.Append("Content-Type","text/plain");
            await http.Response.Body.WriteAsync(scenario=="oversized" ? new byte[16385] : Encoding.UTF8.GetBytes(response));
        });
        await server.StartAsync();
        var port=new Uri(server.Urls.Single()).Port; var origin=$"https://issuer-fixture.test:{port}"; var endpoint=new Uri(origin+"/introspect");
        var networks=scenario=="address-denied" ? Array.Empty<System.Net.IPNetwork>() : new[] { System.Net.IPNetwork.Parse(address+"/32") };
        Task<IPAddress[]> Resolve(string host,CancellationToken ct) => Task.FromResult(scenario=="mixed-dns" ? new[] { address,IPAddress.Loopback } : new[] { address });
        using var introspection=new IntegrationIntrospectionClient(endpoint,[origin],networks,Resolve,scenario=="untrusted" ? null : certificate,scenario=="revocation-unknown");
        var secret=Encoding.UTF8.GetBytes(secretText);
        try
        {
            if (scenario is "redirect" or "wrong-type" or "oversized" or "untrusted" or "wrong-token" or "address-denied" or "mixed-dns" or "duplicate-type" or "revocation-unknown")
            {
                var error=await Assert.ThrowsAsync<IntegrationIntrospectionException>(() => introspection.IntrospectAsync(scenario=="wrong-token" ? token+"x" : token,verified.TokenHash.ToArray(),clientId,secret,Guid.NewGuid(),default));
                Assert.Equal("INTEGRATION_AUTH_UNAVAILABLE",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
                Assert.DoesNotContain(secretText,error.ToString()); Assert.DoesNotContain(token,error.ToString());
                if (scenario is "wrong-token" or "address-denied" or "mixed-dns" or "untrusted" or "revocation-unknown") Assert.Equal(0,calls);
                if (scenario=="redirect") Assert.Equal(1,calls);
                return;
            }
            using var result=await introspection.IntrospectAsync(token,verified.TokenHash.ToArray(),clientId,secret,Guid.NewGuid(),default);
            Assert.True(authenticated); Assert.True(tokenMatched); Assert.Equal(1,calls);
            Assert.Equal(scenario is "valid" or "stale" or "evidence",IntegrationIntrospectionVerifier.Matches(result.Bytes,verified));
            Assert.True(result.IsFresh);
            if (scenario=="stale") { await Task.Delay(TimeSpan.FromMilliseconds(5100)); Assert.False(result.IsFresh); }
            if (scenario=="evidence")
            {
                var input=new AuthorizationGateInput(Guid.NewGuid(),Guid.NewGuid(),"demo.send.v1",new Uri("https://module.example/action"),new string('a',64),token);
                var receiver=Guid.NewGuid();
                using var first=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,verified,receiver,1,clientId,secret,Guid.NewGuid(),default);
                Assert.NotNull(first); Assert.DoesNotContain(token,first.ToString());
                Assert.False(first.TryTake(input with { ActionRunId=Guid.NewGuid() },receiver,1));
                Assert.False(first.TryTake(input,receiver,1)); Assert.False(first.IsFreshForCommit);
                using var second=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,verified,receiver,1,clientId,secret,Guid.NewGuid(),default);
                Assert.NotNull(second); Assert.False(second.TryTake(input,Guid.NewGuid(),1));
                using var third=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,verified,receiver,1,clientId,secret,Guid.NewGuid(),default);
                Assert.NotNull(third); Assert.False(third.TryTake(input,receiver,2));
                using var fourth=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,verified,receiver,1,clientId,secret,Guid.NewGuid(),default);
                Assert.NotNull(fourth); Assert.False(fourth.TryTake(input with { Token=token+"x" },receiver,1));
                using var final=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,verified,receiver,1,clientId,secret,Guid.NewGuid(),default);
                Assert.NotNull(final); Assert.True(final.TryTake(input,receiver,1)); Assert.True(final.IsFreshForCommit); Assert.False(final.TryTake(input,receiver,1));
                final.Dispose(); Assert.False(final.IsFreshForCommit);
            }
            Assert.DoesNotContain(token,result.ToString());
        }
        finally { CryptographicOperations.ZeroMemory(secret); await server.StopAsync(); }
    }
}
