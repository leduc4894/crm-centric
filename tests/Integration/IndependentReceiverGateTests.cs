using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IndependentReceiverGateTests
{
    [Fact]
    public async Task Issuer_client_is_created_disabled_and_cannot_mint_a_token()
    {
        await using var issuer=new KeycloakGateFixture(); await issuer.StartAsync("https://receiver.example",default);
        using var provision=KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint);
        var installation=Guid.NewGuid(); var generation=Guid.NewGuid(); var operation=Guid.NewGuid();
        var secret=RandomNumberGenerator.GetBytes(32); var correlation=Guid.NewGuid();
        try
        {
            var result=await provision.CreateDisabledAsync(issuer.AdminToken,"fixture",installation,generation,operation,"https://receiver.example",KeycloakGateFixture.GateClientId,
                ["demo.actions.invoke"],secret,correlation,default);
            Assert.NotNull(result); Assert.NotEqual(Guid.Empty,result.ClientUuid);
            var encoded=Convert.ToBase64String(secret).TrimEnd('=').Replace('+','-').Replace('/','_');
            Assert.NotEqual(HttpStatusCode.OK,await issuer.TryClientTokenAsync(result.ClientId,encoded,default));
            // Test-only enablement checks the minted token's actual profile;
            // production activation requires the independent guarded path.
            await issuer.EnableFixtureClientAsync(result.ClientUuid,default);
            var token=await issuer.IssueFixtureClientTokenAsync(result.ClientId,encoded,default);
            var verified=await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(token,KeycloakGateFixture.Issuer,"https://receiver.example",
                [new RsaSecurityKey(issuer.PublicKey) { KeyId=issuer.KeyId }],[SecurityAlgorithms.RsaSha256]);
            Assert.NotNull(verified); Assert.Equal(result.ClientId,verified.ClientId);
            Assert.Equal(new[] { "demo.actions.invoke" },verified.Scopes.ToArray());
            Assert.InRange((verified.ExpiresAt-DateTimeOffset.UtcNow).TotalSeconds,1,300);
            Assert.Null(await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(token,KeycloakGateFixture.Issuer,"https://different.example",
                [new RsaSecurityKey(issuer.PublicKey) { KeyId=issuer.KeyId }],[SecurityAlgorithms.RsaSha256]));
            var credentials=Convert.ToBase64String(Encoding.UTF8.GetBytes(KeycloakGateFixture.GateClientId+":"+issuer.GateSecret));
            var body=Encoding.UTF8.GetBytes("token="+Uri.EscapeDataString(token));
            try
            {
                using var active=await issuer.IntrospectAsync(body,"Basic "+credentials,default);
                Assert.True(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(await active.Content.ReadAsByteArrayAsync(),verified));
                await issuer.RevokeFixtureClientTokenAsync(result.ClientId,encoded,token,default);
                using var revoked=await issuer.IntrospectAsync(body,"Basic "+credentials,default);
                Assert.False(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(await revoked.Content.ReadAsByteArrayAsync(),verified));
            }
            finally { CryptographicOperations.ZeroMemory(body); }
            await issuer.SetFixtureClientLifetimeAsync(result.ClientUuid,2,default);
            var shortToken=await issuer.IssueFixtureClientTokenAsync(result.ClientId,encoded,default);
            var shortJwt=new JsonWebTokenHandler().ReadJsonWebToken(shortToken);
            var untilExpiry=shortJwt.ValidTo-DateTime.UtcNow;
            Assert.InRange(untilExpiry.TotalSeconds,-1,3);
            if (untilExpiry>TimeSpan.Zero) await Task.Delay(untilExpiry+TimeSpan.FromSeconds(1));
            Assert.Null(await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(shortToken,KeycloakGateFixture.Issuer,"https://receiver.example",
                [new RsaSecurityKey(issuer.PublicKey) { KeyId=issuer.KeyId }],[SecurityAlgorithms.RsaSha256]));
            var unscopedSecret=RandomNumberGenerator.GetBytes(32);
            try
            {
                await issuer.CreateFixtureScopeAsync("demo.other",default);
                var unscoped=await provision.CreateDisabledAsync(issuer.AdminToken,"fixture",installation,Guid.NewGuid(),Guid.NewGuid(),"https://receiver.example",KeycloakGateFixture.GateClientId,
                    ["demo.other"],unscopedSecret,correlation,default);
                Assert.NotNull(unscoped);
                await issuer.EnableFixtureClientAsync(unscoped.ClientUuid,default);
                var unscopedEncoded=Convert.ToBase64String(unscopedSecret).TrimEnd('=').Replace('+','-').Replace('/','_');
                var unscopedRaw=await issuer.IssueFixtureClientTokenAsync(unscoped.ClientId,unscopedEncoded,default);
                var unscopedToken=await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(unscopedRaw,KeycloakGateFixture.Issuer,"https://receiver.example",
                    [new RsaSecurityKey(issuer.PublicKey) { KeyId=issuer.KeyId }],[SecurityAlgorithms.RsaSha256]);
                Assert.NotNull(unscopedToken); Assert.DoesNotContain("demo.actions.invoke",unscopedToken.Scopes);
                var root=new DirectoryInfo(AppContext.BaseDirectory);
                while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
                Assert.NotNull(root);
                var manifestBytes=await File.ReadAllBytesAsync(Path.Combine(root.FullName,"tests/Contract/fixtures/wave3-publisher/manifest.json"));
                var proof=new VerifiedPublisher("com.example.demo","fixture-publisher-1",1,Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),"demo.",[new Uri("https://demo.example.net")]);
                var manifest=ManifestValidator.Validate(manifestBytes,proof);
                Assert.False(IntegrationApprovedAction.Matches(manifest,"demo.echo.v1","https://demo.example.net/api/v1/actions/echo",unscopedToken.Scopes,["demo.actions.invoke"]));
            }
            finally { CryptographicOperations.ZeroMemory(unscopedSecret); }
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    [Fact]
    public async Task Real_issuer_provides_scoped_token_and_current_revocation()
    {
        await using var issuer=new KeycloakGateFixture(); await issuer.StartAsync("https://receiver.example",default);
        var token=await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(issuer.Token,KeycloakGateFixture.Issuer,"https://receiver.example",
            [new RsaSecurityKey(issuer.PublicKey) { KeyId=issuer.KeyId }],[SecurityAlgorithms.RsaSha256]);
        Assert.NotNull(token); Assert.Contains("demo.actions.invoke",token.Scopes);
        var credentials=Convert.ToBase64String(Encoding.UTF8.GetBytes(KeycloakGateFixture.GateClientId+":"+issuer.GateSecret));
        var body=Encoding.UTF8.GetBytes("token="+Uri.EscapeDataString(issuer.Token));
        try
        {
            using var active=await issuer.IntrospectAsync(body,"Basic "+credentials,default);
            Assert.Equal(HttpStatusCode.OK,active.StatusCode);
            Assert.True(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(await active.Content.ReadAsByteArrayAsync(),token));
            await issuer.RevokeAsync(default);
            using var revoked=await issuer.IntrospectAsync(body,"Basic "+credentials,default);
            using var json=JsonDocument.Parse(await revoked.Content.ReadAsByteArrayAsync());
            Assert.False(json.RootElement.GetProperty("active").GetBoolean());
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    // The CRM gate is the real HTTP endpoint and runtime; only its recovery
    // assurance and issuer responses are fixture-provided in this local test.
    internal static async Task ExerciseRealGateAsync(string gateOrigin,X509Certificate2 serverCertificate,X509Certificate2 receiverCertificate,
        RSA issuerKey,string keyId,string issuer,string audience,string clientId,Guid installation,string manifestHash,string token,
        Func<Task> revoke,Func<Task> stopGate,CancellationToken ct)
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var directory=Path.Combine(Path.GetTempPath(),"crm-real-gate-receiver-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        await using var database=new PostgresFixture(durableCommits:true);
        await database.InitializeAsync();
        var secret=RandomNumberGenerator.GetBytes(32); var pfxPassword=Guid.NewGuid().ToString("N");
        try
        {
            await using (var owner=new NpgsqlConnection(database.MigrationConnectionString))
            {
                await owner.OpenAsync(ct);
                await PostgresFixture.ExecuteAsync(owner,await File.ReadAllTextAsync(Path.Combine(root.FullName,"examples/demo-module/schema.sql"),ct));
                await using (var insert=new NpgsqlCommand("INSERT INTO demo.installation(singleton,id) VALUES(true,$1)",owner))
                { insert.Parameters.AddWithValue(installation); await insert.ExecuteNonQueryAsync(ct); }
                await using (var member=new NpgsqlCommand("INSERT INTO demo.members(installation_id,external_id) VALUES($1,'fixture-member')",owner))
                { member.Parameters.AddWithValue(installation); await member.ExecuteNonQueryAsync(ct); }
                var role=PostgresFixture.Quote(database.ApplicationRole);
                await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA demo TO {role}; GRANT EXECUTE ON FUNCTION demo.apply_echo(uuid,uuid,text,text,text) TO {role}");
            }
            await using (var admin=new NpgsqlConnection(database.AdminConnectionString))
            {
                await admin.OpenAsync(ct); var role=PostgresFixture.Quote(database.ApplicationRole);
                await PostgresFixture.ExecuteAsync(admin,$"ALTER ROLE {role} SET log_parameter_max_length=0; ALTER ROLE {role} SET log_parameter_max_length_on_error=0");
            }
            async Task<string> PrivateFile(string name,byte[] bytes)
            {
                var path=Path.Combine(directory,name);
                await using var file=new FileStream(path,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite });
                await file.WriteAsync(bytes,ct); return path;
            }
            var keyPath=await PrivateFile("challenge",secret);
            var certPath=await PrivateFile("receiver.pfx",receiverCertificate.Export(X509ContentType.Pfx,pfxPassword));
            var passwordPath=await PrivateFile("password",Encoding.UTF8.GetBytes(pfxPassword));
            var publicPath=await PrivateFile("issuer.pem",Encoding.UTF8.GetBytes(issuerKey.ExportSubjectPublicKeyInfoPem()));
            var rootPath=await PrivateFile("gate-root.pem",Encoding.UTF8.GetBytes(serverCertificate.ExportCertificatePem()));
            var dbOptions=new NpgsqlConnectionStringBuilder(database.ApplicationConnectionString) { Host="127.0.0.1",SslMode=SslMode.Disable,IncludeErrorDetail=false,LogParameters=false };
            var databasePath=await PrivateFile("database",Encoding.UTF8.GetBytes(dbOptions.ConnectionString));
            using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start(); var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
            start.ArgumentList.Add(dll); start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{port}"; start.Environment["ASPNETCORE_ENVIRONMENT"]="Testing";
            start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=installation.ToString("D");
            start.Environment["DemoModule__ManifestHash"]=manifestHash; start.Environment["DemoModule__ChallengeKeyFile"]=keyPath;
            start.Environment["DemoModule__Auth__Issuer"]=issuer; start.Environment["DemoModule__Auth__Audience"]=audience; start.Environment["DemoModule__Auth__ClientId"]=clientId;
            start.Environment["DemoModule__Auth__KeyId"]=keyId; start.Environment["DemoModule__Auth__PublicKeyFile"]=publicPath;
            start.Environment["DemoModule__Auth__KeyValidUntil"]=DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds().ToString();
            start.Environment["DemoModule__Gate__Url"]=gateOrigin+"/api/v1/integrations/authorization-checks";
            start.Environment["DemoModule__Gate__ActionEndpoint"]=audience+"/api/v1/actions/echo";
            start.Environment["DemoModule__Gate__ClientCertificateFile"]=certPath; start.Environment["DemoModule__Gate__ClientCertificatePasswordFile"]=passwordPath;
            start.Environment["DemoModule__Gate__TestServerRootFile"]=rootPath; start.Environment["DemoModule__Storage__ConnectionFile"]=databasePath;
            using var process=Process.Start(start)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
            try
            {
                using var http=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{port}/"),Timeout=TimeSpan.FromSeconds(10) };
                var ready=false;
                for (var i=0;i<100 && !process.HasExited;i++)
                {
                    try { using var health=await http.GetAsync("health",ct); if (health.IsSuccessStatusCode) { ready=true; break; } }
                    catch (HttpRequestException) { }
                    await Task.Delay(100,ct);
                }
                Assert.True(ready,"Independent receiver did not start; process output withheld.");
                async Task<HttpStatusCode> Action(string member)
                {
                    var run=Guid.NewGuid();
                    var body=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=run.ToString("D"),contactRef=new { entityType="demo.member",externalId=member },input=new { message="hello" } });
                    using var request=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=new ByteArrayContent(body) };
                    request.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token); request.Headers.Add("Idempotency-Key",run.ToString("D"));
                    using var response=await http.SendAsync(request,ct); return response.StatusCode;
                }
                Assert.Equal(HttpStatusCode.OK,await Action("fixture-member"));
                Assert.Equal(HttpStatusCode.NotFound,await Action("other-tenant-member"));
                await revoke(); Assert.Equal(HttpStatusCode.Forbidden,await Action("fixture-member"));
                await stopGate(); Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action("fixture-member"));
                await using var verify=new NpgsqlConnection(database.AdminConnectionString); await verify.OpenAsync(ct);
                await using var count=new NpgsqlCommand("SELECT count(*) FROM demo.echo_effects",verify);
                Assert.Equal(1L,await count.ExecuteScalarAsync(ct));
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree:true);
                await process.WaitForExitAsync(); var capture=await output+await error;
                Assert.False(capture.Contains(token,StringComparison.Ordinal) || capture.Contains(pfxPassword,StringComparison.Ordinal) || capture.Contains(Convert.ToBase64String(secret),StringComparison.Ordinal),"Secret material detected; process output withheld.");
            }
        }
        finally { CryptographicOperations.ZeroMemory(secret); Directory.Delete(directory,true); }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task Receiver_uses_mtls_gate_bound_to_exact_action_and_durable_effect_store(bool withStore,bool liveKeys)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
        Assert.True(File.Exists(dll),"Build the independent receiver before running this test.");
        var directory=Path.Combine(Path.GetTempPath(),"crm-receiver-gate-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var installation=Guid.NewGuid();
        await using var database=withStore ? new PostgresFixture(durableCommits:true) : null;
        string? databasePath=null,databasePassword=null;
        if (database is not null)
        {
            await database.InitializeAsync();
            await using var ownerDb=new NpgsqlConnection(database.MigrationConnectionString); await ownerDb.OpenAsync();
            var schema=await File.ReadAllTextAsync(Path.Combine(root.FullName,"examples/demo-module/schema.sql"));
            await PostgresFixture.ExecuteAsync(ownerDb,schema);
            await using (var setup=new NpgsqlCommand("INSERT INTO demo.installation(singleton,id) VALUES(true,$1)",ownerDb))
            { setup.Parameters.AddWithValue(installation); await setup.ExecuteNonQueryAsync(); }
            await using (var member=new NpgsqlCommand("INSERT INTO demo.members(installation_id,external_id) VALUES($1,'fixture-member')",ownerDb))
            { member.Parameters.AddWithValue(installation); await member.ExecuteNonQueryAsync(); }
            var role=PostgresFixture.Quote(database.ApplicationRole);
            await PostgresFixture.ExecuteAsync(ownerDb,$"GRANT USAGE ON SCHEMA demo TO {role}; GRANT EXECUTE ON FUNCTION demo.apply_echo(uuid,uuid,text,text,text) TO {role}");
            await using var adminDb=new NpgsqlConnection(database.AdminConnectionString); await adminDb.OpenAsync();
            await PostgresFixture.ExecuteAsync(adminDb,$"ALTER ROLE {role} SET log_parameter_max_length=0; ALTER ROLE {role} SET log_parameter_max_length_on_error=0");
            var options=new NpgsqlConnectionStringBuilder(database.ApplicationConnectionString) { Host="127.0.0.1",SslMode=SslMode.Disable,IncludeErrorDetail=false,LogParameters=false };
            databasePassword=options.Password; databasePath=Path.Combine(directory,"database-connection");
            await File.WriteAllTextAsync(databasePath,options.ConnectionString); File.SetUnixFileMode(databasePath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        }
        var secret=RandomNumberGenerator.GetBytes(32); var secretPath=Path.Combine(directory,"challenge-key");
        await File.WriteAllBytesAsync(secretPath,secret); File.SetUnixFileMode(secretPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        using var issuerRsa=RSA.Create(2048); var publicPath=Path.Combine(directory,"issuer-key.pem");
        await File.WriteAllTextAsync(publicPath,issuerRsa.ExportSubjectPublicKeyInfoPem());
        File.SetUnixFileMode(publicPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead|UnixFileMode.OtherRead);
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
        var connections=new HashSet<string>(StringComparer.Ordinal);
        var decision="allow"; Guid expectedRun=Guid.Empty; string expectedHash="",expectedToken="";
        var gateBuilder=WebApplication.CreateBuilder(); gateBuilder.Logging.ClearProviders();
        gateBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback,0,endpoint => endpoint.UseHttps(https => {
            https.ServerCertificate=serverCertificate; https.ClientCertificateMode=ClientCertificateMode.AllowCertificate;
            https.ClientCertificateValidation=(certificate,_,_) => certificate.GetCertHashString(HashAlgorithmName.SHA256)==clientCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        })));
        await using var gate=gateBuilder.Build();
        gate.Run(async context => {
            if (context.Request.Path=="/jwks")
            {
                var publicKey=issuerRsa.ExportParameters(false);
                await context.Response.WriteAsJsonAsync(new { keys=new[] { new { kty="RSA",kid="issuer-key",alg="RS256",use="sig",n=Base64UrlEncoder.Encode(publicKey.Modulus),e=Base64UrlEncoder.Encode(publicKey.Exponent) } } });
                return;
            }
            if (context.Connection.ClientCertificate is null) { context.Response.StatusCode=401; return; }
            Interlocked.Increment(ref gateCalls);
            lock (connections) connections.Add(context.Connection.Id);
            using var document=await JsonDocument.ParseAsync(context.Request.Body,new JsonDocumentOptions { AllowDuplicateProperties=false });
            var body=document.RootElement; var check=body.GetProperty("checkId").GetString();
            lock (seenChecks) { if (check is null || !seenChecks.Add(check)) uniqueChecks=false; }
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
        start.Environment["DemoModule__ModuleId"]="com.example.demo"; start.Environment["DemoModule__InstallationId"]=installation.ToString("D");
        start.Environment["DemoModule__ManifestHash"]=new string('a',64); start.Environment["DemoModule__ChallengeKeyFile"]=secretPath;
        start.Environment["DemoModule__Auth__Issuer"]=issuer; start.Environment["DemoModule__Auth__Audience"]=audience; start.Environment["DemoModule__Auth__ClientId"]=clientId;
        if (liveKeys)
        {
            start.Environment["DemoModule__Auth__JwksUrl"]=$"https://127.0.0.1:{gatePort}/jwks";
            start.Environment["DemoModule__Auth__TestJwksRootFile"]=serverRoot;
        }
        else
        {
            start.Environment["DemoModule__Auth__KeyId"]=keyId; start.Environment["DemoModule__Auth__PublicKeyFile"]=publicPath; start.Environment["DemoModule__Auth__KeyValidUntil"]=DateTimeOffset.UtcNow.AddMinutes(4).ToUnixTimeSeconds().ToString();
        }
        start.Environment["DemoModule__Gate__Url"]=$"https://127.0.0.1:{gatePort}/api/v1/integrations/authorization-checks";
        start.Environment["DemoModule__Gate__ActionEndpoint"]="https://receiver.example/api/v1/actions/echo";
        start.Environment["DemoModule__Gate__ClientCertificateFile"]=pfxPath; start.Environment["DemoModule__Gate__ClientCertificatePasswordFile"]=passwordPath;
        start.Environment["DemoModule__Gate__TestServerRootFile"]=serverRoot;
        if (databasePath is not null) start.Environment["DemoModule__Storage__ConnectionFile"]=databasePath;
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
                using var response=await http.SendAsync(request);
                if (response.StatusCode==HttpStatusCode.OK)
                {
                    using var outputJson=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(),new JsonDocumentOptions { AllowDuplicateProperties=false });
                    Assert.Equal(id.ToString("D"),outputJson.RootElement.GetProperty("actionRunId").GetString());
                    Assert.Equal("hello",outputJson.RootElement.GetProperty("output").GetProperty("message").GetString());
                }
                return response.StatusCode;
            }
            Assert.Equal(HttpStatusCode.Unauthorized,await Action(token+"x",run,actionBody)); Assert.Equal(0,gateCalls);
            Assert.Equal(HttpStatusCode.BadRequest,await Action(token,Guid.NewGuid(),actionBody)); Assert.Equal(0,gateCalls);
            Assert.Equal(HttpStatusCode.BadRequest,await Action(token,run,actionBody,"?unexpected=1")); Assert.Equal(0,gateCalls);
            var duplicateAction=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(actionBody).Insert(1,"\"actionId\":\"forged\","));
            Assert.Equal(HttpStatusCode.BadRequest,await Action(token,run,duplicateAction)); Assert.Equal(0,gateCalls);
            Assert.Equal(withStore ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable,await Action(token,run,actionBody)); Assert.Equal(1,gateCalls); Assert.True(gateMatched);
            var concurrentRun=Guid.Empty;
            if (withStore)
            {
                concurrentRun=Guid.NewGuid();
                var concurrentBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=concurrentRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="hello" } });
                expectedRun=concurrentRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(concurrentBody));
                var duplicates=await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Action(token,concurrentRun,concurrentBody)));
                Assert.All(duplicates,status => Assert.Equal(HttpStatusCode.OK,status));
                var changed=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=run.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="changed" } });
                expectedRun=run; expectedHash=Convert.ToHexStringLower(SHA256.HashData(changed));
                Assert.Equal(HttpStatusCode.Conflict,await Action(token,run,changed));
                var missingRun=Guid.NewGuid();
                var missing=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=missingRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="missing-member" },input=new { message="hello" } });
                expectedRun=missingRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(missing));
                Assert.Equal(HttpStatusCode.NotFound,await Action(token,missingRun,missing));
                expectedRun=run; expectedHash=Convert.ToHexStringLower(SHA256.HashData(actionBody));
            }
            decision="deny";
            Assert.Equal(HttpStatusCode.Forbidden,await Action(token,run,actionBody)); Assert.Equal(withStore ? 12 : 2,gateCalls); Assert.True(gateMatched);
            foreach (var scenario in new[] { "missing-cache","redirect","unavailable","duplicate","oversized","wrong-type","wrong-check","expired","long-expiry" })
            {
                decision=scenario;
                Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(token,run,actionBody));
                Assert.True(gateMatched);
            }
            var expectedCalls=withStore ? 21 : 11;
            Assert.Equal(expectedCalls,gateCalls); Assert.True(uniqueChecks);
            lock (connections) Assert.Equal(gateCalls,connections.Count);
            if (database is not null)
            {
                await using (var runtime=new NpgsqlConnection(database.ApplicationConnectionString))
                {
                    await runtime.OpenAsync();
                    await using var forbidden=new NpgsqlCommand("SELECT count(*) FROM demo.echo_effects",runtime);
                    var denied=await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteScalarAsync());
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
                    await using var foreign=new NpgsqlCommand("SELECT outcome FROM demo.apply_echo($1,$2,$3,$4,$5)",runtime);
                    foreign.Parameters.AddWithValue(Guid.NewGuid()); foreign.Parameters.AddWithValue(Guid.NewGuid()); foreign.Parameters.AddWithValue(new string('a',64));
                    foreign.Parameters.AddWithValue("fixture-member"); foreign.Parameters.AddWithValue("hello");
                    Assert.Equal("not_found",await foreign.ExecuteScalarAsync());
                }
                await using var verify=new NpgsqlConnection(database.AdminConnectionString); await verify.OpenAsync();
                await using var count=new NpgsqlCommand("SELECT count(*) FROM demo.echo_effects WHERE installation_id=$1 AND action_run_id=$2",verify);
                count.Parameters.AddWithValue(installation); count.Parameters.AddWithValue(run);
                Assert.Equal(1L,await count.ExecuteScalarAsync());
                count.Parameters[1].Value=concurrentRun;
                Assert.Equal(1L,await count.ExecuteScalarAsync());

                var options=new NpgsqlConnectionStringBuilder(database.ApplicationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
                options.Host="127.0.0.1"; options.Port=proxy.Port;
                var proxyPath=Path.Combine(directory,"database-proxy");
                await File.WriteAllTextAsync(proxyPath,options.ConnectionString); File.SetUnixFileMode(proxyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                using var uncertainListener=new TcpListener(IPAddress.Loopback,0); uncertainListener.Start(); var uncertainPort=((IPEndPoint)uncertainListener.LocalEndpoint).Port; uncertainListener.Stop();
                start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{uncertainPort}";
                start.Environment["DemoModule__Storage__ConnectionFile"]=proxyPath;
                using var uncertain=Process.Start(start)!; var uncertainOutput=uncertain.StandardOutput.ReadToEndAsync(); var uncertainError=uncertain.StandardError.ReadToEndAsync();
                try
                {
                    using var uncertainHttp=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{uncertainPort}/"),Timeout=TimeSpan.FromSeconds(7) };
                    var uncertainReady=false;
                    for (var i=0;i<80 && !uncertain.HasExited;i++)
                    {
                        try { using var health=await uncertainHttp.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { uncertainReady=true; break; } }
                        catch (HttpRequestException) { }
                        await Task.Delay(100);
                    }
                    Assert.True(uncertainReady,"Commit-failure receiver did not start; output withheld.");
                    var uncertainRun=Guid.NewGuid();
                    var uncertainBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=uncertainRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="hello" } });
                    expectedRun=uncertainRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(uncertainBody)); decision="allow";
                    proxy.DropNextCommitAcknowledgement();
                    using var request=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=new ByteArrayContent(uncertainBody) };
                    request.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    request.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token); request.Headers.Add("Idempotency-Key",uncertainRun.ToString("D"));
                    using var response=await uncertainHttp.SendAsync(request);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode); Assert.True(proxy.DroppedCommit);
                    count.Parameters[1].Value=uncertainRun;
                    Assert.Equal(1L,await count.ExecuteScalarAsync());
                    Assert.Equal(HttpStatusCode.OK,await Action(token,uncertainRun,uncertainBody));
                    Assert.Equal(1L,await count.ExecuteScalarAsync());
                    expectedCalls+=2;
                    Assert.Equal(expectedCalls,gateCalls); Assert.True(uniqueChecks);
                }
                finally
                {
                    if (!uncertain.HasExited) uncertain.Kill(entireProcessTree:true);
                    await uncertain.WaitForExitAsync(); var uncertainCapture=await uncertainOutput+await uncertainError;
                    Assert.False(uncertainCapture.Contains(token,StringComparison.Ordinal) || uncertainCapture.Contains(password,StringComparison.Ordinal) ||
                        (databasePassword is not null && uncertainCapture.Contains(databasePassword,StringComparison.Ordinal)),"Secret material detected; capture withheld.");
                    start.Environment["DemoModule__Storage__ConnectionFile"]=databasePath;
                }
                await using var blocker=new NpgsqlConnection(database.MigrationConnectionString); await blocker.OpenAsync();
                await using var lockTransaction=await blocker.BeginTransactionAsync();
                await using (var hold=new NpgsqlCommand("SELECT external_id FROM demo.members WHERE installation_id=$1 AND external_id='fixture-member' FOR UPDATE",blocker,lockTransaction))
                { hold.Parameters.AddWithValue(installation); Assert.NotNull(await hold.ExecuteScalarAsync()); }
                var blockedRun=Guid.NewGuid();
                var blockedBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=blockedRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="hello" } });
                expectedRun=blockedRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(blockedBody)); decision="allow";
                var beforeBlocked=gateCalls; var blocked=Action(token,blockedRun,blockedBody);
                for (var i=0;i<50 && Volatile.Read(ref gateCalls)==beforeBlocked;i++) await Task.Delay(100);
                Assert.Equal(beforeBlocked+1,gateCalls);
                Assert.NotSame(blocked,await Task.WhenAny(blocked,Task.Delay(200)));
                await Task.Delay(TimeSpan.FromMilliseconds(3500));
                await lockTransaction.CommitAsync();
                Assert.Equal(HttpStatusCode.ServiceUnavailable,await blocked);
                count.Parameters[1].Value=blockedRun;
                Assert.Equal(0L,await count.ExecuteScalarAsync());
                expectedCalls++;
                Assert.Equal(expectedCalls,gateCalls); Assert.True(uniqueChecks);

                await using var installationLock=await blocker.BeginTransactionAsync();
                await using (var holdInstallation=new NpgsqlCommand("SELECT id FROM demo.installation WHERE singleton FOR UPDATE",blocker,installationLock))
                    Assert.NotNull(await holdInstallation.ExecuteScalarAsync());
                var expiredConflictBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=run.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="changed" } });
                expectedRun=run; expectedHash=Convert.ToHexStringLower(SHA256.HashData(expiredConflictBody));
                var beforeExpiredConflict=gateCalls; var expiredConflict=Action(token,run,expiredConflictBody);
                for (var i=0;i<50 && Volatile.Read(ref gateCalls)==beforeExpiredConflict;i++) await Task.Delay(100);
                Assert.Equal(beforeExpiredConflict+1,gateCalls);
                Assert.NotSame(expiredConflict,await Task.WhenAny(expiredConflict,Task.Delay(200)));
                await Task.Delay(TimeSpan.FromMilliseconds(3500));
                await installationLock.CommitAsync();
                Assert.Equal(HttpStatusCode.ServiceUnavailable,await expiredConflict);
                expectedCalls++;
                Assert.Equal(expectedCalls,gateCalls); Assert.True(uniqueChecks);

                var role=PostgresFixture.Quote(database.ApplicationRole);
                await PostgresFixture.ExecuteAsync(verify,$"ALTER ROLE {role} SET log_parameter_max_length=-1");
                using var unsafeListener=new TcpListener(IPAddress.Loopback,0); unsafeListener.Start(); var unsafePort=((IPEndPoint)unsafeListener.LocalEndpoint).Port; unsafeListener.Stop();
                start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{unsafePort}";
                using var unsafeProcess=Process.Start(start)!; var unsafeOutput=unsafeProcess.StandardOutput.ReadToEndAsync(); var unsafeError=unsafeProcess.StandardError.ReadToEndAsync();
                try
                {
                    using var unsafeHttp=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{unsafePort}/"),Timeout=TimeSpan.FromSeconds(7) };
                    var unsafeReady=false;
                    for (var i=0;i<80 && !unsafeProcess.HasExited;i++)
                    {
                        try { using var health=await unsafeHttp.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { unsafeReady=true; break; } }
                        catch (HttpRequestException) { }
                        await Task.Delay(100);
                    }
                    Assert.True(unsafeReady,"Unsafe-log receiver did not start; output withheld.");
                    var unsafeRun=Guid.NewGuid(); var sensitiveMarker="fixture-"+Guid.NewGuid().ToString("N");
                    var unsafeBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=unsafeRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message=sensitiveMarker } });
                    expectedRun=unsafeRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(unsafeBody)); decision="allow";
                    using var unsafeRequest=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=new ByteArrayContent(unsafeBody) };
                    unsafeRequest.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    unsafeRequest.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token); unsafeRequest.Headers.Add("Idempotency-Key",unsafeRun.ToString("D"));
                    using var unsafeResponse=await unsafeHttp.SendAsync(unsafeRequest);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,unsafeResponse.StatusCode);
                    count.Parameters[1].Value=unsafeRun; Assert.Equal(0L,await count.ExecuteScalarAsync());
                    var logs=await ContainerImages.Docker(false,"logs",database.Container.Id);
                    Assert.False((logs.Output+logs.Error).Contains(sensitiveMarker,StringComparison.Ordinal),"Sensitive database material detected; capture withheld.");
                    expectedCalls++; Assert.Equal(expectedCalls,gateCalls); Assert.True(uniqueChecks);
                }
                finally
                {
                    if (!unsafeProcess.HasExited) unsafeProcess.Kill(entireProcessTree:true);
                    await unsafeProcess.WaitForExitAsync(); var unsafeCapture=await unsafeOutput+await unsafeError;
                    await PostgresFixture.ExecuteAsync(verify,$"ALTER ROLE {role} SET log_parameter_max_length=0");
                    Assert.False(unsafeCapture.Contains(token,StringComparison.Ordinal) || unsafeCapture.Contains(password,StringComparison.Ordinal) ||
                        (databasePassword is not null && unsafeCapture.Contains(databasePassword,StringComparison.Ordinal)),"Secret material detected; capture withheld.");
                }

                var adminOptions=new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Host="127.0.0.1",SslMode=SslMode.Disable,IncludeErrorDetail=false,LogParameters=false };
                var adminRole=PostgresFixture.Quote(adminOptions.Username!);
                await PostgresFixture.ExecuteAsync(verify,$"ALTER ROLE {adminRole} SET log_parameter_max_length=0; ALTER ROLE {adminRole} SET log_parameter_max_length_on_error=0");
                var adminPath=Path.Combine(directory,"admin-connection"); await File.WriteAllTextAsync(adminPath,adminOptions.ConnectionString);
                File.SetUnixFileMode(adminPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                using var privilegedListener=new TcpListener(IPAddress.Loopback,0); privilegedListener.Start(); var privilegedPort=((IPEndPoint)privilegedListener.LocalEndpoint).Port; privilegedListener.Stop();
                start.Environment["ASPNETCORE_URLS"]=$"http://127.0.0.1:{privilegedPort}"; start.Environment["DemoModule__Storage__ConnectionFile"]=adminPath;
                using var privileged=Process.Start(start)!; var privilegedOutput=privileged.StandardOutput.ReadToEndAsync(); var privilegedError=privileged.StandardError.ReadToEndAsync();
                try
                {
                    using var privilegedHttp=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{privilegedPort}/"),Timeout=TimeSpan.FromSeconds(7) };
                    var privilegedReady=false;
                    for (var i=0;i<80 && !privileged.HasExited;i++)
                    {
                        try { using var health=await privilegedHttp.GetAsync("health"); if (health.StatusCode==HttpStatusCode.OK) { privilegedReady=true; break; } }
                        catch (HttpRequestException) { }
                        await Task.Delay(100);
                    }
                    Assert.True(privilegedReady,"Privileged-role receiver did not start; output withheld.");
                    var privilegedRun=Guid.NewGuid();
                    var privilegedBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=privilegedRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="hello" } });
                    expectedRun=privilegedRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(privilegedBody)); decision="allow";
                    using var privilegedRequest=new HttpRequestMessage(HttpMethod.Post,"api/v1/actions/echo") { Content=new ByteArrayContent(privilegedBody) };
                    privilegedRequest.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    privilegedRequest.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token); privilegedRequest.Headers.Add("Idempotency-Key",privilegedRun.ToString("D"));
                    using var privilegedResponse=await privilegedHttp.SendAsync(privilegedRequest);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,privilegedResponse.StatusCode);
                    count.Parameters[1].Value=privilegedRun; Assert.Equal(0L,await count.ExecuteScalarAsync());
                    expectedCalls++; Assert.Equal(expectedCalls,gateCalls);
                }
                finally
                {
                    if (!privileged.HasExited) privileged.Kill(entireProcessTree:true);
                    await privileged.WaitForExitAsync(); var privilegedCapture=await privilegedOutput+await privilegedError;
                    Assert.False(privilegedCapture.Contains(token,StringComparison.Ordinal) || privilegedCapture.Contains(password,StringComparison.Ordinal) ||
                        (adminOptions.Password is not null && privilegedCapture.Contains(adminOptions.Password,StringComparison.Ordinal)),"Secret material detected; capture withheld.");
                    start.Environment["DemoModule__Storage__ConnectionFile"]=databasePath;
                }

                var driftChecks=new (string Enable,string Disable)[] {
                    ("CREATE SCHEMA platform","DROP SCHEMA platform"),
                    ($"GRANT SELECT ON demo.echo_effects TO {role}",$"REVOKE SELECT ON demo.echo_effects FROM {role}"),
                    ("GRANT EXECUTE ON FUNCTION demo.apply_echo(uuid,uuid,text,text,text) TO PUBLIC","REVOKE EXECUTE ON FUNCTION demo.apply_echo(uuid,uuid,text,text,text) FROM PUBLIC")
                };
                foreach (var (enable,disable) in driftChecks)
                {
                    await PostgresFixture.ExecuteAsync(verify,enable);
                    try
                    {
                        var driftRun=Guid.NewGuid();
                        var driftBody=JsonSerializer.SerializeToUtf8Bytes(new { actionId="demo.echo.v1",actionRunId=driftRun.ToString("D"),contactRef=new { entityType="demo.member",externalId="fixture-member" },input=new { message="hello" } });
                        expectedRun=driftRun; expectedHash=Convert.ToHexStringLower(SHA256.HashData(driftBody)); decision="allow";
                        Assert.Equal(HttpStatusCode.ServiceUnavailable,await Action(token,driftRun,driftBody));
                        count.Parameters[1].Value=driftRun; Assert.Equal(0L,await count.ExecuteScalarAsync());
                        expectedCalls++; Assert.Equal(expectedCalls,gateCalls);
                    }
                    finally { await PostgresFixture.ExecuteAsync(verify,disable); }
                }
            }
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
                Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode); Assert.Equal(expectedCalls,gateCalls);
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
            var leaked=capture.Contains(password,StringComparison.Ordinal) || capture.Contains(token,StringComparison.Ordinal) || capture.Contains(Convert.ToBase64String(secret),StringComparison.Ordinal) ||
                (databasePassword is not null && capture.Contains(databasePassword,StringComparison.Ordinal));
            CryptographicOperations.ZeroMemory(secret); Directory.Delete(directory,true);
            Assert.False(leaked,"Secret material detected; capture withheld.");
        }
    }
}
