using System.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Crm.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventSignedRequestTests
{
    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Safe_sender_does_not_forward_signed_request_to_cross_origin_redirect(int redirectStatus)
    {
        using var rsa=RSA.Create(2048);
        var certRequest=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var certificate=certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listen=>listen.UseHttps(certificate)));
        await using var app=builder.Build();var forwarded=0;
        app.MapPost("/api/v1/integrations/direct-events",(HttpContext context)=>
        { context.Response.StatusCode=redirectStatus; context.Response.Headers.Location=$"https://localhost:{context.Request.Host.Port}/capture"; });
        app.MapPost("/capture",()=> { Interlocked.Increment(ref forwarded); return Results.Ok(); });
        await app.StartAsync();
        try
        {
            var origin=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            var handler=new HttpClientHandler{AllowAutoRedirect=true,ServerCertificateCustomValidationCallback=(_,_,_,_)=>true};
            using var sender=new DirectEventSender(origin,handler);
            using var response=await sender.SendAsync(Guid.NewGuid(),"key","event",1,DateTimeOffset.UtcNow,new byte[32],"{}"u8.ToArray());
            Assert.Equal(redirectStatus,(int)response.StatusCode); Assert.Equal(0,forwarded);
            // Control proves the redirect target is reachable when a caller opts into redirects.
            using var unsafeHandler=new HttpClientHandler{AllowAutoRedirect=true,ServerCertificateCustomValidationCallback=(_,_,_,_)=>true};
            using var unsafeClient=new HttpClient(unsafeHandler);
            using var unsafeRequest=DirectEventSignedRequest.Create(origin,Guid.NewGuid(),"key","event",1,DateTimeOffset.UtcNow,new byte[32],"{}"u8.ToArray());
            using var followed=await unsafeClient.SendAsync(unsafeRequest);
            Assert.Equal(HttpStatusCode.OK,followed.StatusCode);Assert.Equal(1,forwarded);
        }
        finally { await app.StopAsync(); }
    }
    [Fact]
    public async Task Signed_request_preserves_exact_raw_bytes_and_headers_after_caller_mutation()
    {
        var origin = new Uri("https://example.test");
        var connection = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var key = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        var body = Encoding.UTF8.GetBytes("{ \"id\": \"evt-1\" }\n");
        var expected = body.ToArray();
        using var request = DirectEventSignedRequest.Create(origin, connection, "key-1", "evt-1", 4, now, key, body);
        body[0] = 0;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://example.test/api/v1/integrations/direct-events", request.RequestUri!.AbsoluteUri);
        Assert.Equal("application/cloudevents+json", request.Content!.Headers.ContentType!.MediaType);
        var sent = await request.Content.ReadAsByteArrayAsync();
        Assert.Equal(expected, sent);
        string Header(string name) => Assert.Single(request.Headers.GetValues(name));
        Assert.Equal("v1=3fecd7829ceeb0fbfdd82f73703deb27bf0d3bead52eb29419814ac945edeceb", Header("X-Event-Signature"));
        Assert.True(DirectEventSignature.Verify(key, Header("X-Connection-Id"), Header("X-Webhook-Key-Id"),
            Header("X-Event-Timestamp"), Header("X-Event-Id"), Header("X-Event-Schema-Version"),
            Header("X-Event-Signature"), sent, now.ToUnixTimeSeconds()));
    }

    [Fact]
    public void Invalid_origin_headers_key_and_size_are_rejected_before_request_creation()
    {
        var origin = new Uri("https://example.test"); var id = Guid.NewGuid(); var key = new byte[32];
        var now = DateTimeOffset.FromUnixTimeSeconds(1); byte[] body = [1];
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(new Uri("http://example.test"), id, "k", "e", 1, now, key, body));
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(new Uri("https://example.test/other"), id, "k", "e", 1, now, key, body));
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(origin, id, "bad\r\nkey", "e", 1, now, key, body));
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(origin, id, "k", "bad id", 1, now, key, body));
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(origin, id, "k", "e", 0, now, key, body));
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(origin, id, "k", "e", 1, now, new byte[31], body));
        Assert.Throws<ArgumentException>(() => DirectEventSignedRequest.Create(origin, id, "k", "e", 1, now, key, new byte[262145]));
    }
}
