using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Integration;

public sealed class IndependentReceiverJwksTests
{
    [Fact]
    public async Task Independent_receiver_refreshes_issuer_keys_without_restart()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory); while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root); var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll"); Assert.True(File.Exists(dll));
        var directory=Path.Combine(Path.GetTempPath(),"crm-receiver-jwks-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var key=RandomNumberGenerator.GetBytes(32); var keyPath=Path.Combine(directory,"challenge");
        await File.WriteAllBytesAsync(keyPath,key); File.SetUnixFileMode(keyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        using var tlsKey=RSA.Create(2048); var tlsRequest=new CertificateRequest("CN=jwks-fixture",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback); tlsRequest.CertificateExtensions.Add(names.Build());
        tlsRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        tlsRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var tls=tlsRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var rootFile=Path.Combine(directory,"root.pem"); await File.WriteAllTextAsync(rootFile,tls.ExportCertificatePem());
        using var first=RSA.Create(2048); using var next=RSA.Create(2048); var current=first; var available=true; string? overrideBody=null;
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0,listen => listen.UseHttps(tls)));
        await using var issuerServer=builder.Build();
        issuerServer.Run(async context => {
            if (!available) { context.Response.StatusCode=503; return; }
            if (overrideBody is not null) { context.Response.ContentType="application/json"; await context.Response.WriteAsync(overrideBody); return; }
            var publicKey=current.ExportParameters(false);
            await context.Response.WriteAsJsonAsync(new { keys=new[] { new { kty="RSA",kid="key-1",alg="RS256",use="sig",n=Base64UrlEncoder.Encode(publicKey.Modulus),e=Base64UrlEncoder.Encode(publicKey.Exponent) } } });
        });
        await issuerServer.StartAsync(); var issuerPort=new Uri(issuerServer.Urls.Single()).Port;
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        const string issuer="https://issuer.example/realm",audience="demo-receiver",clientId="module-client";
        string Token(RSA rsa) => new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(new { iss=issuer,aud=audience,typ="Bearer",client_id=clientId,scope="demo.actions.invoke",exp=DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds() }),new SigningCredentials(new RsaSecurityKey(rsa) { KeyId="key-1" },SecurityAlgorithms.RsaSha256));
        var oldToken=Token(first); var nextToken=Token(next);
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{port}"; start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
        start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=Guid.NewGuid().ToString("D");
        start.Environment["DemoModule__ManifestHash"]=new string('a',64); start.Environment["DemoModule__ChallengeKeyFile"]=keyPath;
        start.Environment["DemoModule__Auth__Issuer"]=issuer; start.Environment["DemoModule__Auth__Audience"]=audience; start.Environment["DemoModule__Auth__ClientId"]=clientId;
        start.Environment["DemoModule__Auth__JwksUrl"]=$"https://127.0.0.1:{issuerPort}/jwks"; start.Environment["DemoModule__Auth__TestJwksRootFile"]=rootFile;
        using var process=Process.Start(start)!; var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        try
        {
            using var http=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(7) };
            var ready=false;
            for (var i=0;i<80 && !process.HasExited;i++) { try { using var response=await http.GetAsync("health"); if (response.StatusCode==HttpStatusCode.OK) { ready=true; break; } } catch (HttpRequestException) { } await Task.Delay(100); }
            Assert.True(ready,"Independent receiver did not start; output withheld.");
            async Task<HttpStatusCode> Action(string token)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=JsonContent.Create(new { }) };
                request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token);
                using var response=await http.SendAsync(request); return response.StatusCode;
            }
            Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(oldToken));
            current=next;
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(oldToken));
            Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(nextToken));
            overrideBody="{\"keys\":[],\"keys\":[]}"; Assert.Equal(HttpStatusCode.Unauthorized,await Action(nextToken)); overrideBody=null;
            available=false; Assert.NotEqual(HttpStatusCode.OK,await Action(nextToken));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync(); var capture=await stdout+await stderr;
            Assert.False(capture.Contains(oldToken,StringComparison.Ordinal) || capture.Contains(nextToken,StringComparison.Ordinal),"Sensitive output withheld.");
            CryptographicOperations.ZeroMemory(key); Directory.Delete(directory,true);
        }
    }
}
