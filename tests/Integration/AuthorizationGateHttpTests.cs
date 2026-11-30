using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Platform.Api.Integration;
using Platform.Infrastructure.Integration;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class AuthorizationGateHttpTests
{
    [Fact]
    public async Task Gate_refuses_decisions_when_restore_safety_is_not_established()
    {
        Assert.Null(typeof(VaultKv2SecretStore).Assembly.GetType("Platform.Infrastructure.Integration.VaultReplayWitness"));
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=fixture",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var peer=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(2));
        using var introspection=new IntegrationIntrospectionClient(new Uri("https://issuer.example/introspect"),["https://issuer.example"],[],(_,_) => Task.FromResult(Array.Empty<IPAddress>()));
        using var vault=new VaultKv2SecretStore(new Uri("http://127.0.0.1:1/"),"fixture","fixture-token",allowInsecureLoopback:true);
        using var runtime=IntegrationGateRuntime.CreateFixture("Host=127.0.0.1;Database=fixture;Username=fixture","gate","app","https://issuer.example","audience",[],[],
            introspection,"fixture","fixture"u8.ToArray(),vault,_ => throw new InvalidOperationException("must not access peer"),() => true,restoreSafetyEstablished:false);
        var input=new AuthorizationGateInput(Guid.NewGuid(),Guid.NewGuid(),"demo.echo.v1",new Uri("https://receiver.example/action"),new string('a',64),"fixture.token.value");
        var correlation=Guid.NewGuid();
        var error=await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => runtime.CheckAsync(peer,input,correlation,default));
        Assert.Equal(correlation,error.CorrelationId);
        using var configured=IntegrationGateRuntime.CreateOperator("Host=127.0.0.1;Database=fixture;Username=fixture","gate","app","https://issuer.example","audience",[],
            introspection,"fixture","fixture"u8.ToArray(),vault,peer,() => true);
        var productionError=await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => configured.CheckAsync(peer,input,correlation,default));
        Assert.Equal(correlation,productionError.CorrelationId);
        using var blocked=IntegrationGateRuntime.CreateFixture("Host=127.0.0.1;Database=fixture;Username=fixture","gate","app","https://issuer.example","audience",[],[],
            introspection,"fixture","fixture"u8.ToArray(),vault,_ => throw new InvalidOperationException("must not access peer"),() => true,
            restoreSafetyEstablished:true,recoveryBarrier:_ => Task.FromResult(false));
        var barrierError=await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => blocked.CheckAsync(peer,input,correlation,default));
        Assert.Equal(correlation,barrierError.CorrelationId);
    }

    [Fact]
    public void Configured_api_registers_the_protected_profile_runtime()
    {
        using var factory=new ApiFactory(new Dictionary<string,string?> {
            ["ConnectionStrings:Platform"]="Host=localhost;Database=fixture;Username=fixture",
            ["IntegrationGate:ProfileFile"]="/protected/operator/profile.json"
        });
        using var client=factory.CreateClient();
        Assert.IsType<ConfiguredIntegrationGateRuntime>(factory.Services.GetService<IIntegrationGateRuntime>());
    }
    private sealed class FixtureRuntime : IIntegrationGateRuntime
    {
        internal int Calls;
        internal string Mode="allow";
        internal IIntegrationGateRuntime? Inner;
        public Task<IntegrationAuthorizationDecisionResult?> CheckAsync(X509Certificate2 peer,AuthorizationGateInput input,Guid correlation,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Mode=="configured") return Inner!.CheckAsync(peer,input,correlation,ct);
            if (Mode=="error") throw new InvalidOperationException("fixture internal detail");
            if (Mode=="deny") return Task.FromResult<IntegrationAuthorizationDecisionResult?>(null);
            return Task.FromResult<IntegrationAuthorizationDecisionResult?>(new(Mode=="wrong-id" ? Guid.NewGuid() : input.CheckId,DateTimeOffset.UtcNow.ToUnixTimeSeconds()+(Mode=="expired" ? -1 : 2)));
        }
    }

    [Fact]
    public async Task Gate_requires_real_tls_peer_and_strict_request_before_calling_runtime()
    {
        using var serverKey=RSA.Create(2048); var serverRequest=new CertificateRequest("CN=localhost",serverKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback); serverRequest.CertificateExtensions.Add(names.Build());
        using var serverCert=serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        using var clientKey=RSA.Create(2048); var clientRequest=new CertificateRequest("CN=receiver",clientKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var clientCert=clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var runtime=new FixtureRuntime(); var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders(); builder.Services.AddSingleton<IIntegrationGateRuntime>(runtime);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0,listen => listen.UseHttps(https => {
            https.ServerCertificate=serverCert; https.ClientCertificateMode=ClientCertificateMode.AllowCertificate; https.ClientCertificateValidation=(_,_,_) => true;
        })));
        await using var server=builder.Build(); server.MapIntegrationAuthorizationGate(); await server.StartAsync();
        var origin=server.Urls.Single();
        HttpClient Client(bool certificate)
        {
            var handler=new HttpClientHandler { ServerCertificateCustomValidationCallback=(_,_,_,_) => true,UseProxy=false };
            if (certificate) handler.ClientCertificates.Add(clientCert);
            return new HttpClient(handler) { BaseAddress=new Uri(origin) };
        }
        var check=Guid.NewGuid();
        var json=JsonSerializer.Serialize(new { checkId=check,actionRunId=Guid.NewGuid(),actionId="demo.echo.v1",actionEndpoint="https://demo.example.net/api/v1/actions/echo",requestHash=new string('a',64),token="abc.def.ghi" });
        using var anonymous=Client(false); using var denied=await anonymous.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(json,Encoding.UTF8,"application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode); Assert.Equal("no-store",denied.Headers.CacheControl?.ToString()); Assert.Equal(0,runtime.Calls);
        using var spoof=new HttpRequestMessage(HttpMethod.Post,"/api/v1/integrations/authorization-checks") { Content=new StringContent(json,Encoding.UTF8,"application/json") };
        spoof.Headers.TryAddWithoutValidation("X-Forwarded-Client-Cert","fixture-spoof");
        using var spoofed=await anonymous.SendAsync(spoof); Assert.Equal(HttpStatusCode.Unauthorized,spoofed.StatusCode); Assert.Equal(0,runtime.Calls);
        using var authenticated=Client(true);
        using var invalid=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(json,Encoding.UTF8,"text/plain"));
        Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode); Assert.Equal(0,runtime.Calls);
        using var accepted=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(json,Encoding.UTF8,"application/json"));
        Assert.Equal(HttpStatusCode.OK,accepted.StatusCode); Assert.Equal("no-store",accepted.Headers.CacheControl?.ToString());
        using var result=JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        Assert.Equal(check,result.RootElement.GetProperty("checkId").GetGuid()); Assert.Equal("allow",result.RootElement.GetProperty("decision").GetString()); Assert.Equal(1,runtime.Calls);
        var duplicate=json.Insert(1,"\"checkId\":\""+check.ToString("D")+"\",");
        using var malformed=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(duplicate,Encoding.UTF8,"application/json"));
        Assert.Equal(HttpStatusCode.BadRequest,malformed.StatusCode); Assert.Equal(1,runtime.Calls);
        using var oversized=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(new string('x',32769),Encoding.UTF8,"application/json"));
        Assert.Equal(HttpStatusCode.BadRequest,oversized.StatusCode); Assert.Equal(1,runtime.Calls);
        runtime.Mode="deny";
        using var rejected=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(json,Encoding.UTF8,"application/json"));
        using var rejectedJson=JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("deny",rejectedJson.RootElement.GetProperty("decision").GetString()); Assert.Equal("INTEGRATION_AUTH_DENIED",rejectedJson.RootElement.GetProperty("reason").GetString());
        foreach (var mode in new[] { "wrong-id","expired","error" })
        {
            runtime.Mode=mode;
            using var unavailable=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(json,Encoding.UTF8,"application/json"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable,unavailable.StatusCode); Assert.Equal("no-store",unavailable.Headers.CacheControl?.ToString());
            var body=await unavailable.Content.ReadAsStringAsync(); Assert.DoesNotContain("abc.def.ghi",body); Assert.DoesNotContain("fixture internal detail",body);
        }
        runtime.Inner=new ConfiguredIntegrationGateRuntime("/not-present/operator-profile.json"); runtime.Mode="configured";
        using var unconfigured=await authenticated.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(json,Encoding.UTF8,"application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable,unconfigured.StatusCode);
        Assert.DoesNotContain("operator-profile.json",await unconfigured.Content.ReadAsStringAsync());
    }
}
