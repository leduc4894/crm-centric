using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class VaultKv2SecretStoreTests
{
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
        const string image="hashicorp/vault@sha256:dfa48c2fa2b0099ccb47681ec5c4804bf5aec9d6879ecfee07ad4b92a5427ad6";
        var config=Encoding.UTF8.GetBytes("storage \"inmem\" {}\nlistener \"tcp\" {\n address = \"0.0.0.0:8200\"\n tls_disable = true\n}\ndisable_mlock = true\n");
        var builder=new ContainerBuilder(image).WithPortBinding(8200,true).WithResourceMapping(config,"/vault/config/test.hcl")
            .WithCommand("server").WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8200));
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner) builder=builder.WithLabel("io.crm-centric.ci-owner",owner);
        await using var container=builder.Build(); await container.StartAsync();
        var endpoint=new Uri($"http://127.0.0.1:{container.GetMappedPublicPort(8200)}/");
        using var admin=new HttpClient(new SocketsHttpHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=endpoint };
        using var readyTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            try { using var health=await admin.GetAsync("v1/sys/health",readyTimeout.Token); break; }
            catch (HttpRequestException) when (!readyTimeout.IsCancellationRequested) { await Task.Delay(100,readyTimeout.Token); }
        }
        using var initialize=await admin.PostAsJsonAsync("v1/sys/init",new { secret_shares=1,secret_threshold=1 });
        Assert.Equal(HttpStatusCode.OK,initialize.StatusCode);
        using var initialized=JsonDocument.Parse(await initialize.Content.ReadAsByteArrayAsync());
        var unseal=initialized.RootElement.GetProperty("keys_base64")[0].GetString()!;
        var token=initialized.RootElement.GetProperty("root_token").GetString()!;
        using var unlocked=await admin.PostAsJsonAsync("v1/sys/unseal",new { key=unseal }); Assert.Equal(HttpStatusCode.OK,unlocked.StatusCode);
        admin.DefaultRequestHeaders.TryAddWithoutValidation("X-Vault-Token",token);
        using var mount=await admin.PostAsJsonAsync("v1/sys/mounts/fixture",new { type="kv",options=new { version="2" } });
        Assert.Equal(HttpStatusCode.NoContent,mount.StatusCode);
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            using var store=new VaultKv2SecretStore(endpoint,"fixture",token,allowInsecureLoopback:true);
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,key,default));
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
            using var deletion=await admin.PostAsJsonAsync($"v1/fixture/delete/{binding.OperationId:N}/{binding.GenerationId:N}/challenge",new { versions=new[] { 1 } });
            Assert.Equal(HttpStatusCode.NoContent,deletion.StatusCode);
            Assert.Equal(VaultCreateResult.Rejected,await store.CreateAsync(binding,key,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => store.ReadExactAsync(binding,1,default));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private sealed class DropVaultResponseProxy : IAsyncDisposable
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
