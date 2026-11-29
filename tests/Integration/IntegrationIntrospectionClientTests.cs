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
using Platform.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Data;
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
        await using var networkFixture=new PostgresFixture(durableCommits:scenario=="evidence"); await networkFixture.InitializeAsync();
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
        var scopeText=scenario=="evidence" ? "demo.actions.invoke" : "demo.read";
        var payload=new JsonObject { ["iss"]=issuer,["aud"]=audience,["typ"]="Bearer",["client_id"]="module-client",["exp"]=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),["scope"]=scopeText };
        var token=new JsonWebTokenHandler().CreateToken(payload.ToJsonString(),new SigningCredentials(key,SecurityAlgorithms.RsaSha256));
        var verified=await IntegrationActionTokenValidator.ValidateAsync(token,issuer,audience,[key],[SecurityAlgorithms.RsaSha256]); Assert.NotNull(verified);
        var response=new JsonObject { ["active"]=scenario!="inactive",["iss"]=issuer,["aud"]=audience,["client_id"]="module-client",["exp"]=verified.ExpiresAt.ToUnixTimeSeconds(),["scope"]=scopeText }.ToJsonString();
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
                var input=new AuthorizationGateInput(Guid.NewGuid(),Guid.NewGuid(),"demo.echo.v1",new Uri("https://demo.example.net/api/v1/actions/echo"),new string('a',64),token);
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

                await using var db=new NpgsqlConnection(networkFixture.MigrationConnectionString); await db.OpenAsync();
                await using var dbContext=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(db,p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
                await dbContext.Database.MigrateAsync(); var tenant=Guid.NewGuid(); var installation=Guid.NewGuid(); var generation=Guid.NewGuid();
                await using (var createTenant=new NpgsqlCommand("SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')",db))
                { createTenant.Parameters.AddWithValue(tenant); await createTenant.ExecuteNonQueryAsync(); }
                await using (var selectTenant=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)",db))
                { selectTenant.Parameters.AddWithValue(tenant.ToString()); await selectTenant.ExecuteNonQueryAsync(); }
                await using (var setup=new NpgsqlCommand("INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://example.test/manifest','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)",db))
                {
                    setup.Parameters.AddWithValue(tenant); setup.Parameters.AddWithValue(installation);
                    setup.Parameters.AddWithValue(Guid.NewGuid()); setup.Parameters.AddWithValue(Guid.NewGuid()); await setup.ExecuteNonQueryAsync();
                }
                await using var vault=new VaultFixture(); await vault.StartAsync();
                using var replayStore=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateReplayWriterAsync(),allowInsecureLoopback:true);
                var certificateEvidence=new IntegrationReceiverCertificateEvidence(new string('a',64),DateTimeOffset.UtcNow.AddMinutes(1));
                var snapshot=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
                    receivers=new[] { new { id=receiver,certificateSha256=certificateEvidence.CertificateSha256,status="active" } },
                    bindings=new[] { new { issuer,clientId="module-client",audience,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { scopeText },status="active" } }
                });
                Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(db,snapshot,0,Guid.NewGuid(),default));
                var revokedSnapshot=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
                    receivers=new[] { new { id=receiver,certificateSha256=certificateEvidence.CertificateSha256,status="revoked" } },
                    bindings=new[] { new { issuer,clientId="module-client",audience,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { scopeText },status="active" } }
                });
                await using var concurrent=new NpgsqlConnection(networkFixture.MigrationConnectionString); await concurrent.OpenAsync();
                var reserved=await replayStore.ReserveAuthorizationCheckWithTimeAsync(receiver,input.CheckId,default); Assert.NotNull(reserved);
                using var live=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,verified,receiver,1,clientId,secret,Guid.NewGuid(),default); Assert.NotNull(live);
                var binding=new ResolvedIntegrationReceiver(1,receiver,tenant,installation,generation,[scopeText],certificateEvidence.ExpiresAt);
                var manifestBytes=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"../../../../../tests/Contract/fixtures/wave3-publisher/manifest.json"));
                var manifest=ManifestValidator.Validate(manifestBytes,new VerifiedPublisher("com.example.demo","fixture-publisher-1",1,Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),"demo.",[new Uri("https://demo.example.net")]));
                await using (var tx=await db.BeginTransactionAsync(IsolationLevel.ReadCommitted))
                {
                    await using var durability=new NpgsqlCommand("SELECT current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",db,tx);
                    Assert.Equal(true,await durability.ExecuteScalarAsync());
                    Assert.Null(await IntegrationAuthorizationReservation.ReserveApprovedActionAsync(db,tx,binding,certificateEvidence,input,verified,reserved,live,manifest,[],Guid.NewGuid(),default));
                    Assert.Null(await IntegrationAuthorizationReservation.ReserveApprovedActionAsync(db,tx,binding,certificateEvidence,input with { ActionId="demo.other.v1" },verified,reserved,live,manifest,[scopeText],Guid.NewGuid(),default));
                    Assert.Null(await IntegrationAuthorizationReservation.ReserveApprovedActionAsync(db,tx,binding,certificateEvidence,input with { ActionEndpoint=new Uri("https://demo.example.net/api/v1/actions/echo?extra=1") },verified,reserved,live,manifest,[scopeText],Guid.NewGuid(),default));
                    Assert.Null(await IntegrationAuthorizationReservation.ReserveApprovedActionAsync(db,tx,binding with { Scopes=[] },certificateEvidence,input,verified,reserved,live,manifest,[scopeText],Guid.NewGuid(),default));
                    var reservation=await IntegrationAuthorizationReservation.ReserveApprovedActionAsync(db,tx,binding,certificateEvidence,input,verified,reserved,live,manifest,[scopeText],Guid.NewGuid(),default);
                    Assert.NotNull(reservation);
                    var revoke=IntegrationReceiverTrustStore.ReplaceAsync(concurrent,revokedSnapshot,1,Guid.NewGuid(),default);
                    Assert.NotSame(revoke,await Task.WhenAny(revoke,Task.Delay(150)));
                    await tx.CommitAsync(); Assert.Equal(2L,await revoke.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.True(live.IsFreshForCommit); Assert.True(reserved.IsFreshForCommit(DateTimeOffset.UtcNow));
                }
                var staleInput=input with { CheckId=Guid.NewGuid() };
                var staleReservation=await replayStore.ReserveAuthorizationCheckWithTimeAsync(receiver,staleInput.CheckId,default); Assert.NotNull(staleReservation);
                using var staleLive=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,staleInput,verified,receiver,1,clientId,secret,Guid.NewGuid(),default); Assert.NotNull(staleLive);
                await using (var tx=await db.BeginTransactionAsync(IsolationLevel.ReadCommitted))
                {
                    Assert.Null(await IntegrationAuthorizationReservation.ReserveWithCurrentReceiverAsync(db,tx,binding with { Revision=2 },certificateEvidence,staleInput,verified,staleReservation,staleLive,Guid.NewGuid(),default));
                    await tx.RollbackAsync();
                }
            }
            Assert.DoesNotContain(token,result.ToString());
        }
        finally { CryptographicOperations.ZeroMemory(secret); await server.StopAsync(); }
    }
}
