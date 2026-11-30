using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using Integration.Fixtures;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class VaultKv2SecretStoreTests
{
    [Fact]
    public async Task Provider_pin_identifies_the_engine_even_when_its_mount_path_is_reused()
    {
        await using var server=new VaultFixture();
        await server.StartAsync();
        using var admin=new HttpClient { BaseAddress=server.Endpoint };
        admin.DefaultRequestHeaders.Add("X-Vault-Token",server.Token);
        using var primary=new VaultKv2SecretStore(server.Endpoint,"fixture",server.Token,allowInsecureLoopback:true);
        using var other=new VaultKv2SecretStore(server.Endpoint,"temporary",server.Token,allowInsecureLoopback:true);
        async Task Mount()
        {
            using var response=await admin.PostAsJsonAsync("v1/sys/mounts/temporary",new { type="kv",options=new { version="2" } });
            Assert.Equal(HttpStatusCode.NoContent,response.StatusCode);
        }
        var primaryPin=await primary.ReadProviderPinAsync(default);
        await Mount();
        var first=await other.ReadProviderPinAsync(default);
        Assert.NotEqual(primaryPin,first);
        using (var removed=await admin.DeleteAsync("v1/sys/mounts/temporary")) Assert.Equal(HttpStatusCode.NoContent,removed.StatusCode);
        await Mount();
        Assert.NotEqual(first,await other.ReadProviderPinAsync(default));
        Assert.Equal(primaryPin,await primary.ReadProviderPinAsync(default));
    }

    [Fact]
    public async Task Issuer_secret_has_distinct_vault_binding_from_challenge_secret()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"issuer-client",new string('a',64));
        var issuerKey=RandomNumberGenerator.GetBytes(32); var challengeKey=RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,issuerKey,default));
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding with { Purpose="challenge" },challengeKey,default));
            using var issuer=await store.ReadExactAsync(binding,1,default);
            using var challenge=await store.ReadExactAsync(binding with { Purpose="challenge" },1,default);
            Assert.True(CryptographicOperations.FixedTimeEquals(issuerKey,issuer.Bytes.Span));
            Assert.True(CryptographicOperations.FixedTimeEquals(challengeKey,challenge.Bytes.Span));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ReadExactAsync(binding with { Fingerprint=new string('b',64) },1,default));
        }
        finally { CryptographicOperations.ZeroMemory(issuerKey); CryptographicOperations.ZeroMemory(challengeKey); }
    }

    [Fact]
    public async Task Credential_export_is_private_create_only_and_binding_checked()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        var directory=Path.Combine(Path.GetTempPath(),"crm-credential-export-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32); var path=Path.Combine(directory,"challenge.key");
        try
        {
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,key,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => InstallationCredentialExport.WriteAsync(store,binding with { Fingerprint=new string('b',64) },path,default));
            Assert.False(File.Exists(path));
            await InstallationCredentialExport.WriteAsync(store,binding,path,default);
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
            var bytes=await File.ReadAllBytesAsync(path);
            try { Assert.True(CryptographicOperations.FixedTimeEquals(key,bytes)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            await Assert.ThrowsAsync<IOException>(() => InstallationCredentialExport.WriteAsync(store,binding,path,default));
            var link=Path.Combine(directory,"link");
            File.CreateSymbolicLink(link,path);
            await Assert.ThrowsAsync<IOException>(() => InstallationCredentialExport.WriteAsync(store,binding,link,default));
            File.SetUnixFileMode(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupRead);
            await Assert.ThrowsAsync<ArgumentException>(() => InstallationCredentialExport.WriteAsync(store,binding,Path.Combine(directory,"unsafe.key"),default));
            Assert.False(File.Exists(Path.Combine(directory,"unsafe.key")));
        }
        finally { CryptographicOperations.ZeroMemory(key); Directory.Delete(directory,true); }
    }

    [Fact]
    public async Task Recovery_controller_blocks_only_expected_epoch_and_version_once()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync(); var epoch=Guid.NewGuid();
        await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var controller=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        using var reader=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRecoveryReaderAsync(),allowInsecureLoopback:true);
        Assert.False(await controller.BlockRecoveryBarrierAsync(Guid.NewGuid(),1,default));
        Assert.False(await controller.BlockRecoveryBarrierAsync(epoch,2,default));
        var results=await Task.WhenAll(controller.BlockRecoveryBarrierAsync(epoch,1,default),controller.BlockRecoveryBarrierAsync(epoch,1,default));
        Assert.Single(results.Where(value => value)); Assert.False(await reader.RecoveryBarrierMatchesAsync(epoch,1,default));
        Assert.False(await controller.BlockRecoveryBarrierAsync(epoch,1,default));
    }

    [Fact]
    public async Task Recovery_does_not_restore_if_barrier_changes_during_drain()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync(); var epoch=Guid.NewGuid();
        await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var controller=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        var invoked=false;
        var operation=IntegrationRecoveryController.RestoreAsync(controller,epoch,1,_ => { invoked=true; return Task.CompletedTask; },default);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await controller.RecoveryBarrierIsBlockedAsync(epoch,2,timeout.Token)) await Task.Delay(50,timeout.Token);
        await vault.SetRecoveryBarrierAsync(Guid.NewGuid(),"open");
        Assert.False(await operation); Assert.False(invoked);
    }

    [Fact]
    public async Task Cancelled_recovery_leaves_barrier_blocked_and_never_restores()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync(); var epoch=Guid.NewGuid();
        await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var controller=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        using var cancel=new CancellationTokenSource(); var invoked=false;
        var operation=IntegrationRecoveryController.RestoreAsync(controller,epoch,1,_ => { invoked=true; return Task.CompletedTask; },cancel.Token);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await controller.RecoveryBarrierIsBlockedAsync(epoch,2,timeout.Token)) await Task.Delay(50,timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.False(invoked); Assert.True(await controller.RecoveryBarrierIsBlockedAsync(epoch,2,default));
    }

    [Fact]
    public async Task Failed_restore_leaves_the_independent_barrier_blocked()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync(); var epoch=Guid.NewGuid();
        await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var controller=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => IntegrationRecoveryController.RestoreAsync(controller,epoch,1,
            _ => Task.FromException(new InvalidOperationException("fixture restore failed")),default));
        Assert.True(await controller.RecoveryBarrierIsBlockedAsync(epoch,2,default));
    }

    [Fact]
    public async Task Recovery_barrier_rejects_stale_epoch_changed_version_or_writable_token()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync(); var epoch=Guid.NewGuid();
        await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var reader=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRecoveryReaderAsync(),allowInsecureLoopback:true);
        using var writer=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRecoveryReaderAsync(canWrite:true),allowInsecureLoopback:true);
        Assert.True(await reader.RecoveryBarrierMatchesAsync(epoch,1,default));
        Assert.False(await reader.RecoveryBarrierMatchesAsync(Guid.NewGuid(),1,default));
        Assert.False(await writer.RecoveryBarrierMatchesAsync(epoch,1,default));
        await vault.SetRecoveryBarrierAsync(epoch,"blocked");
        Assert.False(await reader.RecoveryBarrierMatchesAsync(epoch,1,default));
        Assert.False(await reader.RecoveryBarrierMatchesAsync(epoch,2,default));
        await vault.SetRecoveryBarrierAsync(Guid.NewGuid(),"open");
        Assert.False(await reader.RecoveryBarrierMatchesAsync(epoch,1,default));
    }

    [Fact]
    public void Invalid_vault_configuration_fails_without_exposing_credential()
    {
        var marker=Guid.NewGuid().ToString("N");
        var error=Assert.Throws<VaultSecretException>(() => new VaultKv2SecretStore(new Uri("http://192.0.2.1/"),"fixture",marker,allowInsecureLoopback:true));
        Assert.Equal("VAULT_CONFIGURATION_INVALID",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
        Assert.DoesNotContain(marker,error.ToString());
        Assert.Throws<VaultSecretException>(() => new VaultKv2SecretStore(new Uri("https://vault.example/"),"../bad",marker));
        Assert.Throws<VaultSecretException>(() => new VaultKv2SecretStore(new Uri("https://vault.example/path"),"fixture",marker));
        Assert.Throws<VaultSecretException>(() => new VaultKv2SecretStore(new Uri("https://vault.example/"),"fixture",marker+"\n"));
    }

    [Fact]
    public async Task Stalled_create_response_is_bounded_and_reports_unknown_outcome()
    {
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        using var stop=new CancellationTokenSource();
        var server=Task.Run(async () =>
        {
            try
            {
                using var socket=await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream=socket.GetStream();
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{"u8.ToArray(),stop.Token);
                await Task.Delay(Timeout.Infinite,stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        var endpoint=new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            using var store=new VaultKv2SecretStore(endpoint,"fixture",Guid.NewGuid().ToString("N"),allowInsecureLoopback:true);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(9));
            var started=Stopwatch.StartNew();
            var error=await Assert.ThrowsAsync<VaultSecretException>(() => store.CreateAsync(binding,key,timeout.Token));
            Assert.Equal("VAULT_CREATE_UNKNOWN",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
            Assert.True(started.Elapsed<TimeSpan.FromSeconds(8));
        }
        finally { CryptographicOperations.ZeroMemory(key); stop.Cancel(); listener.Stop(); await server; }
    }

    [Fact]
    public async Task Real_vault_create_only_exact_version_and_soft_delete_fail_closed()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        var endpoint=vault.Endpoint; var token=vault.Token;
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            using var store=new VaultKv2SecretStore(endpoint,"fixture",token,allowInsecureLoopback:true);
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,key,default));
            Assert.False(await store.RetirementPolicyIsSafeAsync(binding,default));
            using (var worker=new VaultKv2SecretStore(endpoint,"fixture",await vault.CreateRetirementWorkerAsync(),allowInsecureLoopback:true))
                Assert.True(await worker.RetirementPolicyIsSafeAsync(binding,default));
            using (var unsafeWorker=new VaultKv2SecretStore(endpoint,"fixture",await vault.CreateRetirementWorkerAsync(canUndelete:true),allowInsecureLoopback:true))
                Assert.False(await unsafeWorker.RetirementPolicyIsSafeAsync(binding,default));
            Assert.Equal(VaultRetirementObservation.Present,await store.ObserveRetirementAsync(binding,1,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ObserveRetirementAsync(binding with { Fingerprint=new string('b',64) },1,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ObserveRetirementAsync(binding with { OperationId=Guid.NewGuid() },1,default));
            Assert.Equal(VaultCreateResult.Rejected,await store.CreateAsync(binding,key,default));
            using var loaded=await store.ReadExactAsync(binding,1,default);
            Assert.True(CryptographicOperations.FixedTimeEquals(key,loaded.Bytes.Span));
            var wrong=binding with { Fingerprint=new string('b',64) };
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ReadExactAsync(wrong,1,default));
            var uncertainBinding=binding with { OperationId=Guid.NewGuid(),GenerationId=Guid.NewGuid() };
            await using (var proxy=new DropVaultResponseProxy(endpoint.Port))
            using (var uncertainStore=new VaultKv2SecretStore(proxy.Endpoint,"fixture",token,allowInsecureLoopback:true))
            {
                var error=await Assert.ThrowsAsync<VaultSecretException>(() => uncertainStore.CreateAsync(uncertainBinding,key,default));
                Assert.Equal("VAULT_CREATE_UNKNOWN",error.Reason);
                Assert.True(await proxy.ResponseObserved.WaitAsync(TimeSpan.FromSeconds(10)));
                using var recovered=await store.ReadExactAsync(uncertainBinding,1,default);
                Assert.True(CryptographicOperations.FixedTimeEquals(key,recovered.Bytes.Span));
                Assert.Equal(VaultCreateResult.Rejected,await store.CreateAsync(uncertainBinding,key,default));
            }
            Assert.Equal(HttpStatusCode.NoContent,await vault.SoftDeleteAsync(binding.OperationId,binding.GenerationId));
            Assert.Equal(VaultCreateResult.Rejected,await store.CreateAsync(binding,key,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ReadExactAsync(binding,1,default));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [Fact]
    public async Task Retire_exact_challenge_version_checks_binding_and_never_assumes_absence()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,key,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.RetireExactAsync(binding with { Fingerprint=new string('b',64) },1,default));
            using (var stillPresent=await store.ReadExactAsync(binding,1,default)) Assert.Equal(32,stillPresent.Bytes.Length);
            await store.RetireExactAsync(binding,1,default);
            VaultRetirementObservation? retired=null;
            for (var attempt=0;attempt<25 && retired is null;attempt++)
            {
                try { retired=await store.ObserveRetirementAsync(binding,1,default); }
                catch (VaultSecretException error) when (error.Reason=="VAULT_RETIRE_UNKNOWN") { await Task.Delay(100); }
            }
            Assert.Equal(VaultRetirementObservation.Retired,retired);
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ReadExactAsync(binding,1,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.RetireExactAsync(binding,1,default));
            Assert.Equal(VaultCreateResult.Rejected,await store.CreateAsync(binding,key,default));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [Fact]
    public async Task Retire_lost_response_is_reported_as_unknown()
    {
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32);
        var server=Task.Run(async () =>
        {
            using (var first=await listener.AcceptTcpClientAsync(stop.Token))
            await using (var stream=first.GetStream())
            {
                var request=new byte[4096]; await stream.ReadAsync(request,stop.Token);
                var body=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { data=new { metadata=new { version=1,destroyed=false,deletion_time="" },data=new { operationId=binding.OperationId.ToString("D"),generationId=binding.GenerationId.ToString("D"),purpose=binding.Purpose,fingerprint=binding.Fingerprint,key=Convert.ToBase64String(key) } } });
                try
                {
                    var header=System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header,stop.Token); await stream.WriteAsync(body,stop.Token);
                }
                finally { CryptographicOperations.ZeroMemory(body); }
            }
            using var second=await listener.AcceptTcpClientAsync(stop.Token);
            await using var dropped=second.GetStream();
            var bytes=new byte[4096]; await dropped.ReadAsync(bytes,stop.Token);
        });
        try
        {
            var endpoint=new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            using var store=new VaultKv2SecretStore(endpoint,"fixture",Guid.NewGuid().ToString("N"),allowInsecureLoopback:true);
            var error=await Assert.ThrowsAsync<VaultSecretException>(() => store.RetireExactAsync(binding,1,stop.Token));
            Assert.Equal("VAULT_RETIRE_UNKNOWN",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
            await server;
        }
        finally { CryptographicOperations.ZeroMemory(key); stop.Cancel(); listener.Stop(); }
    }

    internal sealed class DropVaultResponseProxy : IAsyncDisposable
    {
        private readonly TcpListener listener=new(IPAddress.Loopback,0);
        private readonly CancellationTokenSource stop=new();
        internal Uri Endpoint { get; }
        internal Task<bool> ResponseObserved { get; }
        internal DropVaultResponseProxy(int targetPort)
        {
            listener.Start(); Endpoint=new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            ResponseObserved=RunAsync(targetPort,stop.Token);
        }
        private async Task<bool> RunAsync(int targetPort,CancellationToken ct)
        {
            using var incoming=await listener.AcceptTcpClientAsync(ct);
            using var upstream=new TcpClient(); await upstream.ConnectAsync(IPAddress.Loopback,targetPort,ct);
            await using var clientStream=incoming.GetStream(); await using var serverStream=upstream.GetStream();
            using var forwarding=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pump=PumpAsync(clientStream,serverStream,forwarding.Token);
            var response=new byte[8192]; var count=0;
            try
            {
                while (count<response.Length)
                {
                    var read=await serverStream.ReadAsync(response.AsMemory(count),ct);
                    if (read==0) return false;
                    count+=read;
                    if (response.AsSpan(0,count).IndexOf("\r\n\r\n"u8)>=0)
                        return response.AsSpan(0,count).StartsWith("HTTP/1.1 200"u8);
                }
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(response); forwarding.Cancel();
                try { await pump; } catch (OperationCanceledException) { } catch (IOException) { }
            }
        }
        private static async Task PumpAsync(Stream source,Stream destination,CancellationToken ct)
        {
            var bytes=new byte[4096];
            try { int count; while ((count=await source.ReadAsync(bytes,ct))!=0) await destination.WriteAsync(bytes.AsMemory(0,count),ct); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel(); listener.Stop();
            try { await ResponseObserved; } catch (OperationCanceledException) { } catch (SocketException) { }
            stop.Dispose();
        }
    }
}
