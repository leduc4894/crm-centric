using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Platform.Api.Integration;
using Platform.Infrastructure.Integration;

namespace Integration.Fixtures;

// Presents only the test realm's JWKS and introspection endpoints over pinned HTTPS.
internal static class KeycloakObservationHttps
{
    internal static Task RunAsync(Uri keycloak,string realm,Func<IntegrationJwksClient,IntegrationIntrospectionClient,Task> test)
        => RunEnrolledAsync(keycloak,realm,async (bridge,network,certificate)=>
        {
            var origin=bridge.GetLeftPart(UriPartial.Authority);
            using var keys=new IntegrationJwksClient(new Uri(bridge,"jwks"),[origin],network,Dns.GetHostAddressesAsync,certificate);
            using var live=new IntegrationIntrospectionClient(new Uri(bridge,"introspect"),[origin],network,Dns.GetHostAddressesAsync,certificate);
            await test(keys,live);
        });

    internal static async Task RunEnrolledAsync(Uri keycloak,string realm,Func<Uri,System.Net.IPNetwork[],X509Certificate2,Task> test,
        Func<Task>? afterIntrospection=null)
    {
        var ranges=new[]{"10.0.0.0/8","172.16.0.0/12","192.168.0.0/16"}.Select(System.Net.IPNetwork.Parse).ToArray();
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(a=>a.Address)
            .First(a=>a.AddressFamily==AddressFamily.InterNetwork && ranges.Any(r=>r.Contains(a)));
        using var signing=RSA.Create(2048);
        var request=new CertificateRequest("CN=issuer-observation-fixture",signing,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(address); request.CertificateExtensions.Add(names.Build());
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server=>server.Listen(address,0,listen=>listen.UseHttps(certificate)));
        await using var server=builder.Build();
        using var upstream=new HttpClient(new HttpClientHandler { AllowAutoRedirect=false,UseProxy=false }) {BaseAddress=keycloak};
        var prefix="realms/"+realm+"/protocol/openid-connect/";
        async Task Forward(HttpContext context,string path,HttpMethod method)
        {
            using var message=new HttpRequestMessage(method,prefix+path);
            if (method==HttpMethod.Post)
            {
                message.Content=new StreamContent(context.Request.Body);
                message.Content.Headers.ContentType=new("application/x-www-form-urlencoded");
                message.Headers.TryAddWithoutValidation("Authorization",context.Request.Headers.Authorization.ToString());
            }
            using var response=await upstream.SendAsync(message,context.RequestAborted);
            if (method==HttpMethod.Post && afterIntrospection is not null) await afterIntrospection();
            context.Response.StatusCode=(int)response.StatusCode; context.Response.ContentType=response.Content.Headers.ContentType?.ToString();
            await response.Content.CopyToAsync(context.Response.Body,context.RequestAborted);
        }
        server.MapGet("/jwks",context=>Forward(context,"certs",HttpMethod.Get));
        server.MapPost("/introspect",context=>Forward(context,"token/introspect",HttpMethod.Post));
        server.MapGet("/"+prefix+"certs",context=>Forward(context,"certs",HttpMethod.Get));
        server.MapPost("/"+prefix+"token/introspect",context=>Forward(context,"token/introspect",HttpMethod.Post));
        await server.StartAsync();
        var origin=new Uri(server.Urls.Single()).GetLeftPart(UriPartial.Authority);
        System.Net.IPNetwork[] network=[System.Net.IPNetwork.Parse(address+"/32")];
        await test(new Uri(origin+"/"),network,certificate);
    }
}
