using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Integration.Fixtures;

// Local, non-dev Vault; initialization credentials never enter container logs.
internal sealed class VaultFixture : IAsyncDisposable
{
    private IContainer? container;
    private HttpClient? admin;
    private string unsealKey="";
    internal Uri Endpoint { get; private set; }=null!;
    internal Guid ClusterId { get; private set; }
    internal string Token { get; private set; }="";
    internal async Task StartAsync(bool raft=false)
    {
        const string image="hashicorp/vault@sha256:dfa48c2fa2b0099ccb47681ec5c4804bf5aec9d6879ecfee07ad4b92a5427ad6";
        var storage=raft
            ? "storage \"raft\" { path=\"/vault/file\"\n node_id=\"fixture-node\" }\napi_addr=\"http://127.0.0.1:8200\"\ncluster_addr=\"https://127.0.0.1:8201\""
            : "storage \"inmem\" {}";
        var config=Encoding.UTF8.GetBytes(storage+"\nlistener \"tcp\" {\n address = \"0.0.0.0:8200\"\n tls_disable = true\n}\ndisable_mlock = true\n");
        var builder=new ContainerBuilder(image).WithPortBinding(8200,true).WithResourceMapping(config,"/vault/config/test.hcl")
            .WithCommand("server").WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8200));
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner) builder=builder.WithLabel("io.crm-centric.ci-owner",owner);
        container=builder.Build(); await container.StartAsync();
        Endpoint=new Uri($"http://127.0.0.1:{container.GetMappedPublicPort(8200)}/");
        admin=new HttpClient(new SocketsHttpHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=Endpoint };
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            try { using var health=await admin.GetAsync("v1/sys/health",timeout.Token); break; }
            catch (HttpRequestException) when (!timeout.IsCancellationRequested) { await Task.Delay(100,timeout.Token); }
        }
        using var initialize=await admin.PostAsJsonAsync("v1/sys/init",new { secret_shares=1,secret_threshold=1 });
        if (initialize.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_INIT_FAILED");
        using var initialized=JsonDocument.Parse(await initialize.Content.ReadAsByteArrayAsync());
        unsealKey=initialized.RootElement.GetProperty("keys_base64")[0].GetString()!;
        Token=initialized.RootElement.GetProperty("root_token").GetString()!;
        using var unlocked=await admin.PostAsJsonAsync("v1/sys/unseal",new { key=unsealKey });
        if (unlocked.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_UNSEAL_FAILED");
        admin.DefaultRequestHeaders.TryAddWithoutValidation("X-Vault-Token",Token);
        if (raft)
        {
            using var ready=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                using var health=await admin.GetAsync("v1/sys/health",ready.Token);
                if (health.StatusCode==HttpStatusCode.OK)
                {
                    using var state=JsonDocument.Parse(await health.Content.ReadAsByteArrayAsync(ready.Token));
                    ClusterId=Guid.Parse(state.RootElement.GetProperty("cluster_id").GetString()!);
                    break;
                }
                await Task.Delay(100,ready.Token);
            }
        }
        using var mount=await admin.PostAsJsonAsync("v1/sys/mounts/fixture",new { type="kv",options=new { version="2" } });
        if (mount.StatusCode!=HttpStatusCode.NoContent) throw new InvalidOperationException("VAULT_FIXTURE_MOUNT_FAILED");
    }
    internal async Task<HttpStatusCode> ReplayMetadataStatusAsync(Guid receiver,Guid check)
    {
        using var response=await admin!.GetAsync($"v1/fixture/metadata/authorization-replay/{receiver:N}/{check:N}");
        return response.StatusCode;
    }

    internal async Task<byte[]> RaftSnapshotAsync()
    {
        using var response=await admin!.GetAsync("v1/sys/storage/raft/snapshot");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("VAULT_FIXTURE_SNAPSHOT_FAILED");
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal async Task RestoreRaftSnapshotAsync(byte[] snapshot,Guid receiver,Guid missing)
    {
        using var payload=new ByteArrayContent(snapshot);
        using var response=await admin!.PostAsync("v1/sys/storage/raft/snapshot",payload);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("VAULT_FIXTURE_RESTORE_FAILED");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            using var read=await admin.GetAsync($"v1/fixture/metadata/authorization-replay/{receiver:N}/{missing:N}",timeout.Token);
            if (read.StatusCode==HttpStatusCode.NotFound) return;
            await Task.Delay(100,timeout.Token);
        }
    }

    internal async Task SetSealedAsync(bool sealedState)
    {
        using var response=sealedState
            ? await admin!.PutAsync("v1/sys/seal",null)
            : await admin!.PutAsJsonAsync("v1/sys/unseal",new { key=unsealKey });
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("VAULT_FIXTURE_SEAL_TRANSITION_FAILED");
    }
    internal async Task<HttpStatusCode> SoftDeleteAsync(Guid operation,Guid generation)
    {
        using var response=await admin!.PostAsJsonAsync($"v1/fixture/delete/{operation:N}/{generation:N}/challenge",new { versions=new[] { 1 } });
        return response.StatusCode;
    }
    internal async Task<string> CreateReplayWriterAsync(bool canDeleteMetadata=false)
    {
        var name=canDeleteMetadata ? "replay-writer-unsafe" : "replay-writer";
        using var policy=await admin!.PutAsJsonAsync("v1/sys/policies/acl/"+name,new { policy="path \"fixture/data/authorization-replay/*\" { capabilities = [\"create\", \"update\"] }\npath \"sys/capabilities-self\" { capabilities = [\"update\"] }"+(canDeleteMetadata ? "\npath \"fixture/metadata/authorization-replay/*\" { capabilities = [\"delete\"] }" : "") });
        if (policy.StatusCode!=HttpStatusCode.NoContent) throw new InvalidOperationException("VAULT_FIXTURE_POLICY_FAILED");
        using var create=await admin.PostAsJsonAsync("v1/auth/token/create",new { policies=new[] { name },no_default_policy=true });
        if (create.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_TOKEN_FAILED");
        using var json=JsonDocument.Parse(await create.Content.ReadAsByteArrayAsync());
        return json.RootElement.GetProperty("auth").GetProperty("client_token").GetString()!;
    }
    internal async Task<string> CreateChallengeReaderAsync(Guid operation,Guid generation)
    {
        var name="challenge-reader-"+operation.ToString("N");
        var rules=$"path \"fixture/data/{operation:N}/{generation:N}/challenge\" {{ capabilities = [\"read\"] }}\npath \"sys/capabilities-self\" {{ capabilities = [\"update\"] }}";
        using var policy=await admin!.PutAsJsonAsync("v1/sys/policies/acl/"+name,new { policy=rules });
        if (policy.StatusCode!=HttpStatusCode.NoContent) throw new InvalidOperationException("VAULT_FIXTURE_POLICY_FAILED");
        using var create=await admin.PostAsJsonAsync("v1/auth/token/create",new { policies=new[] { name },no_default_policy=true });
        if (create.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_TOKEN_FAILED");
        using var json=JsonDocument.Parse(await create.Content.ReadAsByteArrayAsync());
        return json.RootElement.GetProperty("auth").GetProperty("client_token").GetString()!;
    }

    internal async Task<string> CreateRetirementWorkerAsync(bool canUndelete=false)
    {
        const string rules="path \"fixture/data/*\" { capabilities = [\"read\"] }\npath \"fixture/metadata/*\" { capabilities = [\"read\"] }\npath \"fixture/delete/*\" { capabilities = [\"update\"] }\npath \"sys/capabilities-self\" { capabilities = [\"update\"] }";
        var name=canUndelete ? "retirement-worker-unsafe" : "retirement-worker";
        using var policy=await admin!.PutAsJsonAsync("v1/sys/policies/acl/"+name,new { policy=rules+(canUndelete ? "\npath \"fixture/undelete/*\" { capabilities = [\"update\"] }" : "") });
        if (policy.StatusCode!=HttpStatusCode.NoContent) throw new InvalidOperationException("VAULT_FIXTURE_POLICY_FAILED");
        using var create=await admin.PostAsJsonAsync("v1/auth/token/create",new { policies=new[] { name },no_default_policy=true });
        if (create.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_TOKEN_FAILED");
        using var json=JsonDocument.Parse(await create.Content.ReadAsByteArrayAsync());
        return json.RootElement.GetProperty("auth").GetProperty("client_token").GetString()!;
    }
    internal async Task SetRecoveryBarrierAsync(Guid epoch,string state)
    {
        using var response=await admin!.PostAsJsonAsync("v1/fixture/data/authorization-recovery/current",new { data=new { epoch=epoch.ToString("D"),state } });
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("VAULT_FIXTURE_BARRIER_FAILED");
    }
    internal async Task<string> CreateRecoveryReaderAsync(bool canWrite=false)
    {
        var name=canWrite ? "recovery-reader-unsafe" : "recovery-reader";
        var rules="path \"fixture/data/authorization-recovery/current\" { capabilities = [\"read\""+(canWrite ? ", \"update\"" : "")+"] }\npath \"sys/capabilities-self\" { capabilities = [\"update\"] }";
        using var policy=await admin!.PutAsJsonAsync("v1/sys/policies/acl/"+name,new { policy=rules });
        if (policy.StatusCode!=HttpStatusCode.NoContent) throw new InvalidOperationException("VAULT_FIXTURE_POLICY_FAILED");
        using var create=await admin.PostAsJsonAsync("v1/auth/token/create",new { policies=new[] { name },no_default_policy=true });
        if (create.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_TOKEN_FAILED");
        using var json=JsonDocument.Parse(await create.Content.ReadAsByteArrayAsync());
        return json.RootElement.GetProperty("auth").GetProperty("client_token").GetString()!;
    }
    internal async Task<string> CreateGateVaultIdentityAsync()
    {
        const string rules="path \"fixture/data/authorization-replay/*\" { capabilities = [\"create\", \"update\"] }\npath \"fixture/data/authorization-recovery/current\" { capabilities = [\"read\"] }\npath \"sys/capabilities-self\" { capabilities = [\"update\"] }";
        using var policy=await admin!.PutAsJsonAsync("v1/sys/policies/acl/gate-identity",new { policy=rules });
        if (policy.StatusCode!=HttpStatusCode.NoContent) throw new InvalidOperationException("VAULT_FIXTURE_POLICY_FAILED");
        using var create=await admin.PostAsJsonAsync("v1/auth/token/create",new { policies=new[] { "gate-identity" },no_default_policy=true });
        if (create.StatusCode!=HttpStatusCode.OK) throw new InvalidOperationException("VAULT_FIXTURE_TOKEN_FAILED");
        using var json=JsonDocument.Parse(await create.Content.ReadAsByteArrayAsync());
        return json.RootElement.GetProperty("auth").GetProperty("client_token").GetString()!;
    }
    internal async Task<HttpStatusCode> DeleteReplayMetadataAsync(string token,Guid receiver,Guid check)
    {
        using var http=new HttpClient(new SocketsHttpHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=Endpoint };
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-Vault-Token",token);
        using var response=await http.DeleteAsync($"v1/fixture/metadata/authorization-replay/{receiver:N}/{check:N}");
        return response.StatusCode;
    }
    public async ValueTask DisposeAsync()
    {
        admin?.Dispose(); Token=""; unsealKey="";
        if (container is not null) await container.DisposeAsync();
    }
    public override string ToString() => nameof(VaultFixture);
}
