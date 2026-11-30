using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IndependentReceiverTests
{
    internal static async Task VerifyExportedChallengeAsync(string keyPath,Guid installation,string hash,ReadOnlyMemory<byte> expectedKey)
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{port}"; start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
        start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=installation.ToString("D");
        start.Environment["DemoModule__ManifestHash"]=hash; start.Environment["DemoModule__ChallengeKeyFile"]=keyPath;
        using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
        try
        {
            using var client=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(3) };
            var ready=false;
            for (var i=0;i<100 && !process.HasExited;i++)
            {
                try { using var health=await client.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { ready=true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            Assert.True(ready,"Independent receiver did not start; process output withheld.");
            var nonce=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
            var challenge=Guid.NewGuid(); var issued=DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var expires=issued+60;
            using var response=await client.PostAsJsonAsync(".well-known/crm-installation-challenge",new {
                challengeId=challenge.ToString("D"),installationId=installation.ToString("D"),manifestHash=hash,
                source=$"/modules/com.example.demo/installations/{installation:D}",nonce,expiresAt=expires });
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            var bytes=await response.Content.ReadAsByteArrayAsync();
            Assert.True(InstallationChallengeVerifier.Verify(bytes,expectedKey.Span,new("com.example.demo",challenge,installation,hash,nonce,issued,expires),DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync(); var capture=await output+await error;
            Assert.False(capture.Contains(Convert.ToBase64String(expectedKey.Span),StringComparison.Ordinal),"Secret material detected; capture withheld.");
        }
    }

    [Fact]
    public async Task Independent_receiver_checks_service_token_before_action_and_still_denies_without_gate()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var directory=Path.Combine(Path.GetTempPath(),"crm-receiver-auth-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var secret=RandomNumberGenerator.GetBytes(32); var secretPath=Path.Combine(directory,"challenge-key");
        await File.WriteAllBytesAsync(secretPath,secret); File.SetUnixFileMode(secretPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        using var rsa=RSA.Create(2048); var publicPath=Path.Combine(directory,"issuer-key.pem");
        await File.WriteAllTextAsync(publicPath,rsa.ExportSubjectPublicKeyInfoPem());
        File.SetUnixFileMode(publicPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead|UnixFileMode.OtherRead);
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        const string issuer="https://issuer.example/realms/demo",audience="demo-receiver",clientId="module-client",keyId="issuer-key";
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{port}"; start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
        start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=Guid.NewGuid().ToString("D");
        start.Environment["DemoModule__ManifestHash"]=new string('a',64); start.Environment["DemoModule__ChallengeKeyFile"]=secretPath;
        start.Environment["DemoModule__Auth__Issuer"]=issuer; start.Environment["DemoModule__Auth__Audience"]=audience;
        start.Environment["DemoModule__Auth__ClientId"]=clientId; start.Environment["DemoModule__Auth__KeyId"]=keyId;
        start.Environment["DemoModule__Auth__PublicKeyFile"]=publicPath; start.Environment["DemoModule__Auth__KeyValidUntil"]=DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds().ToString();
        var securityKey=new RsaSecurityKey(rsa) { KeyId=keyId };
        string Token(string identity,string purpose="Bearer",string scope="demo.actions.invoke",long? expiry=null,SecurityKey? signing=null) => new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(new {
            iss=issuer,aud=audience,typ=purpose,client_id=identity,scope,exp=expiry ?? DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds()
        }),new SigningCredentials(signing ?? securityKey,SecurityAlgorithms.RsaSha256));
        using var otherRsa=RSA.Create(2048); var otherKey=new RsaSecurityKey(otherRsa) { KeyId=keyId };
        var valid=Token(clientId); var wrong=Token("other-client"); var wrongSignature=Token(clientId,signing:otherKey);
        var expired=Token(clientId,expiry:DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds());
        var wrongPurpose=Token(clientId,purpose:"ID"); var missingScope=Token(clientId,scope:"demo.panel.read");
        var duplicatePayload=JsonSerializer.Serialize(new { iss=issuer,aud=audience,typ="Bearer",client_id=clientId,scope="demo.actions.invoke",exp=DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds() }).Insert(1,"\"client_id\":\"forged\",");
        var duplicate=new JsonWebTokenHandler().CreateToken(duplicatePayload,new SigningCredentials(securityKey,SecurityAlgorithms.RsaSha256));
        using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
        try
        {
            using var http=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(3) };
            var ready=false;
            for (var i=0;i<80 && !process.HasExited;i++)
            {
                try { using var health=await http.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { ready=true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            Assert.True(ready,"Independent receiver did not start; process output withheld.");
            async Task<HttpStatusCode> Action(string? token)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=JsonContent.Create(new { }) };
                if (token is not null) request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token);
                using var response=await http.SendAsync(request); return response.StatusCode;
            }
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(null));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(wrong));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(wrongSignature));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(expired));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(wrongPurpose));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(missingScope));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(duplicate));
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(valid+"x"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(valid));
            File.SetUnixFileMode(publicPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead|UnixFileMode.OtherRead|UnixFileMode.OtherWrite);
            using var unsafeListener=new TcpListener(IPAddress.Loopback,0); unsafeListener.Start(); var unsafePort=((IPEndPoint)unsafeListener.LocalEndpoint).Port; unsafeListener.Stop();
            start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{unsafePort}";
            using var unsafeProcess=Process.Start(start)!; var unsafeOutput=unsafeProcess.StandardOutput.ReadToEndAsync(); var unsafeError=unsafeProcess.StandardError.ReadToEndAsync();
            try
            {
                var exited=unsafeProcess.WaitForExitAsync();
                Assert.Same(exited,await Task.WhenAny(exited,Task.Delay(TimeSpan.FromSeconds(3))));
                Assert.NotEqual(0,unsafeProcess.ExitCode);
            }
            finally
            {
                if (!unsafeProcess.HasExited) unsafeProcess.Kill(entireProcessTree:true);
                await unsafeProcess.WaitForExitAsync(); var unsafeCapture=await unsafeOutput+await unsafeError;
                File.SetUnixFileMode(publicPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead|UnixFileMode.OtherRead);
                Assert.False(unsafeCapture.Contains(valid,StringComparison.Ordinal),"Secret material detected; capture withheld.");
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync(); var capture=await output+await error;
            var leaked=new[] { valid,wrong,wrongSignature,expired,wrongPurpose,missingScope,duplicate,Convert.ToBase64String(secret) }.Any(value => capture.Contains(value,StringComparison.Ordinal));
            CryptographicOperations.ZeroMemory(secret); Directory.Delete(directory,true);
            Assert.False(leaked,"Secret material detected; capture withheld.");
        }
    }

    [Fact]
    public async Task Independent_receiver_rejects_key_file_readable_by_other_users()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var path=Path.Combine(Path.GetTempPath(),"crm-insecure-fixture-"+Guid.NewGuid().ToString("N"));
        var key=RandomNumberGenerator.GetBytes(32); await File.WriteAllBytesAsync(path,key);
        File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
        try
        {
            var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
            start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
            start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=Guid.NewGuid().ToString("D");
            start.Environment["DemoModule__ManifestHash"]=new string('a',64); start.Environment["DemoModule__ChallengeKeyFile"]=path;
            using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); } }
            var capture=await output+await error;
            Assert.NotEqual(0,process.ExitCode); Assert.True(capture.Contains("DEMO_CONFIGURATION_INVALID",StringComparison.Ordinal),"Safe diagnostic missing; capture withheld.");
            Assert.False(capture.Contains(Convert.ToBase64String(key),StringComparison.Ordinal),"Secret material detected; capture withheld.");
        }
        finally { CryptographicOperations.ZeroMemory(key); File.Delete(path); }
    }

    [Fact]
    public async Task Independent_receiver_serves_health_and_challenge_over_verified_https()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var directory=Path.Combine(Path.GetTempPath(),"crm-independent-tls-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var key=RandomNumberGenerator.GetBytes(32); var keyPath=Path.Combine(directory,"challenge-key");
        await File.WriteAllBytesAsync(keyPath,key); File.SetUnixFileMode(keyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        using var rsa=RSA.Create(2048); var request=new CertificateRequest("CN=receiver-fixture",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var installation=Guid.NewGuid(); const string module="com.example.demo"; var hash=new string('b',64);
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        try
        {
            await WithHttpsReceiverAsync(dll,directory,new Uri($"https://127.0.0.1:{port}/"),certificate,installation,hash,keyPath,key,async client =>
            {
                var nonce=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
                var challenge=Guid.NewGuid(); var issued=DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var expires=issued+60;
                using var response=await client.PostAsJsonAsync(".well-known/crm-installation-challenge",new {
                    challengeId=challenge.ToString("D"),installationId=installation.ToString("D"),manifestHash=hash,
                    source=$"/modules/{module}/installations/{installation:D}",nonce,expiresAt=expires
                });
                Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                var bytes=await response.Content.ReadAsByteArrayAsync();
                Assert.True(InstallationChallengeVerifier.Verify(bytes,key,new(module,challenge,installation,hash,nonce,issued,expires),DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                using var action=await client.PostAsJsonAsync("api/v1/actions/echo",new { });
                Assert.Equal(HttpStatusCode.ServiceUnavailable,action.StatusCode);
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); Directory.Delete(directory,true); }
    }

    internal static async Task WithHttpsReceiverAsync(string dll,string directory,Uri origin,X509Certificate2 certificate,Guid installation,
        string hash,string keyPath,ReadOnlyMemory<byte> key,Func<HttpClient,Task> verify,string? observationFile=null,string? signedHealthPath=null)
    {
        var password=Guid.NewGuid().ToString("N"); var certificatePath=Path.Combine(directory,"receiver.pfx");
        await File.WriteAllBytesAsync(certificatePath,certificate.Export(X509ContentType.Pfx,password));
        File.SetUnixFileMode(certificatePath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=directory,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=origin.GetLeftPart(UriPartial.Authority); start.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
        start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"]=certificatePath; start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"]=password;
        start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=installation.ToString("D");
        start.Environment["DemoModule__ManifestHash"]=hash; start.Environment["DemoModule__ChallengeKeyFile"]=keyPath;
        if (observationFile is not null)
        {
            var hook=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../ReceiverPostObserver/bin/Release/net10.0/ReceiverPostObserver.dll"));
            Assert.True(File.Exists(hook));
            start.Environment["DOTNET_STARTUP_HOOKS"]=hook;
            start.Environment["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"]="ReceiverPostObserver";
            start.Environment["TEST_RECEIVER_POST_OBSERVATIONS"]=observationFile;
            start.Environment["TEST_RECEIVER_HEALTH_PATH"]=signedHealthPath;
        }
        using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
        try
        {
            using var handler=new HttpClientHandler { UseProxy=false,ServerCertificateCustomValidationCallback=(_,peer,_,errors) => peer is not null &&
                (errors & SslPolicyErrors.RemoteCertificateNameMismatch)==0 && peer.GetCertHashString(HashAlgorithmName.SHA256)==certificate.GetCertHashString(HashAlgorithmName.SHA256) };
            using var client=new HttpClient(handler) { BaseAddress=origin,Timeout=TimeSpan.FromSeconds(3) };
            var ready=false;
            for (var i=0;i<100 && !process.HasExited;i++)
            {
                try { using var health=await client.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { ready=true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            Assert.True(ready,"Independent HTTPS receiver did not start; process output withheld.");
            await verify(client);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync();
            var capture=await output+await error;
            Assert.False(capture.Contains(password,StringComparison.Ordinal) || capture.Contains(Convert.ToBase64String(key.Span),StringComparison.Ordinal),"Secret material detected; capture withheld.");
        }
    }

    [Fact]
    public async Task Independent_receiver_answers_bound_challenge_and_rejects_invalid_requests()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var directory=Path.Combine(Path.GetTempPath(),"crm-independent-module-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var key=RandomNumberGenerator.GetBytes(32); var keyPath=Path.Combine(directory,"challenge-key");
        await File.WriteAllBytesAsync(keyPath,key); File.SetUnixFileMode(keyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        var installation=Guid.NewGuid(); var challenge=Guid.NewGuid(); const string module="com.example.demo"; var hash=new string('a',64);
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{port}"; start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
        start.Environment["DemoModule__ModuleId"]=module; start.Environment["DemoModule__InstallationId"]=installation.ToString("D");
        start.Environment["DemoModule__ManifestHash"]=hash; start.Environment["DemoModule__ChallengeKeyFile"]=keyPath;
        using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
        try
        {
            using var client=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(3) };
            var ready=false;
            for (var i=0;i<80 && !process.HasExited;i++)
            {
                try { using var health=await client.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { ready=true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            Assert.True(ready,"Independent receiver did not start; process output withheld.");
            using (var health=await client.GetAsync("health"))
            {
                Assert.Equal("no-store",health.Headers.CacheControl?.ToString());
                using var healthJson=JsonDocument.Parse(await health.Content.ReadAsByteArrayAsync());
                Assert.Equal("ok",healthJson.RootElement.GetProperty("status").GetString());
            }
            var nonce=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
            var expiry=DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds(); var source=$"/modules/{module}/installations/{installation:D}";
            var payload=new { challengeId=challenge.ToString("D"),installationId=installation.ToString("D"),manifestHash=hash,source,nonce,expiresAt=expiry };
            using var response=await client.PostAsJsonAsync(".well-known/crm-installation-challenge",payload);
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            using (var compactType=new StringContent(JsonSerializer.Serialize(payload),Encoding.UTF8))
            {
                compactType.Headers.ContentType=null;
                compactType.Headers.TryAddWithoutValidation("Content-Type","application/json;charset=utf-8");
                using var compactResponse=await client.PostAsync(".well-known/crm-installation-challenge",compactType);
                Assert.Equal(HttpStatusCode.OK,compactResponse.StatusCode);
            }
            using var result=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(),new JsonDocumentOptions { AllowDuplicateProperties=false });
            var frame=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{challenge:D}\n{installation:D}\n{hash}\n{source}\n{nonce}\n{expiry}\n";
            var mac=HMACSHA256.HashData(key,Encoding.ASCII.GetBytes(frame));
            Assert.Equal(Convert.ToBase64String(mac).TrimEnd('=').Replace('+','-').Replace('/','_'),result.RootElement.GetProperty("signature").GetString());
            Assert.Equal(source,result.RootElement.GetProperty("source").GetString());
            var bad=JsonSerializer.Serialize(payload).Insert(1,"\"nonce\":\"duplicate\",");
            using var badResponse=await client.PostAsync(".well-known/crm-installation-challenge",new StringContent(bad,Encoding.UTF8,"application/json"));
            Assert.Equal(HttpStatusCode.BadRequest,badResponse.StatusCode);
            using var mismatch=await client.PostAsJsonAsync(".well-known/crm-installation-challenge",new { payload.challengeId,installationId=Guid.NewGuid().ToString("D"),payload.manifestHash,payload.source,payload.nonce,payload.expiresAt });
            Assert.Equal(HttpStatusCode.BadRequest,mismatch.StatusCode);
            using var expired=await client.PostAsJsonAsync(".well-known/crm-installation-challenge",new { payload.challengeId,payload.installationId,payload.manifestHash,payload.source,payload.nonce,expiresAt=DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds() });
            Assert.Equal(HttpStatusCode.BadRequest,expired.StatusCode);
            using var tooLarge=await client.PostAsync(".well-known/crm-installation-challenge",new StringContent(new string('x',4097),Encoding.UTF8,"application/json"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge,tooLarge.StatusCode);
            using var action=await client.PostAsJsonAsync("api/v1/actions/echo",new { });
            Assert.Equal(HttpStatusCode.ServiceUnavailable,action.StatusCode);
            using var denied=JsonDocument.Parse(await action.Content.ReadAsByteArrayAsync());
            Assert.Equal("INTEGRATION_AUTH_UNAVAILABLE",denied.RootElement.GetProperty("reasonToken").GetString());
            Assert.True(Guid.TryParseExact(denied.RootElement.GetProperty("correlationId").GetString(),"N",out _));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync(); var capture=await output+await error;
            var leaked=capture.Contains(Convert.ToBase64String(key),StringComparison.Ordinal);
            CryptographicOperations.ZeroMemory(key); Directory.Delete(directory,true);
            Assert.False(leaked,"Secret material detected; capture withheld.");
        }
    }
}
