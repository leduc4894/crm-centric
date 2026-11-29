using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Integration;

public sealed class IndependentReceiverGateTests
{
    [Fact]
    public async Task Receiver_uses_mtls_gate_bound_to_exact_action_and_denies_without_durable_effect_store()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var directory=Path.Combine(Path.GetTempPath(),"crm-receiver-gate-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var secret=RandomNumberGenerator.GetBytes(32); var secretPath=Path.Combine(directory,"challenge-key");
        await File.WriteAllBytesAsync(secretPath,secret); File.SetUnixFileMode(secretPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        using var issuerRsa=RSA.Create(2048); var publicPath=Path.Combine(directory,"issuer-key.pem");
        await File.WriteAllTextAsync(publicPath,issuerRsa.ExportSubjectPublicKeyInfoPem());
        using var serverKey=RSA.Create(2048); var serverRequest=new CertificateRequest("CN=gate-fixture",serverKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback); serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var serverCertificate=serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var serverRoot=Path.Combine(directory,"gate-root.pem"); await File.WriteAllTextAsync(serverRoot,serverCertificate.ExportCertificatePem());
        using var clientKey=RSA.Create(2048); var clientRequest=new CertificateRequest("CN=receiver-fixture",clientKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        clientRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        clientRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
        var usages=new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }; clientRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages,true));
        using var clientCertificate=clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var password=Guid.NewGuid().ToString("N"); var pfxPath=Path.Combine(directory,"receiver.pfx"); var passwordPath=Path.Combine(directory,"password");
        await File.WriteAllBytesAsync(pfxPath,clientCertificate.Export(X509ContentType.Pfx,password));
        await File.WriteAllTextAsync(passwordPath,password);
        File.SetUnixFileMode(pfxPath,UnixFileMode.UserRead|UnixFileMode.UserWrite); File.SetUnixFileMode(passwordPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        var gateCalls=0; var gateMatched=false; var uniqueChecks=true; var seenChecks=new HashSet<string>(StringComparer.Ordinal);
        var decision="allow"; Guid expectedRun=Guid.Empty; string expectedHash="",expectedToken="";
        var gateBuilder=WebApplication.CreateBuilder(); gateBuilder.Logging.ClearProviders();
        gateBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback,0,endpoint => endpoint.UseHttps(https => {
            https.ServerCertificate=serverCertificate; https.ClientCertificateMode=ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation=(certificate,_,_) => certificate.GetCertHashString(HashAlgorithmName.SHA256)==clientCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        })));
        await using var gate=gateBuilder.Build();
        gate.Run(async context => {
            Interlocked.Increment(ref gateCalls);
            using var document=await JsonDocument.ParseAsync(context.Request.Body,new JsonDocumentOptions { AllowDuplicateProperties=false });
            var body=document.RootElement; var check=body.GetProperty("checkId").GetString();
            if (check is null || !seenChecks.Add(check)) uniqueChecks=false;
            gateMatched=context.Request.Method=="POST" && context.Request.Path=="/api/v1/integrations/authorization-checks" && body.GetPropertyCount()==6 && body.GetProperty("actionRunId").GetString()==expectedRun.ToString("D") &&
                body.GetProperty("actionId").GetString()=="demo.echo.v1" && body.GetProperty("actionEndpoint").GetString()=="https://receiver.example/api/v1/actions/echo" &&
                body.GetProperty("requestHash").GetString()==expectedHash && body.GetProperty("token").GetString()==expectedToken;
            if (decision!="missing-cache") context.Response.Headers.CacheControl="no-store";
            if (decision=="redirect") { context.Response.StatusCode=302; context.Response.Headers.Location="/other"; return; }
            if (decision=="unavailable") { context.Response.StatusCode=503; return; }
            if (decision=="duplicate") { context.Response.ContentType="application/json"; await context.Response.WriteAsync($"{{\"checkId\":\"{check}\",\"decision\":\"allow\",\"decision\":\"deny\",\"expiresAt\":{DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeSeconds()}}}"); return; }
            if (decision=="oversized") { context.Response.ContentType="application/json"; await context.Response.WriteAsync(new string('x',4097)); return; }
            if (decision=="wrong-type") { context.Response.ContentType="text/plain"; await context.Response.WriteAsync("{}"); return; }
            if (decision=="wrong-check") { await context.Response.WriteAsJsonAsync(new { checkId=Guid.NewGuid().ToString("D"),decision="allow",expiresAt=DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeSeconds() }); return; }
            if (decision=="expired") { await context.Response.WriteAsJsonAsync(new { checkId=check,decision="allow",expiresAt=DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds() }); return; }
            if (decision=="long-expiry") { await context.Response.WriteAsJsonAsync(new { checkId=check,decision="allow",expiresAt=DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds() }); return; }
            if (decision=="deny") await context.Response.WriteAsJsonAsync(new { checkId=check,decision="deny",expiresAt=DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeSeconds(),reason="INTEGRATION_AUTH_DENIED",correlationId=Guid.NewGuid().ToString("D") });
            else await context.Response.WriteAsJsonAsync(new { checkId=check,decision="allow",expiresAt=DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeSeconds() });
        });
        await gate.StartAsync(); var gatePort=new Uri(gate.Urls.Single()).Port;
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        const string issuer="https://issuer.example/realms/demo",audience="demo-receiver",clientId="module-client",keyId="issuer-key";
        var signingKey=new RsaSecurityKey(issuerRsa) { KeyId=keyId };
        var token=new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(new {
            iss=issuer,aud=audience,typ="Bearer",client_id=clientId,scope="demo.actions.invoke",exp=DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds()
        }),new SigningCredentials(signingKey,SecurityAlgorithms.RsaSha256));
        var run=Guid.NewGuid(); var actionBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=run.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="hello" } });
        expectedRun=run; expectedHash=Convert.ToHexStringLower(SHA256.HashData(actionBody)); expectedToken=token;
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{port}"; start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
        start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=Guid.NewGuid().ToString("D");
        start.Environment["DemoModule__ManifestHash"]=new string('a',64); start.Environment["DemoModule__ChallengeKeyFile"]=secretPath;
        start.Environment["DemoModule__Auth__Issuer"]=issuer; start.Environment["DemoModule__Auth__Audience"]=audience; start.Environment["DemoModule__Auth__ClientId"]=clientId;
        start.Environment["DemoModule__Auth__KeyId"]=keyId; start.Environment["DemoModule__Auth__PublicKeyFile"]=publicPath; start.Environment["DemoModule__Auth__KeyValidUntil"]=DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds().ToString();
        start.Environment["DemoModule__Gate__Url"]=$"https://127.0.0.1:{gatePort}/api/v1/integrations/authorization-checks";
        start.Environment["DemoModule__Gate__ActionEndpoint"]="https://receiver.example/api/v1/actions/echo";
        start.Environment["DemoModule__Gate__ClientCertificateFile"]=pfxPath; start.Environment["DemoModule__Gate__ClientCertificatePasswordFile"]=passwordPath;
        start.Environment["DemoModule__Gate__TestServerRootFile"]=serverRoot;
        using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
        try
        {
            using var http=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(7) };
            var ready=false;
            for (var i=0;i<80 && !process.HasExited;i++)
            {
                try { using var health=await http.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { ready=true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            Assert.True(ready,"Independent receiver did not start; output withheld.");
            async Task<HttpStatusCode> Action(string bearer,Guid id,byte[] body,string query="")
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo"+query) { Content=new ByteArrayContent(body) };
                request.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",bearer); request.Headers.Add("Idempotency-Key",id.ToString("D"));
                using var response=await http.SendAsync(request); return response.StatusCode;
            }
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(token+"x",run,actionBody)); Assert.Equal(0,gateCalls);
            Assert.Equal(HttpStatusCode.BadRequest,await Action(token,Guid.NewGuid(),actionBody)); Assert.Equal(0,gateCalls);
            Assert.Equal(HttpStatusCode.BadRequest,await Action(token,run,actionBody,"?unexpected=1")); Assert.Equal(0,gateCalls);
            var duplicateAction=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(actionBody).Insert(1,"\"actionId\":\"forged\","));
            Assert.Equal(HttpStatusCode.BadRequest,await Action(token,run,duplicateAction)); Assert.Equal(0,gateCalls);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(token,run,actionBody)); Assert.Equal(1,gateCalls); Assert.True(gateMatched);
            decision="deny";
            Assert.Equal(HttpStatusCode.Forbidden,await Action(token,run,actionBody)); Assert.Equal(2,gateCalls); Assert.True(gateMatched);
            foreach (var scenario in new[] { "missing-cache","redirect","unavailable","duplicate","oversized","wrong-type","wrong-check","expired","long-expiry" })
            {
                decision=scenario;
                Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(token,run,actionBody));
                Assert.True(gateMatched);
            }
            Assert.Equal(11,gateCalls); Assert.True(uniqueChecks);
            using var untrustedListener=new TcpListener(IPAddress.Loopback,0); untrustedListener.Start(); var untrustedPort=((IPEndPoint)untrustedListener.LocalEndpoint).Port; untrustedListener.Stop();
            start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{untrustedPort}";
            start.Environment.Remove("DemoModule__Gate__TestServerRootFile");
            using var untrusted=Process.Start(start)!; var untrustedOutput=untrusted.StandardOutput.ReadToEndAsync(); var untrustedError=untrusted.StandardError.ReadToEndAsync();
            try
            {
                using var untrustedHttp=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{untrustedPort}/"),Timeout=TimeSpan.FromSeconds(7) };
                var untrustedReady=false;
                for (var i=0;i<80 && !untrusted.HasExited;i++)
                {
                    try { using var health=await untrustedHttp.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { untrustedReady=true; break; } }
                    catch (HttpRequestException) { }
                    await Task.Delay(100);
                }
                Assert.True(untrustedReady,"Untrusted-certificate receiver did not start; output withheld.");
                using var request=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=new ByteArrayContent(actionBody) };
                request.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token); request.Headers.Add("Idempotency-Key",run.ToString("D"));
                using var response=await untrustedHttp.SendAsync(request);
                Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode); Assert.Equal(11,gateCalls);
            }
            finally
            {
                if (!untrusted.HasExited) untrusted.Kill(entireProcessTree:true);
                await untrusted.WaitForExitAsync(); var untrustedCapture=await untrustedOutput+await untrustedError;
                Assert.False(untrustedCapture.Contains(token,StringComparison.Ordinal) || untrustedCapture.Contains(password,StringComparison.Ordinal),"Secret material detected; capture withheld.");
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync(); var capture=await output+await error;
            var leaked=capture.Contains(password,StringComparison.Ordinal) || capture.Contains(token,StringComparison.Ordinal) || capture.Contains(Convert.ToBase64String(secret),StringComparison.Ordinal);
            CryptographicOperations.ZeroMemory(secret); Directory.Delete(directory,true);
            Assert.False(leaked,"Secret material detected; capture withheld.");
        }
    }
}
