using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Platform.Api.Integrations;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventKestrelRawTargetTests
{
    [Fact]
    public async Task Kestrel_raw_target_rejects_encoded_and_query_variants()
    {
        using var key=RSA.Create(2048);
        var certRequest=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var certificate=certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});
        builder.Logging.ClearProviders();builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["DirectEvents:Enabled"]="true"});
        var calls=0;builder.Services.AddSingleton(new DirectEventIngressRuntime(new DirectEventRateLimiter(10,TimeSpan.FromMinutes(1)),2,TimeSpan.FromSeconds(2),(request,ct)=>{calls++;return Task.FromResult(new DirectEventAdmissionResult(202,"OK",Guid.NewGuid(),Guid.NewGuid(),"accepted"));}));
        builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listen=>listen.UseHttps(certificate)));
        await using var app=builder.Build();app.UseOperationalErrors();app.MapDirectEventIngressEndpoints();await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();var port=new Uri(address).Port;
            var exact=await Raw(port,"/api/v1/integrations/direct-events");Assert.StartsWith("HTTP/1.1 202",exact);
            var encoded=await Raw(port,"/api/v1/integrations/%64irect-events");Assert.StartsWith("HTTP/1.1 400",encoded);Assert.Contains("WEBHOOK_HEADER_INVALID",encoded);
            var query=await Raw(port,"/api/v1/integrations/direct-events?x=1");Assert.StartsWith("HTTP/1.1 400",query);Assert.Contains("WEBHOOK_HEADER_INVALID",query);
            foreach(var method in new[]{"GET","PUT"}){var denied=await Raw(port,"/api/v1/integrations/direct-events",method);Assert.StartsWith("HTTP/1.1 405",denied);Assert.Contains("WEBHOOK_METHOD_UNSUPPORTED",denied);Assert.Contains("correlationId",denied);}
            var head=await Raw(port,"/api/v1/integrations/direct-events","HEAD");Assert.StartsWith("HTTP/1.1 405",head);
            Assert.Contains("X-Reason-Token: WEBHOOK_METHOD_UNSUPPORTED",head,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("X-Correlation-Id:",head,StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1,calls);
        }
        finally{await app.StopAsync();}
    }
    [Fact]
    public async Task Stalled_chunked_body_times_out_and_releases_concurrent_capacity()
    {
        using var key=RSA.Create(2048);var certRequest=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var certificate=certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.Logging.ClearProviders();builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["DirectEvents:Enabled"]="true"});
        var calls=0;var runtime=new DirectEventIngressRuntime(new DirectEventRateLimiter(20,TimeSpan.FromMinutes(1)),1,TimeSpan.FromSeconds(2),(request,ct)=>{calls++;return Task.FromResult(new DirectEventAdmissionResult(202,"OK",Guid.NewGuid(),Guid.NewGuid(),"accepted"));});
        builder.Services.AddSingleton(runtime);builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listen=>listen.UseHttps(certificate)));
        await using var app=builder.Build();app.UseOperationalErrors();app.MapDirectEventIngressEndpoints();await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();var port=new Uri(address).Port;
            using var stalled=new TcpClient();await stalled.ConnectAsync(IPAddress.Loopback,port);await using var tls=new SslStream(stalled.GetStream(),false,(_,_,_,_)=>true);await tls.AuthenticateAsClientAsync("localhost");
            var headers=Encoding.ASCII.GetBytes("POST /api/v1/integrations/direct-events HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/cloudevents+json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2\r\n");await tls.WriteAsync(headers);await tls.FlushAsync();
            var deadline=DateTime.UtcNow.AddSeconds(1);while(runtime.ActiveCount==0 && DateTime.UtcNow<deadline)await Task.Delay(10);Assert.Equal(1,runtime.ActiveCount);
            var rejected=await RawStalledUntil(port,"RATE_LIMITED");Assert.StartsWith("HTTP/1.1 429",rejected);Assert.Contains("RATE_LIMITED",rejected);
            using var reader=new StreamReader(tls,Encoding.UTF8);var text=new StringBuilder();var buffer=new char[512];
            while(!text.ToString().Contains("INGEST_UNAVAILABLE",StringComparison.Ordinal))
            {
                var n=await reader.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(n>0,"Connection closed before a timeout problem was sent.");text.Append(buffer,0,n);
            }
            var timedOut=text.ToString();Assert.StartsWith("HTTP/1.1 503",timedOut);Assert.Contains("INGEST_UNAVAILABLE",timedOut);
            var recovered=await Raw(port,"/api/v1/integrations/direct-events");Assert.StartsWith("HTTP/1.1 202",recovered);Assert.Equal(1,calls);Assert.Equal(0,runtime.ActiveCount);
        }
        finally{await app.StopAsync();}
    }
    private static async Task<string> RawStalledUntil(int port,string expected)
    {
        using var client=new TcpClient();await client.ConnectAsync(IPAddress.Loopback,port);
        await using var tls=new SslStream(client.GetStream(),false,(_,_,_,_)=>true);await tls.AuthenticateAsClientAsync("localhost");
        var headers=Encoding.ASCII.GetBytes("POST /api/v1/integrations/direct-events HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/cloudevents+json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2\r\n");
        await tls.WriteAsync(headers);await tls.FlushAsync();
        using var reader=new StreamReader(tls,Encoding.UTF8);var text=new StringBuilder();var buffer=new char[512];
        while(!text.ToString().Contains(expected,StringComparison.Ordinal))
        {var n=await reader.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(5));Assert.True(n>0);text.Append(buffer,0,n);}
        return text.ToString();
    }
    private static async Task<string> Raw(int port,string target,string method="POST")
    {
        using var client=new TcpClient();await client.ConnectAsync(IPAddress.Loopback,port);
        await using var tls=new SslStream(client.GetStream(),false,(_,_,_,_)=>true);await tls.AuthenticateAsClientAsync("localhost");
        var bytes=Encoding.ASCII.GetBytes($"{method} {target} HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/cloudevents+json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}");
        await tls.WriteAsync(bytes);await tls.FlushAsync();using var reader=new StreamReader(tls,Encoding.UTF8);return await reader.ReadToEndAsync();
    }
}
