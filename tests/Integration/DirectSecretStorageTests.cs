using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Net.Http.Json;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectSecretStorageTests : DirectSecretIntegrationFixture
{
    private sealed class HoldAfterCommittedWrite(IDirectOperationSecretStore inner) : IDirectOperationSecretStore
    {
        private readonly TaskCompletionSource written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Written => written.Task;
        public void Release() => release.TrySetResult();
        public Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct) => inner.ReadAsync(operation, ct);
        public async Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct)
        {
            var result = await inner.CreateAsync(operation, value, ct);
            if (result.Status == SecretStatus.Success)
            {
                written.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return result;
        }
    }

    [Fact]
    public async Task OperatorRestoreLockWaitsForCommittedBaoWriteUntilLeaseReleased()
    {
        var (connection, identity) = await DirectSetupAsync();
        using (identity)
        {
            await using var worker = await CreateWorkerAsync();
            var store = new OpenBaoDirectSecretStore(identity, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            var held = new HoldAfterCommittedWrite(store);
            var directory = Directory.CreateDirectory(Path.Combine("/dev/shm", "direct-post-write-" + Guid.NewGuid().ToString("N")));
            async Task Root(string command, params string[] args) => await ContainerImages.Docker(["run", "--rm", "--network", "none", "--user", "0:0", "--mount", $"type=bind,source={directory.FullName},target=/fence", "--entrypoint", "/bin/sh", ContainerImages.Pins["POSTGRES_IMAGE"], "-c", command, "sh", .. args]);
            await Root("chown 0:0 /fence && chmod 755 /fence && touch /fence/lock && chmod 644 /fence/lock");
            using var fence = new DirectRestoreFence(directory.FullName);
            await Root("printf 'crm-direct-restore-v1\\n%s\\n%s\\n' \"$1\" \"$2\" > /fence/grant && chmod 644 /fence/grant", fence.Challenge, new string('a', 64));
            var snapshot = await bao.SnapshotAsync();
            async Task Pg(params string[] args)
            {
                var result = await ContainerImages.Docker(false, ["exec", "-u", "postgres", postgres.Container.Id, .. args]);
                Assert.Equal(0, result.ExitCode);
            }
            await Pg("sh", "-c", "umask 077 && exec pg_dump -Fc -f /dev/shm/direct-post-write.dump \"$1\"", "pg_dump", postgres.DatabaseName);
            try
            {
                var provisioner = new DirectCredentialProvisioner(database, worker, (_,_,_) => held, key);
                var save = Task.Run(async () =>
                {
                    using var lease = fence.TryAcquire();
                    Assert.NotNull(lease);
                    return await provisioner.SaveAsync("issuer", "subject", tenant, connection, "inbound-hmac", Guid.NewGuid(), 1, value, default);
                });
                try
                {
                    await held.Written.WaitAsync(TimeSpan.FromSeconds(30));
                    var exclusive = ContainerImages.Docker("run", "--rm", "--network", "none", "--user", "0:0", "--mount", $"type=bind,source={directory.FullName},target=/fence", "--entrypoint", "/usr/bin/flock", ContainerImages.Pins["POSTGRES_IMAGE"], "-x", "/fence/lock", "/bin/sh", "-c", "touch /fence/held; while [ ! -e /fence/release ]; do sleep 1; done");
                    try
                    {
                        await Task.Delay(1500);
                        Assert.False(File.Exists(Path.Combine(directory.FullName, "held")));
                        held.Release();
                        Assert.Equal("published", (await save.WaitAsync(TimeSpan.FromSeconds(30))).State);
                        var deadline = DateTime.UtcNow.AddSeconds(20);
                        while (!File.Exists(Path.Combine(directory.FullName, "held")) && DateTime.UtcNow < deadline) await Task.Delay(100);
                        Assert.True(File.Exists(Path.Combine(directory.FullName, "held")));
                        await Root("rm -f /fence/grant");
                        Assert.Null(fence.TryAcquire());
                        await using var restoredBao = await bao.RestoreToIsolatedTargetAsync(snapshot);
                        await restoredBao.UnsealAsync();
                        await Pg("createdb", "direct_post_write");
                        await Pg("pg_restore", "--exit-on-error", "-d", "direct_post_write", "/dev/shm/direct-post-write.dump");
                        var recovered = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = "direct_post_write" };
                        await using var restored = new NpgsqlConnection(recovered.ConnectionString);
                        await restored.OpenAsync();
                        var script = await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/openbao/quarantine-restored-direct-credentials.sql"));
                        await using (var quarantine = new NpgsqlCommand(script, restored)) await quarantine.ExecuteNonQueryAsync();
                        await using var check = new NpgsqlCommand("SELECT count(*) FROM integration.direct_credential_bindings WHERE status='active'", restored);
                        Assert.Equal(0L, await check.ExecuteScalarAsync());
                    }
                    finally { held.Release(); await Root("touch /fence/release"); await exclusive.WaitAsync(TimeSpan.FromSeconds(30)); }
                }
                finally { held.Release(); }
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(snapshot);
                await Root("rm -f /fence/grant /fence/lock /fence/held /fence/release && chown \"$1:$2\" /fence", ContainerImages.RuntimeUid, ContainerImages.RuntimeGid);
                directory.Delete();
            }
        }
    }
    [Fact]
    public async Task ProvisionerUsesSeparateCreateOnlyAndReadOnlyBaoIdentities()
    {
        var (connection, writer) = await DirectSetupAsync();
        using (writer)
        using (var admin = bao.CreateOperatorClient())
        {
            var path = $"secret/data/direct/{tenant:D}/{connection:D}/*";
            using (var p = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-writer", new { policy = $"path \"{path}\" {{ capabilities = [\"create\"] }}" })) p.EnsureSuccessStatusCode();
            using (var p = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-reader", new { policy = $"path \"{path}\" {{ capabilities = [\"read\"] }}" })) p.EnsureSuccessStatusCode();
            using (var r = await admin.PostAsJsonAsync("v1/auth/approle/role/direct-reader", new { token_policies="direct-reader", token_ttl=900, token_max_ttl=3600, secret_id_num_uses=1, secret_id_ttl=300 })) r.EnsureSuccessStatusCode();
            var role = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/direct-reader/role-id");
            using var wrap = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/direct-reader/secret-id");
            wrap.Headers.Add("X-Vault-Wrap-TTL", "5m");
            using var response = await admin.SendAsync(wrap); response.EnsureSuccessStatusCode();
            var wrapped = await response.Content.ReadFromJsonAsync<JsonElement>();
            using var reader = new OpenBaoIdentity(bao.Address, bao.Authority, "direct-reader", role.GetProperty("data").GetProperty("role_id").GetString()!, wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
            var store = new OpenBaoDirectSecretStore(reader, writer, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            var service = new DirectCredentialProvisioner(database, worker, (_,_,_) => store, key);
            var result = await service.SaveAsync("issuer", "subject", tenant, connection, "inbound-hmac", Guid.NewGuid(), 1, value, default);
            Assert.Equal("published", result.State);
            var writerOnly = new OpenBaoDirectSecretStore(writer, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            var readerOnly = new OpenBaoDirectSecretStore(reader, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            Assert.Equal(SecretStatus.Denied, (await writerOnly.ReadAsync(result.OperationId!.Value, default)).Status);
            Assert.Equal(SecretStatus.Denied, (await readerOnly.CreateAsync(Guid.NewGuid(), value, default)).Status);
        }
    }
    [Fact]
    public async Task Direct_event_resolver_reads_inbound_key_from_openbao()
    {
        var (connection, identity) = await DirectSetupAsync();
        using (identity)
        {
            var operation = Guid.NewGuid();
            var store = new OpenBaoDirectSecretStore(identity, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            Assert.Equal(SecretStatus.Success, (await store.CreateAsync(operation, value, default)).Status);
            await Sql("UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2", tenant, connection);
            await Sql("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'issuer','subject','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')", tenant, connection, operation);
            await Sql("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'key-test','active')", tenant, connection, operation);
            var resolver = new DirectEventPostgresBindingResolver(database, (t,c) => new OpenBaoDirectSecretStore(identity,t,c,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance));
            var result = await resolver.ResolveAsync(connection, "key-test", default);
            Assert.Equal(DirectBindingStatus.Found, result.Status); Assert.Equal(tenant, result.TenantId);
            Assert.Equal(value, result.Key);
            // A privileged KV overwrite must not silently replace an active HMAC key.
            using (var admin=bao.CreateOperatorClient())
            using (var overwrite=await admin.PostAsJsonAsync($"v1/secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{operation:D}",
                new { data=new { operation_id=operation, value=Convert.ToBase64String(Enumerable.Repeat((byte)42,32).ToArray()) }, options=new { cas=1 } }))
                overwrite.EnsureSuccessStatusCode();
            var overwritten=await resolver.ResolveAsync(connection,"key-test",default);
            Assert.Equal(DirectBindingStatus.Unavailable,overwritten.Status);Assert.Null(overwritten.Key);
            await bao.DisposeAsync();
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Connection-Id"] = [connection.ToString("D")], ["X-Webhook-Key-Id"] = ["key-test"],
                ["X-Event-Timestamp"] = ["1700000000"], ["X-Event-Id"] = ["evt-1"],
                ["X-Event-Schema-Version"] = ["1"], ["X-Event-Signature"] = ["v1=" + new string('0', 64)]
            };
            var request = new DirectRequest("POST", "/api/v1/integrations/direct-events", "application/cloudevents+json", null, headers, "{}"u8.ToArray(), 1700000000);
            var failure = await new DirectEventVerifier(resolver, new DirectEventRateLimiter(1, TimeSpan.FromMinutes(1))).VerifyAsync(request, default);
            Assert.Equal(503, failure.StatusCode); Assert.Equal("INGEST_UNAVAILABLE", failure.Reason);
            Assert.NotEqual(Guid.Empty, failure.CorrelationId); Assert.Null(failure.Body);
        }
    }

    private sealed class LoseFirstWriteReply(IDirectOperationSecretStore inner) : IDirectOperationSecretStore
    {
        private bool lost;
        public Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct) => inner.ReadAsync(operation,ct);
        public async Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct)
        {
            var result=await inner.CreateAsync(operation,value,ct);
            if (!lost) { lost=true; throw new HttpRequestException("Storage reply lost"); }
            return result;
        }
    }


    private async Task<(Guid Connection, OpenBaoIdentity Identity)> DirectSetupAsync()
    {
        var connection = (Guid)(await Sql("SELECT platform.create_direct_connection($1,'Trading','https://example.test','issuer','subject','test')", tenant))!;
        using var admin = bao.CreateOperatorClient();
        using (var policy = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-writer", new { policy =
            $"path \"secret/data/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"read\",\"create\"] }}" })) policy.EnsureSuccessStatusCode();
        using (var role = await admin.PostAsJsonAsync("v1/auth/approle/role/direct-writer", new { token_policies="direct-writer",token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300 })) role.EnsureSuccessStatusCode();
        var roleId = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/direct-writer/role-id");
        using var wrap = new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/direct-writer/secret-id");
        wrap.Headers.Add("X-Vault-Wrap-TTL","5m");
        using var response = await admin.SendAsync(wrap); response.EnsureSuccessStatusCode();
        var wrapped=await response.Content.ReadFromJsonAsync<JsonElement>();
        return (connection,new OpenBaoIdentity(bao.Address,bao.Authority,"direct-writer",roleId.GetProperty("data").GetProperty("role_id").GetString()!,wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!));
    }

    private async Task<NpgsqlDataSource> CreateWorkerAsync(int maxPoolSize=100, int timeout=15, Action<string>? capture=null)
    {
        var login = "direct_worker_"+Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using var adminDb=new NpgsqlConnection(postgres.AdminConnectionString); await adminDb.OpenAsync();
        await using (var cmd=new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO {PostgresFixture.Quote(login)}", adminDb)) await cmd.ExecuteNonQueryAsync();
        await using (var owner=new NpgsqlConnection(postgres.MigrationConnectionString))
        { await owner.OpenAsync(); await Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ApplyAsync(owner,login,postgres.ApplicationRole,default); }
        var connectionString=new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString){Username=login,Password=password,MaxPoolSize=maxPoolSize,Timeout=timeout}.ConnectionString;
        capture?.Invoke(connectionString);
        return NpgsqlDataSource.Create(connectionString);
    }

    [Fact]
    public async Task IdenticalRetryPublishesOnceWithNoSecretInDatabase()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var direct = new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service = new DirectCredentialProvisioner(database,worker,(_,_,_)=>direct,key);
            var request=Guid.NewGuid();
            var result=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("published",result.State);
            var replay=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal(result.OperationId,replay.OperationId); Assert.Equal("published",replay.State);
            using var operatorClient=bao.CreateOperatorClient();
            var stored=await operatorClient.GetFromJsonAsync<JsonElement>($"v1/secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{result.OperationId!.Value:D}");
            Assert.Equal(1,stored.GetProperty("data").GetProperty("metadata").GetProperty("version").GetInt32());
            Assert.Equal(value,stored.GetProperty("data").GetProperty("data").GetProperty("value").GetBytesFromBase64());
            await using var admin=new NpgsqlConnection(postgres.MigrationConnectionString);await admin.OpenAsync();
            await using var tx=await admin.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",admin,tx)){set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var query=new NpgsqlCommand("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",admin,tx);
            query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(connection);Assert.Equal(1L,await query.ExecuteScalarAsync());
        }
    }
    [Fact]
    public async Task ChangedConnectionDuringStorageWriteCannotPublishOrBlockFutureReservation()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var direct=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>
            {
                Sql("UPDATE integration.direct_connections SET version=2 WHERE tenant_id=$1 AND id=$2",tenant,connection).GetAwaiter().GetResult();
                return direct;
            },key);
            var result=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("failed",result.State); Assert.Equal("DIRECT_CREDENTIAL_STALE",result.Reason);
            await using var c=new NpgsqlConnection(postgres.MigrationConnectionString);await c.OpenAsync();
            await using var tx=await c.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var q=new NpgsqlCommand("SELECT state,(SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND id=$3",c,tx);
            q.Parameters.AddWithValue(tenant);q.Parameters.AddWithValue(connection);q.Parameters.AddWithValue(result.OperationId!.Value);
            await using var row=await q.ExecuteReaderAsync();Assert.True(await row.ReadAsync());Assert.Equal("failed",row.GetString(0));Assert.Equal(0L,row.GetInt64(1));
        }
    }

    [Fact]
    public async Task UnauthorizedCallerNeverReachesSecretProviderAndDifferentPayloadConflicts()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var direct=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();var called=0;
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>{called++;return direct;},key);
            var denied=await service.SaveAsync("issuer","wrong-subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("failed",denied.State);Assert.Equal(0,called);
            var request=Guid.NewGuid();
            var first=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("published",first.State);
            var changed=System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var conflict=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,changed,default);
            Assert.Equal("conflict",conflict.State);Assert.Null(conflict.OperationId);Assert.Equal(1,called);
        }
    }

    [Fact]
    public async Task SealedStorePersistsRetryRequiredWithoutPublishing()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var direct=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>direct,key);
            await bao.SealAsync();
            var result=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",result.State); Assert.NotNull(result.OperationId);
            await using var c=new NpgsqlConnection(postgres.MigrationConnectionString);await c.OpenAsync();
            await using var tx=await c.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var q=new NpgsqlCommand("SELECT state,reason_token,status_correlation,(SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND id=$3",c,tx);
            q.Parameters.AddWithValue(tenant);q.Parameters.AddWithValue(connection);q.Parameters.AddWithValue(result.OperationId!.Value);
            await using var row=await q.ExecuteReaderAsync(); Assert.True(await row.ReadAsync());Assert.Equal("retry_required",row.GetString(0));Assert.False(row.IsDBNull(1));Assert.False(row.IsDBNull(2));Assert.Equal(0L,row.GetInt64(3));
        }
    }

    [Fact]
    public async Task ApplicationRoleMustNotReceiveTrustedPublisherFunction()
    {
        await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString);await owner.OpenAsync();
        await using(var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text) TO {PostgresFixture.Quote(postgres.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Platform.Infrastructure.Persistence.DatabaseRoleGrants.ValidateAsync(owner,postgres.ApplicationRole,default,true));
    }


    [Fact]
    public async Task LostStorageReplyIsRecoveredWithoutWritingASecondVersion()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var direct=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();var loss=new LoseFirstWriteReply(direct);
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>loss,key);
            var request=Guid.NewGuid();
            var first=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("retry_required",first.State);Assert.NotNull(first.OperationId);
            var recovered=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("published",recovered.State);Assert.Equal(first.OperationId,recovered.OperationId);
            using var op=bao.CreateOperatorClient();
            var stored=await op.GetFromJsonAsync<JsonElement>($"v1/secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{first.OperationId!.Value:D}");
            Assert.Equal(1,stored.GetProperty("data").GetProperty("metadata").GetProperty("version").GetInt32());
        }
    }

    private sealed class RevokeAfterWrite(IDirectOperationSecretStore inner, Func<Task> revoke) : IDirectOperationSecretStore
    {
        public Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct) => inner.ReadAsync(operation, ct);
        public async Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct)
        {
            var result = await inner.CreateAsync(operation, value, ct);
            await revoke();
            return result;
        }
    }

    [Fact]
    public async Task RevocationAfterWriteFailsOperationAndNeverPublishes()
    {
        var (connection, identity) = await DirectSetupAsync(); using (identity)
        {
            var direct = new OpenBaoDirectSecretStore(identity, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            var revoked = new RevokeAfterWrite(direct, () => Sql("UPDATE platform.memberships SET role='agent' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant));
            var service = new DirectCredentialProvisioner(database, worker, (_, _, _) => revoked, key);
            var result = await service.SaveAsync("issuer", "subject", tenant, connection, "inbound-hmac", Guid.NewGuid(), 1, value, default);
            Assert.Equal("failed", result.State);
            Assert.Equal("DIRECT_CREDENTIAL_AUTH_REVOKED", result.Reason);
            Assert.NotNull(result.OperationId);
            await using var c = new NpgsqlConnection(postgres.MigrationConnectionString); await c.OpenAsync();
            await using var tx = await c.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", c, tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var q = new NpgsqlCommand("SELECT state,reason_token,(SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND id=$3", c, tx);
            q.Parameters.AddWithValue(tenant); q.Parameters.AddWithValue(connection); q.Parameters.AddWithValue(result.OperationId!.Value);
            await using var row = await q.ExecuteReaderAsync(); Assert.True(await row.ReadAsync());
            Assert.Equal("failed", row.GetString(0)); Assert.Equal("DIRECT_CREDENTIAL_AUTH_REVOKED", row.GetString(1)); Assert.Equal(0L, row.GetInt64(2));
        }
    }

    [Fact]
    public async Task CleanupRepeatsForDelayedWritesAndCannotDeletePublishedMaterial()
    {
        var (connection, writerIdentity) = await DirectSetupAsync(); using (writerIdentity)
        {
            var store = new OpenBaoDirectSecretStore(writerIdentity, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            using var admin = bao.CreateOperatorClient();
            using (var policy = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-cleaner", new { policy = $"path \"secret/destroy/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"update\"] }}" })) policy.EnsureSuccessStatusCode();
            using (var role = await admin.PostAsJsonAsync("v1/auth/approle/role/direct-cleaner", new { token_policies="direct-cleaner",token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300 })) role.EnsureSuccessStatusCode();
            var roleId = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/direct-cleaner/role-id");
            using var wrap = new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/direct-cleaner/secret-id"); wrap.Headers.Add("X-Vault-Wrap-TTL","5m");
            using var response = await admin.SendAsync(wrap); response.EnsureSuccessStatusCode();
            var wrapped = await response.Content.ReadFromJsonAsync<JsonElement>();
            using var cleanerIdentity = new OpenBaoIdentity(bao.Address,bao.Authority,"direct-cleaner",roleId.GetProperty("data").GetProperty("role_id").GetString()!,wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
            var cleanupStore = new OpenBaoDirectSecretCleanup(cleanerIdentity, tenant, connection, "inbound-hmac", NullLogger<OpenBaoDirectSecretCleanup>.Instance);
            var cleanup = new DirectCredentialCleanup(worker, (_,_,_) => cleanupStore);
            var service = new DirectCredentialProvisioner(database,worker,(_,_,_) => store,key);
            var published = await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("published", published.State);
            Assert.Equal("protected", await cleanup.SweepAsync(tenant, connection, published.OperationId!.Value, default));
            Assert.Equal(SecretStatus.Success, (await store.ReadAsync(published.OperationId.Value, default)).Status);
            var staleService = new DirectCredentialProvisioner(database,worker,(_,_,_) =>
            {
                Sql("UPDATE integration.direct_connections SET version=3 WHERE tenant_id=$1 AND id=$2",tenant,connection).GetAwaiter().GetResult();
                return store;
            },key);
            var failed = await staleService.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,value,default);
            Assert.Equal("failed", failed.State);
            var op = failed.OperationId!.Value;
            Assert.Equal("retired", await Sql("SELECT status FROM platform.retire_direct_connection($1,$2,3,'issuer','subject','test')",tenant,connection));
            Assert.Equal(0L, await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,connection));
            var deniedWrite = await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),4,value,default);
            Assert.Equal("conflict",deniedWrite.State); Assert.Equal("DIRECT_CONNECTION_STATE_CONFLICT",deniedWrite.Reason); Assert.Null(deniedWrite.OperationId);
            using (var deny = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-cleaner", new { policy = $"path \"secret/destroy/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"deny\"] }}" })) deny.EnsureSuccessStatusCode();
            Assert.Equal("retry_required", await cleanup.SweepAsync(tenant, connection, published.OperationId.Value, default));
            using (var allow = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-cleaner", new { policy = $"path \"secret/destroy/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"update\"] }}" })) allow.EnsureSuccessStatusCode();
            Assert.Equal("cleaned", await cleanup.SweepAsync(tenant, connection, published.OperationId.Value, default));
            Assert.Equal(SecretStatus.NotFound, (await store.ReadAsync(published.OperationId.Value, default)).Status);
            using (var erase = await admin.DeleteAsync($"v1/secret/metadata/direct/{tenant:D}/{connection:D}/inbound-hmac/{op:D}")) erase.EnsureSuccessStatusCode();
            var page = await cleanup.SweepPageAsync(tenant, null, 10, default);
            Assert.Equal(2, page.Processed);
            Assert.Equal(SecretStatus.Success, (await store.CreateAsync(op,value,default)).Status);
            Assert.Equal("cleaned", await cleanup.SweepAsync(tenant, connection, op, default));
            Assert.Equal(SecretStatus.NotFound, (await store.ReadAsync(op,default)).Status);
            var metadata = await admin.GetFromJsonAsync<JsonElement>($"v1/secret/metadata/direct/{tenant:D}/{connection:D}/inbound-hmac/{op:D}");
            Assert.True(metadata.GetProperty("data").GetProperty("versions").GetProperty("1").GetProperty("destroyed").GetBoolean());
        }
    }

    [Fact]
    public async Task ExpiredReservationIsFencedAndReleasesSlot()
    {
        var (connection, identity) = await DirectSetupAsync(); using (identity)
        {
            var direct = new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            var service = new DirectCredentialProvisioner(database,worker,(_,_,_) => direct,key);
            await bao.SealAsync();
            var pending = await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            await Sql("UPDATE integration.direct_credential_operations SET created_at=clock_timestamp()-interval '2 days' WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId!.Value);
            var cleanup = new DirectCredentialCleanup(worker, (_,_,_) => throw new InvalidOperationException());
            Assert.Equal("expired",await cleanup.ExpireAsync(tenant,connection,pending.OperationId.Value,default));
            await bao.UnsealAsync();
            var second = await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("published",second.State);
        }
    }

    [Fact]
    public async Task ClaimAfterAuthorizationLossTerminatesReservedOperation()
    {
        var (connection, identity) = await DirectSetupAsync(); using (identity)
        {
            var direct = new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            var service = new DirectCredentialProvisioner(database,worker,(_,_,_)=>direct,key);
            await bao.SealAsync();
            var pending = await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            await Sql("UPDATE platform.memberships SET role='agent' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
            await using var c=await worker.OpenConnectionAsync(); await using var tx=await c.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var q=new NpgsqlCommand("SELECT platform.claim_direct_credential($1,$2,$3,$4,$5,$6,$7)",c,tx);
            foreach(object item in new object[]{tenant,connection,pending.OperationId!.Value,"issuer","subject",Guid.NewGuid(),Guid.NewGuid()}) q.Parameters.AddWithValue(item);
            Assert.Equal("auth_revoked",await q.ExecuteScalarAsync()); await tx.CommitAsync();
            Assert.Equal("failed",await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId.Value));
        }
    }

    [Fact]
    public async Task RecoveryAfterRestartPublishesExistingMaterialWithoutPayload()
    {
        var (connection, identity) = await DirectSetupAsync(); using (identity)
        {
            var store = new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            var firstService = new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var first = await firstService.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",first.State);
            var restarted = new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var recovered = await restarted.ReconcileAsync(tenant,connection,first.OperationId!.Value,default);
            Assert.Equal("published",recovered.State);
            Assert.Equal(first.OperationId,recovered.OperationId);
        }
    }

    [Fact]
    public async Task RecoveryPageFindsPendingMaterialAfterRestart()
    {
        var (connection, identity) = await DirectSetupAsync(); using (identity)
        {
            var store = new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker = await CreateWorkerAsync();
            var initial = new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var pending = await initial.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            var restarted = new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var cleanup = new DirectCredentialCleanup(worker, (_,_,_) => throw new InvalidOperationException());
            var runner = new DirectCredentialRecoveryWorker(restarted, cleanup, NullLogger<DirectCredentialRecoveryWorker>.Instance);
            var cycle = await runner.RunTenantAsync(tenant, default);
            Assert.Equal(1,cycle.Recovered);
            Assert.Equal("published",await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId!.Value));
        }
    }

    [Fact]
    public async Task MissingMaterialAfterRestartRemainsRetryRequiredUntilResubmitted()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var request=Guid.NewGuid(); await bao.SealAsync();
            var pending=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("retry_required",pending.State); await bao.UnsealAsync();
            var restarted=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var recovery=await restarted.ReconcileAsync(tenant,connection,pending.OperationId!.Value,default);
            Assert.Equal("retry_required",recovery.State);
            var replay=await restarted.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("published",replay.State); Assert.Equal(pending.OperationId,replay.OperationId);
        }
    }

    [Fact]
    public async Task DirectIdentityCannotReadOtherTenantOrLegacyNamespace()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var foreign=new OpenBaoDirectSecretStore(identity,Guid.NewGuid(),connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            Assert.Equal(SecretStatus.Denied,(await foreign.ReadAsync(Guid.NewGuid(),default)).Status);
            var legacy=new OpenBaoSecretStore(identity,tenant,Guid.NewGuid(),SecretDirection.Inbound,NullLogger<OpenBaoSecretStore>.Instance);
            Assert.Equal(SecretStatus.Denied,(await legacy.ReadAsync(SecretReference.Create(),default)).Status);
        }
    }

    [Fact]
    public async Task RotationFencesOldReferenceAndMakesOldMaterialEligibleForCleanup()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var first=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            var nextValue=System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var second=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,nextValue,default);
            Assert.Equal("published",first.State); Assert.Equal("published",second.State);
            await using var c=new NpgsqlConnection(postgres.MigrationConnectionString);await c.OpenAsync();
            await using var tx=await c.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var q=new NpgsqlCommand("SELECT o.state,b.status,b.reference_id,b.retired_reference_id FROM integration.direct_credential_operations o JOIN integration.direct_credential_bindings b ON (b.tenant_id,b.connection_id,b.retired_reference_id)=(o.tenant_id,o.connection_id,o.id) WHERE o.tenant_id=$1 AND o.connection_id=$2 AND o.id=$3",c,tx);
            q.Parameters.AddWithValue(tenant);q.Parameters.AddWithValue(connection);q.Parameters.AddWithValue(first.OperationId!.Value);
            await using var row=await q.ExecuteReaderAsync(); Assert.True(await row.ReadAsync()); Assert.Equal("revoked",row.GetString(0)); Assert.Equal("revoked",row.GetString(1)); Assert.True(row.IsDBNull(2)); Assert.Equal(first.OperationId.Value,row.GetGuid(3));
            await using var wc=await worker.OpenConnectionAsync(); await using var wt=await wc.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",wc,wt)){set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var eligible=new NpgsqlCommand("SELECT platform.direct_credential_cleanup_slot($1,$2,$3),platform.direct_credential_cleanup_slot($1,$2,$4)",wc,wt);
            eligible.Parameters.AddWithValue(tenant);eligible.Parameters.AddWithValue(connection);eligible.Parameters.AddWithValue(first.OperationId.Value);eligible.Parameters.AddWithValue(second.OperationId!.Value);
            await using var slots=await eligible.ExecuteReaderAsync(); Assert.True(await slots.ReadAsync()); Assert.Equal("inbound-hmac",slots.GetString(0)); Assert.True(slots.IsDBNull(1));
        }
    }


    [Fact]
    public async Task WorkerRoleCannotBeApplicationRole()
    {
        await using var owner = new NpgsqlConnection(postgres.MigrationConnectionString); await owner.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ApplyAsync(owner,postgres.ApplicationRole,postgres.ApplicationRole,default));
    }

    [Fact]
    public async Task WorkerValidationRejectsUnexpectedTableOrFunctionAccess()
    {
        await using var worker = await CreateWorkerAsync();
        var login = new NpgsqlConnectionStringBuilder(worker.ConnectionString).Username!;
        await using var owner = new NpgsqlConnection(postgres.MigrationConnectionString); await owner.OpenAsync();
        await using (var grant = new NpgsqlCommand($"GRANT SELECT ON integration.direct_credential_bindings TO {PostgresFixture.Quote(login)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ValidateAsync(owner,login,default));
        await using (var fix = new NpgsqlCommand($"REVOKE SELECT ON integration.direct_credential_bindings FROM {PostgresFixture.Quote(login)}; CREATE FUNCTION platform.claim_direct_credential() RETURNS integer LANGUAGE sql AS 'SELECT 1'; REVOKE ALL ON FUNCTION platform.claim_direct_credential() FROM PUBLIC; GRANT EXECUTE ON FUNCTION platform.claim_direct_credential() TO {PostgresFixture.Quote(login)}",owner)) await fix.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ValidateAsync(owner,login,default));
    }

    [Theory]
    [InlineData("direct", "UPDATE", "platform.memberships", "role")]
    [InlineData("public", "SELECT", "integration.direct_connections", "name")]
    [InlineData("inherited", "INSERT", "integration.direct_connections", "name")]
    [InlineData("direct", "REFERENCES", "integration.direct_connections", "name")]
    public async Task WorkerRoleRejectsColumnPrivilegesAndApplyLeavesNoFunctionGrants(string grantKind, string privilege, string table, string column)
    {
        var login="direct_column_"+Guid.NewGuid().ToString("N");
        var group="direct_group_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(postgres.AdminConnectionString); await admin.OpenAsync();
        await using (var create=new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN NOSUPERUSER NOBYPASSRLS",admin)) await create.ExecuteNonQueryAsync();
        if (grantKind=="inherited")
        {
            await using var inherit=new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(group)} NOLOGIN; GRANT {PostgresFixture.Quote(group)} TO {PostgresFixture.Quote(login)}",admin);
            await inherit.ExecuteNonQueryAsync();
        }
        var grantee=grantKind=="public" ? "PUBLIC" : PostgresFixture.Quote(grantKind=="inherited" ? group : login);
        await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString); await owner.OpenAsync();
        await using (var grant=new NpgsqlCommand($"GRANT {privilege} ({PostgresFixture.Quote(column)}) ON {table} TO {grantee}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ApplyAsync(owner,login,postgres.ApplicationRole,default));
        await using var check=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)','EXECUTE')",owner);
        check.Parameters.AddWithValue(login); Assert.Equal(false,await check.ExecuteScalarAsync());
    }

    private sealed class CaptureRecoveryLog : Microsoft.Extensions.Logging.ILogger<DirectCredentialRecoveryWorker>
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState,Exception?,string> formatter)
        { Messages.Enqueue(formatter(state,exception)); if (exception is not null) Messages.Enqueue(exception.ToString()); }
    }

    [Fact]
    public async Task RecoveryLoopSurvivesTenantListAndTenantErrorsWithoutLoggingExceptions()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var initial=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var pending=await initial.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            var recovery=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var log=new CaptureRecoveryLog();
            var loop=new DirectCredentialRecoveryWorker(recovery,new DirectCredentialCleanup(worker,(_,_,_)=>throw new InvalidOperationException()),log);
            var calls=0; using var stop=new CancellationTokenSource();
            var running=loop.RunAsync(_ =>
            {
                if (Interlocked.Increment(ref calls)==1) throw new InvalidOperationException("PRIVATE_SENTINEL");
                return Task.FromResult<IReadOnlyList<Guid>>(new[]{Guid.Empty,tenant});
            },TimeSpan.FromSeconds(30),stop.Token);
            try
            {
                await Task.Delay(1000); Assert.False(running.IsCompleted);
                var until=DateTime.UtcNow.AddSeconds(48); object? state=null;
                while (DateTime.UtcNow<until)
                {
                    state=await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId!.Value);
                    if ((string?)state=="published") break;
                    if (running.IsCompleted) await running;
                    await Task.Delay(200);
                }
                Assert.Equal("published",state); Assert.True(calls>=2);
                Assert.Contains(log.Messages,m=>m.Contains("DIRECT_CREDENTIAL_TENANT_LIST_UNAVAILABLE"));
                Assert.Contains(log.Messages,m=>m.Contains("DIRECT_CREDENTIAL_TENANT_RECOVERY_UNAVAILABLE"));
                Assert.All(log.Messages, message => Assert.True(Guid.TryParse(message.Split(' ')[^1], out _)));
                Assert.DoesNotContain(log.Messages,m=>m.Contains("PRIVATE_SENTINEL"));
            }
            finally { stop.Cancel(); try { await running; } catch (OperationCanceledException) { } }
        }
    }

    [Fact]
    public async Task WorkerGrantRollsBackWhenPostGrantValidationFails()
    {
        var login="direct_atomic_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(postgres.AdminConnectionString); await admin.OpenAsync();
        await using (var setup=new NpgsqlCommand($"""
            CREATE ROLE {PostgresFixture.Quote(login)} LOGIN NOSUPERUSER NOBYPASSRLS;
            CREATE FUNCTION public.inject_direct_worker_grant() RETURNS event_trigger LANGUAGE plpgsql AS $body$
            BEGIN
              IF current_setting('review.injected',true) IS DISTINCT FROM 'yes' THEN
                PERFORM set_config('review.injected','yes',true);
                GRANT SELECT ON integration.direct_connections TO {PostgresFixture.Quote(login)};
              END IF;
            END $body$;
            REVOKE ALL ON FUNCTION public.inject_direct_worker_grant() FROM PUBLIC;
            CREATE EVENT TRIGGER inject_direct_worker_grant ON ddl_command_end WHEN TAG IN ('GRANT') EXECUTE FUNCTION public.inject_direct_worker_grant();
            """,admin)) await setup.ExecuteNonQueryAsync();
        await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString); await owner.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ApplyAsync(owner,login,postgres.ApplicationRole,default));
        await using var check=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)','EXECUTE'), has_table_privilege($1,'integration.direct_connections','SELECT')",owner);
        check.Parameters.AddWithValue(login);
        await using var row=await check.ExecuteReaderAsync(); Assert.True(await row.ReadAsync()); Assert.False(row.GetBoolean(0)); Assert.False(row.GetBoolean(1));
    }

    private sealed class RevokeDuringRead(IDirectOperationSecretStore inner, Func<Task> revoke, bool failAfterRevoke = false) : IDirectOperationSecretStore
    {
        public async Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct)
        {
            var result=await inner.ReadAsync(operation,ct);
            await revoke();
            return failAfterRevoke ? new SecretResult(SecretStatus.Unavailable,"OPENBAO_UNAVAILABLE",Guid.NewGuid()) : result;
        }
        public Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct) => inner.CreateAsync(operation,value,ct);
    }

    [Fact]
    public async Task RevokeDuringRecoveryPermanentlyFencesClaimAndReleasesSlot()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var first=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var writeRequest=Guid.NewGuid();
            var pending=await first.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",writeRequest,1,value,default);
            Assert.Equal("retry_required",pending.State);
            var revoker=new DirectCredentialRevocation(database);
            var revokeRequest=Guid.NewGuid(); DirectProvisionResult? revokeResult=null;
            var interrupted=new RevokeDuringRead(store,async () => revokeResult=await revoker.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",revokeRequest,1,default));
            var recovering=new DirectCredentialProvisioner(database,worker,(_,_,_)=>interrupted,key);
            var outcome=await recovering.ReconcileAsync(tenant,connection,pending.OperationId!.Value,default);
            Assert.NotNull(revokeResult);
            Assert.Equal("revoked",revokeResult.State);
            Assert.Equal("revoked",outcome.State);
            var replay=await revoker.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",revokeRequest,1,default);
            Assert.Equal(revokeResult.OperationId,replay.OperationId); Assert.Equal("revoked",replay.State);
            Assert.Equal("revoked",await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId.Value));
            var workerOnly=new DirectCredentialProvisioner(worker,worker,(_,_,_)=>throw new InvalidOperationException("Provider must not be called"),key);
            Assert.Equal("revoked",(await workerOnly.ReconcileAsync(tenant,connection,pending.OperationId.Value,default)).State);
            var replayWrite=await first.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",writeRequest,1,value,default);
            Assert.Equal("revoked",replayWrite.State); Assert.Equal("DIRECT_CREDENTIAL_REVOKED",replayWrite.Reason);
            var normal=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var replacement=await normal.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,value,default);
            Assert.Equal("published",replacement.State);
        }
    }

    [Fact]
    public async Task RevokePublishedCredentialRetiresReferenceAndProtectsIdempotency()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var writeRequest=Guid.NewGuid();
            var saved=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",writeRequest,1,value,default);
            Assert.Equal("published",saved.State);
            var revoke=new DirectCredentialRevocation(database); var request=Guid.NewGuid();
            Assert.Equal("conflict",(await revoke.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",writeRequest,2,default)).State);
            var stale=await revoke.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,default);
            Assert.Equal("stale",stale.State);
            var denied=await revoke.RevokeAsync("issuer","wrong-subject",tenant,connection,"inbound-hmac",request,2,default);
            Assert.Equal("DIRECT_CREDENTIAL_FORBIDDEN",denied.Reason);
            var foreign=await revoke.RevokeAsync("issuer","subject",Guid.NewGuid(),connection,"inbound-hmac",request,2,default);
            Assert.Equal("DIRECT_CREDENTIAL_FORBIDDEN",foreign.Reason);
            var result=await revoke.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",request,2,default);
            Assert.Equal("revoked",result.State); Assert.NotNull(result.OperationId);
            var replay=await revoke.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",request,2,default);
            Assert.Equal(result.OperationId,replay.OperationId);
            var changed=await revoke.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",request,3,default);
            Assert.Equal("conflict",changed.State);
            await using var wc=await worker.OpenConnectionAsync(); await using var tx=await wc.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",wc,tx)){set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var q=new NpgsqlCommand("SELECT platform.direct_credential_cleanup_slot($1,$2,$3),platform.direct_credential_cleanup_slot($1,$2,$4)",wc,tx);
            q.Parameters.AddWithValue(tenant);q.Parameters.AddWithValue(connection);q.Parameters.AddWithValue(saved.OperationId!.Value);q.Parameters.AddWithValue(result.OperationId!.Value);
            await using var row=await q.ExecuteReaderAsync();Assert.True(await row.ReadAsync());Assert.Equal("inbound-hmac",row.GetString(0));Assert.True(row.IsDBNull(1));
        }
    }


    [Fact]
    public async Task ConcurrentRevokeAndRotationCannotBothPublish()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            Assert.Equal("published",(await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default)).State);
            var revoke=new DirectCredentialRevocation(database);
            var rotate=service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),default);
            var deletion=revoke.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,default);
            await Task.WhenAll(rotate,deletion);
            Assert.False(rotate.Result.State=="published" && deletion.Result.State=="revoked");
            Assert.True(rotate.Result.State=="published" || deletion.Result.State=="revoked");
            if (deletion.Result.State=="revoked") Assert.Contains(rotate.Result.State,new[]{"stale","revoked"});
            if (rotate.Result.State=="published") Assert.Equal("stale",deletion.Result.State);
        }
    }

    [Fact]
    public async Task RevokeDuringFailedRecoveryReturnsTerminalState()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var first=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var pending=await first.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            var revoker=new DirectCredentialRevocation(database);
            var fail=new RevokeDuringRead(store,async () => Assert.Equal("revoked",(await revoker.RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,default)).State),true);
            var recovery=new DirectCredentialProvisioner(worker,worker,(_,_,_)=>fail,key);
            var result=await recovery.ReconcileAsync(tenant,connection,pending.OperationId!.Value,default);
            Assert.Equal("revoked",result.State);
        }
    }

    [Fact]
    public async Task WorkerTenantSourcePaginatesAllTenantsWithoutDirectTableAccess()
    {
        var second=Guid.NewGuid(); var third=Guid.NewGuid();
        await Sql("SELECT platform.create_tenant_with_owner($1,'Second','issuer','subject','test')",second);
        await Sql("SELECT platform.create_tenant_with_owner($1,'Third','issuer','subject','test')",third);
        await Sql("UPDATE platform.tenants SET status='suspended' WHERE id=$1",third);
        await using var worker=await CreateWorkerAsync();
        var source=new DirectCredentialTenantSource(worker,2);
        var seen=new List<Guid>();
        await foreach(var item in source.EnumerateAsync(default)) seen.Add(item);
        Assert.Equal(new[]{tenant,second,third}.Order(),seen.Order());
        await using var db=await worker.OpenConnectionAsync();
        await using var denied=new NpgsqlCommand("SELECT id FROM platform.tenants",db);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteNonQueryAsync()); Assert.Equal("42501",error.SqlState);
        await using var app=await database.OpenConnectionAsync();
        await using var forbidden=new NpgsqlCommand("SELECT * FROM platform.list_direct_worker_tenants(NULL,2)",app);
        error=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteNonQueryAsync()); Assert.Equal("42501",error.SqlState);
    }

    [Fact]
    public async Task StreamedTenantWorkerRecoversWithoutHoldingTenantEnumerationConnection()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync(1,2);
            var initial=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var pending=await initial.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            var recovery=new DirectCredentialProvisioner(worker,worker,(_,_,_)=>store,key);
            var runner=new DirectCredentialRecoveryWorker(recovery,new DirectCredentialCleanup(worker,(_,_,_)=>throw new InvalidOperationException()),NullLogger<DirectCredentialRecoveryWorker>.Instance);
            var source=new DirectCredentialTenantSource(worker,1);
            using var stop=new CancellationTokenSource();
            var running=runner.RunStreamAsync(source.EnumerateAsync,TimeSpan.FromSeconds(30),stop.Token);
            try
            {
                var until=DateTime.UtcNow.AddSeconds(15); object? state=null;
                while (DateTime.UtcNow<until)
                {
                    state=await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId!.Value);
                    if ((string?)state=="published") break;
                    if (running.IsCompleted) await running;
                    await Task.Delay(100);
                }
                Assert.Equal("published",state);
            }
            finally { stop.Cancel(); try { await running; } catch(OperationCanceledException) { } }
        }
    }

    [Fact]
    public async Task WorkerChecksOwnRoleAtStartupAndRejectsExcessPrivileges()
    {
        await using var worker=await CreateWorkerAsync();
        await using var self=await worker.OpenConnectionAsync();
        await Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ValidateSelfAsync(self,default);
        var login=new NpgsqlConnectionStringBuilder(worker.ConnectionString).Username!;
        await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString);await owner.OpenAsync();
        await using (var grant=new NpgsqlCommand($"GRANT UPDATE (name) ON integration.direct_connections TO {PostgresFixture.Quote(login)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ValidateSelfAsync(self,default));
        await using (var revoke=new NpgsqlCommand($"REVOKE UPDATE (name) ON integration.direct_connections FROM {PostgresFixture.Quote(login)}; REVOKE EXECUTE ON FUNCTION platform.list_direct_worker_tenants(uuid,integer) FROM {PostgresFixture.Quote(login)}",owner)) await revoke.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Platform.Infrastructure.Persistence.DirectWorkerRoleGrants.ValidateSelfAsync(self,default));
    }

    [Fact]
    public async Task CoordinatedRestoreQuarantinesMissingMaterialBeforeWorkerOrCredentialUse()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var snapshot=await bao.SnapshotAsync();
            try
            {
                var inbound=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
                var outbound=new OpenBaoDirectSecretStore(identity,tenant,connection,"outbound-api-key",NullLogger<OpenBaoDirectSecretStore>.Instance);
                await using var worker=await CreateWorkerAsync();
                var activeService=new DirectCredentialProvisioner(database,worker,(_,_,_)=>inbound,key);
                var active=await activeService.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
                Assert.Equal("published",active.State);
                var pendingService=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(outbound),key);
                var pending=await pendingService.SaveAsync("issuer","subject",tenant,connection,"outbound-api-key",Guid.NewGuid(),2,System.Text.Encoding.UTF8.GetBytes("fixture-value"),default);
                Assert.Equal("retry_required",pending.State);
                async Task Pg(params string[] args)
                {
                    var result=await ContainerImages.Docker(false,["exec","-u","postgres",postgres.Container.Id,..args]); Assert.Equal(0,result.ExitCode);
                }
                await Pg("sh","-c","umask 077 && exec pg_dump -Fc -f /dev/shm/direct-recovery.dump \"$1\"","pg_dump",postgres.DatabaseName);
                await using var restoredBao=await bao.RestoreToIsolatedTargetAsync(snapshot);
                await restoredBao.UnsealAsync();
                using var operatorClient=restoredBao.CreateOperatorClient();
                using var missing=await operatorClient.GetAsync($"v1/secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{active.OperationId!.Value:D}");
                Assert.Equal(System.Net.HttpStatusCode.NotFound,missing.StatusCode);
                await Pg("createdb","direct_recovery");
                await Pg("pg_restore","--exit-on-error","-d","direct_recovery","/dev/shm/direct-recovery.dump");
                var recoveredCs=new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString){Database="direct_recovery"};
                await using var restored=new NpgsqlConnection(recoveredCs.ConnectionString); await restored.OpenAsync();
                async Task<object?> Query(string sql,params object[] args)
                {
                    await using var cmd=new NpgsqlCommand(sql,restored); foreach(var arg in args) cmd.Parameters.AddWithValue(arg);
                    return await cmd.ExecuteScalarAsync();
                }
                Assert.Equal(1L,await Query("SELECT count(*) FROM integration.direct_credential_bindings WHERE status='active'"));
                var script=await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/openbao/quarantine-restored-direct-credentials.sql"));
                var migratorCs=new NpgsqlConnectionStringBuilder(postgres.MigrationConnectionString){Database="direct_recovery"};
                await using (var migrator=new NpgsqlConnection(migratorCs.ConnectionString))
                {
                    await migrator.OpenAsync(); await using var denied=new NpgsqlCommand(script,migrator);
                    var error=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteNonQueryAsync()); Assert.Equal("42501",error.SqlState);
                }
                Assert.Equal(1L,await Query("SELECT count(*) FROM integration.direct_credential_bindings WHERE status='active'"));
                await Query(script); await Query(script);
                Assert.Equal(0L,await Query("SELECT count(*) FROM integration.direct_credential_bindings WHERE status='active'"));
                Assert.Equal(0L,await Query("SELECT count(*) FROM integration.direct_credential_operations WHERE state IN ('reserved','retry_required')"));
                Assert.Equal("revoked",await Query("SELECT state FROM integration.direct_credential_operations WHERE id=$1",active.OperationId.Value));
                Assert.Equal("failed",await Query("SELECT state FROM integration.direct_credential_operations WHERE id=$1",pending.OperationId!.Value));
                Assert.Equal(1L,await Query("SELECT count(*) FROM audit.entries WHERE action='connection.credential_revoked'"));
                await using var restoredWorker=NpgsqlDataSource.Create(recoveredCs.ConnectionString);
                var calls=0;
                var recovery=new DirectCredentialProvisioner(restoredWorker,restoredWorker,(_,_,_)=>{ calls++; throw new InvalidOperationException("Quarantined recovery reached provider"); },key);
                var terminal=await recovery.ReconcileAsync(tenant,connection,pending.OperationId.Value,default);
                Assert.Equal("failed",terminal.State); Assert.Equal(0,calls);
                var appCs=new NpgsqlConnectionStringBuilder(postgres.ApplicationConnectionString){Database="direct_recovery"};
                await using var app=NpgsqlDataSource.Create(appCs.ConnectionString);
                await using var appDb=await app.OpenConnectionAsync();
                await using var tx=await Platform.Infrastructure.Identity.VerifiedTenantTransaction.BeginAsync(appDb,"issuer","subject",tenant,default);
                var visible=await Platform.Infrastructure.Integrations.DirectCredentialStore.ListAsync(appDb,tx,tenant,connection,"issuer","subject",default);
                Assert.Empty(visible);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(snapshot); }
        }
    }

    private static void WritePrivateFile(string path, byte[] bytes)
    {
        using var stream=new FileStream(path,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite });
        stream.Write(bytes);
    }

    [Fact]
    public async Task WorkerIdentityReloadsOnlyWhenOperatorReplacesProtectedWrapper()
    {
        var (connection,setupIdentity)=await DirectSetupAsync(); using(setupIdentity)
        {
            using var admin=bao.CreateOperatorClient();
            var role=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/direct-writer/role-id");
            var roleId=role.GetProperty("data").GetProperty("role_id").GetString()!;
            async Task<string> Wrap()
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/direct-writer/secret-id");
                request.Headers.Add("X-Vault-Wrap-TTL","5m"); using var response=await admin.SendAsync(request);response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("wrap_info").GetProperty("token").GetString()!;
            }
            var directory=Directory.CreateTempSubdirectory("direct-worker-identity-");
            try
            {
                var path=Path.Combine(directory.FullName,"wrapped");
                WritePrivateFile(path,System.Text.Encoding.UTF8.GetBytes(await Wrap()));
                using var provider=new ProtectedBaoIdentityProvider(bao.Address,bao.Authority,"direct-writer",roleId,path);
                var first=provider.Get(); Assert.Same(first,provider.Get());
                File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
                Assert.Throws<UnauthorizedAccessException>(()=>provider.Get());
                File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                var firstStore=new OpenBaoDirectSecretStore(first,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
                Assert.Equal(SecretStatus.NotFound,(await firstStore.ReadAsync(Guid.NewGuid(),default)).Status);
                File.Delete(path); Assert.Same(first,provider.Get());
                var replacement=Path.Combine(directory.FullName,"replacement");
                WritePrivateFile(replacement,System.Text.Encoding.UTF8.GetBytes(await Wrap())); File.Move(replacement,path,true);
                var second=provider.Get(); Assert.NotSame(first,second);
                Assert.Equal(SecretStatus.OperatorRequired,(await firstStore.ReadAsync(Guid.NewGuid(),default)).Status);
                var secondStore=new OpenBaoDirectSecretStore(second,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
                Assert.Equal(SecretStatus.NotFound,(await secondStore.ReadAsync(Guid.NewGuid(),default)).Status);
            }
            finally { directory.Delete(true); }
        }
    }

    private sealed class CaptureCleanupLog : Microsoft.Extensions.Logging.ILogger<OpenBaoDirectSecretCleanup>
    {
        public readonly List<string> Messages=new();
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level)=>true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level,Microsoft.Extensions.Logging.EventId eventId,TState state,Exception? exception,Func<TState,Exception?,string> formatter)
        { Messages.Add(formatter(state,exception)); if (exception is not null) Messages.Add(exception.ToString()); }
    }

    [Fact]
    public async Task CleanupReportsOperatorReissueWhenWrappedIdentityIsUnavailable()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        using(var missing=new OpenBaoIdentity(bao.Address,bao.Authority,"direct-writer","unused",null))
        {
            var log=new CaptureCleanupLog();
            var cleanup=new OpenBaoDirectSecretCleanup(missing,tenant,connection,"inbound-hmac",log);
            Assert.False(await cleanup.DeleteAsync(Guid.NewGuid(),default));
            var message=Assert.Single(log.Messages);
            Assert.Contains("OPENBAO_REISSUE_REQUIRED",message); Assert.True(Guid.TryParse(message.Split(' ')[^1],out _));
        }
    }

    private sealed class WorkerLogCapture : ILoggerProvider, ILogger
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState,Exception?,string> formatter)
            => Messages.Enqueue(formatter(state,exception));
    }

    [Fact]
    public async Task ConfiguredInProcessWorkerRecoversUsingSeparateProtectedIdentities()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            string? workerConnection=null;
            await using var worker=await CreateWorkerAsync(capture: value=>workerConnection=value);
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            var initial=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var pending=await initial.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);
            using var admin=bao.CreateOperatorClient();
            async Task<(string Id,string Wrap)> Role(string name,string policy)
            {
                using (var p=await admin.PostAsJsonAsync("v1/sys/policies/acl/"+name,new { policy })) p.EnsureSuccessStatusCode();
                using (var r=await admin.PostAsJsonAsync("v1/auth/approle/role/"+name,new {token_policies=name,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300})) r.EnsureSuccessStatusCode();
                var id=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/"+name+"/role-id");
                using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/"+name+"/secret-id"); request.Headers.Add("X-Vault-Wrap-TTL","5m");
                using var response=await admin.SendAsync(request);response.EnsureSuccessStatusCode();
                var wrapped=await response.Content.ReadFromJsonAsync<JsonElement>();
                return (id.GetProperty("data").GetProperty("role_id").GetString()!,wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
            }
            var read=await Role("direct-host-reader",$"path \"secret/data/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"read\"] }}");
            var clean=await Role("direct-host-cleaner",$"path \"secret/destroy/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"update\"] }}");
            await using var relay=new OpenBaoReplyGate(bao.Address.Port);
            var directory=Directory.CreateTempSubdirectory("direct-worker-host-");
            var fenceDirectory=Directory.CreateDirectory(Path.Combine("/dev/shm", "direct-worker-fence-"+Guid.NewGuid().ToString("N")));
            async Task RootFence(string command, params string[] args) => await ContainerImages.Docker(["run", "--rm", "--network", "none", "--user", "0:0", "--mount", $"type=bind,source={fenceDirectory.FullName},target=/fence", "--entrypoint", "/bin/sh", ContainerImages.Pins["POSTGRES_IMAGE"], "-c", command, "sh", .. args]);
            await RootFence("chown 0:0 /fence && chmod 755 /fence && touch /fence/lock && chmod 644 /fence/lock");
            try
            {
                string Text(string name,string text) { var path=Path.Combine(directory.FullName,name);WritePrivateFile(path,System.Text.Encoding.UTF8.GetBytes(text));return path; }
                var macPath=Path.Combine(directory.FullName,"mac");WritePrivateFile(macPath,key);
                var entries=new Dictionary<string,string?>
                {
                    ["DirectCredentials:Worker:DatabaseFile"]=Text("database",new NpgsqlConnectionStringBuilder(workerConnection!) { Timeout=1 }.ConnectionString),
                    ["DirectCredentials:Worker:FingerprintFile"]=macPath,
                    ["DirectCredentials:Worker:BaoOrigin"]=new UriBuilder(bao.Address) { Port=relay.Port }.Uri.ToString(),
                    ["DirectCredentials:Worker:AuthorityFile"]=Text("ca",bao.Authority.ExportCertificatePem()),
                    ["DirectCredentials:Worker:ReaderRole"]="direct-host-reader",
                    ["DirectCredentials:Worker:ReaderRoleIdFile"]=Text("reader-id",read.Id),
                    ["DirectCredentials:Worker:ReaderWrapperFile"]=Path.Combine(directory.FullName,"reader-wrap"),
                    ["DirectCredentials:Worker:CleanupRole"]="direct-host-cleaner",
                    ["DirectCredentials:Worker:CleanupRoleIdFile"]=Text("cleaner-id",clean.Id),
                    ["DirectCredentials:Worker:CleanupWrapperFile"]=Text("cleaner-wrap",clean.Wrap),
                    ["DirectCredentials:Worker:IntervalSeconds"]="30",
                    ["DirectCredentials:Worker:FenceDirectory"]=fenceDirectory.FullName
                };
                var config=new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(entries).Build();
                using var capture=new WorkerLogCapture();
                using var logs=LoggerFactory.Create(builder=>builder.AddProvider(capture));
                await using var host=new Platform.Api.Operations.DirectCredentialWorkerHost(config,logs);
                await host.StartAsync(default);
                var postgresPaused=false;
                try
                {
                    await Task.Delay(2500);
                    Assert.Equal("retry_required", (string?)await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId!.Value));
                    await ContainerImages.Docker("pause",postgres.Container.Id); postgresPaused=true;
                    var exclusive=ContainerImages.Docker("run", "--rm", "--network", "none", "--user", "0:0", "--mount", $"type=bind,source={fenceDirectory.FullName},target=/fence", "--entrypoint", "/usr/bin/flock", ContainerImages.Pins["POSTGRES_IMAGE"], "-x", "/fence/lock", "/bin/sh", "-c", "touch /fence/held; while [ ! -e /fence/release ]; do sleep 1; done");
                    try
                    {
                        var lockDeadline=DateTime.UtcNow.AddSeconds(15);
                        while (!File.Exists(Path.Combine(fenceDirectory.FullName,"held")) && DateTime.UtcNow<lockDeadline) await Task.Delay(100);
                        Assert.True(File.Exists(Path.Combine(fenceDirectory.FullName,"held")));
                        await RootFence("printf 'crm-direct-restore-v1\\n%s\\n%s\\n' \"$1\" \"$2\" > /fence/grant && chmod 644 /fence/grant", host.RestoreChallenge!, new string('a',64));
                        await Task.Delay(3000);
                        Assert.DoesNotContain(capture.Messages,message=>message.Contains("DIRECT_WORKER_INITIALIZATION_RETRY_REQUIRED"));
                    }
                    finally { await RootFence("touch /fence/release"); await exclusive.WaitAsync(TimeSpan.FromSeconds(30)); }
                    // Initialization must retry first after a database outage, then after a missing wrapper.
                    async Task WaitForRetries(int count)
                    {
                        var deadline=DateTime.UtcNow.AddSeconds(15);
                        while (capture.Messages.Count(message=>message.Contains("DIRECT_WORKER_INITIALIZATION_RETRY_REQUIRED"))<count && DateTime.UtcNow<deadline) await Task.Delay(100);
                        Assert.True(capture.Messages.Count(message=>message.Contains("DIRECT_WORKER_INITIALIZATION_RETRY_REQUIRED"))>=count);
                    }
                    await WaitForRetries(1);
                    var idleLock=await ContainerImages.Docker(false,"run","--rm","--network","none","--user","0:0","--mount",$"type=bind,source={fenceDirectory.FullName},target=/fence","--entrypoint","/usr/bin/flock",ContainerImages.Pins["POSTGRES_IMAGE"],"-n","-x","/fence/lock","/bin/true");
                    Assert.Equal(0,idleLock.ExitCode);
                    await ContainerImages.Docker("unpause",postgres.Container.Id); postgresPaused=false;
                    await WaitForRetries(2);
                    WritePrivateFile(entries["DirectCredentials:Worker:ReaderWrapperFile"]!,System.Text.Encoding.UTF8.GetBytes(read.Wrap));
                    // Hold the first real OpenBao TLS response while the worker owns its shared lease.
                    await relay.Held.WaitAsync(TimeSpan.FromSeconds(20));
                    var restoreLock=ContainerImages.Docker("run", "--rm", "--network", "none", "--user", "0:0", "--mount", $"type=bind,source={fenceDirectory.FullName},target=/fence", "--entrypoint", "/usr/bin/flock", ContainerImages.Pins["POSTGRES_IMAGE"], "-x", "/fence/lock", "/bin/sh", "-c", "touch /fence/restore-held; while [ ! -e /fence/restore-release ]; do sleep 1; done");
                    try
                    {
                        await Task.Delay(1500);
                        Assert.False(File.Exists(Path.Combine(fenceDirectory.FullName,"restore-held")));
                        relay.Release();
                        var deadline=DateTime.UtcNow.AddSeconds(20);
                        while (!File.Exists(Path.Combine(fenceDirectory.FullName,"restore-held")) && DateTime.UtcNow<deadline) await Task.Delay(100);
                        Assert.True(File.Exists(Path.Combine(fenceDirectory.FullName,"restore-held")));
                        await RootFence("rm -f /fence/grant");
                        // The operator restores both isolated snapshots and quarantines while exclusive.
                        var snapshot=await bao.SnapshotAsync();
                        try
                        {
                            async Task Pg(params string[] args)
                            {
                                var result=await ContainerImages.Docker(false,["exec","-u","postgres",postgres.Container.Id,..args]); Assert.Equal(0,result.ExitCode);
                            }
                            await Pg("sh","-c","umask 077 && exec pg_dump -Fc -f /dev/shm/direct-fence-race.dump \"$1\"","pg_dump",postgres.DatabaseName);
                            await using var restoredBao=await bao.RestoreToIsolatedTargetAsync(snapshot);
                            await restoredBao.UnsealAsync();
                            await Pg("createdb","direct_fence_race");
                            await Pg("pg_restore","--exit-on-error","-d","direct_fence_race","/dev/shm/direct-fence-race.dump");
                            var recovered=new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database="direct_fence_race" };
                            await using var restored=new NpgsqlConnection(recovered.ConnectionString); await restored.OpenAsync();
                            var script=await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/openbao/quarantine-restored-direct-credentials.sql"));
                            await using (var quarantine=new NpgsqlCommand(script,restored)) await quarantine.ExecuteNonQueryAsync();
                            await using var check=new NpgsqlCommand("SELECT count(*) FROM integration.direct_credential_bindings WHERE status='active'",restored);
                            Assert.Equal(0L,await check.ExecuteScalarAsync());
                        }
                        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(snapshot); }
                    }
                    finally { relay.Release(); await RootFence("touch /fence/restore-release"); await restoreLock.WaitAsync(TimeSpan.FromSeconds(30)); }
                    var until=DateTime.UtcNow.AddSeconds(15); object? state=null;
                    while (DateTime.UtcNow<until)
                    {
                        state=await Sql("SELECT state FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,pending.OperationId!.Value);
                        if ((string?)state=="published") break;
                        await Task.Delay(100);
                    }
                    Assert.Equal("published",state);
                    Assert.DoesNotContain(capture.Messages,message=>message.Contains(read.Wrap) || message.Contains(clean.Wrap) || message.Contains(workerConnection!));
                }
                finally
                {
                    if (postgresPaused) await ContainerImages.Docker("unpause",postgres.Container.Id);
                    await host.StopAsync(default);
                }
            }
            finally
            {
                await RootFence("rm -f /fence/grant /fence/lock /fence/held /fence/release /fence/restore-held /fence/restore-release && chown \"$1:$2\" /fence",ContainerImages.RuntimeUid,ContainerImages.RuntimeGid);
                fenceDirectory.Delete();
                directory.Delete(true);
            }
        }
    }

    [Fact]
    public void DirectWorkerHostRegistrationIsExplicitAndRejectsInvalidSwitch()
    {
        var services=new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var disabled=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>()).Build();
        Platform.Api.Operations.DirectCredentialWorkerRegistration.Add(services,disabled);
        Assert.DoesNotContain(services,s=>s.ImplementationType==typeof(Platform.Api.Operations.DirectCredentialWorkerHost));
        var enabled=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["DirectCredentials:Worker:Enabled"]="true" }).Build();
        Platform.Api.Operations.DirectCredentialWorkerRegistration.Add(services,enabled);
        Assert.Contains(services,s=>s.ImplementationType==typeof(Platform.Api.Operations.DirectCredentialWorkerHost));
        var invalid=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["DirectCredentials:Worker:Enabled"]="unexpected" }).Build();
        Assert.Throws<InvalidOperationException>(()=>Platform.Api.Operations.DirectCredentialWorkerRegistration.Add(new Microsoft.Extensions.DependencyInjection.ServiceCollection(),invalid));
    }

    [Fact]
    public async Task MigratorGrantsOnlyValidatedSeparateWorkerRoleWhenConfigured()
    {
        var login="direct_host_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(postgres.AdminConnectionString);await admin.OpenAsync();
        await using(var command=new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO {PostgresFixture.Quote(login)}",admin)) await command.ExecuteNonQueryAsync();
        var result=await MigratorProcess.RunAsync(postgres.MigrationConnectionString,postgres.ApplicationRole,environment:new Dictionary<string,string?> { ["Database__DirectWorkerRole"]=login });
        Assert.Equal(0,result.ExitCode);
        await using var query=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.list_direct_worker_tenants(uuid,integer)','EXECUTE'),has_table_privilege($1,'platform.tenants','SELECT')",admin);
        query.Parameters.AddWithValue(login);
        await using (var row=await query.ExecuteReaderAsync()) { Assert.True(await row.ReadAsync()); Assert.True(row.GetBoolean(0)); Assert.False(row.GetBoolean(1)); }
        var rejected=await MigratorProcess.RunAsync(postgres.MigrationConnectionString,postgres.ApplicationRole,environment:new Dictionary<string,string?> { ["Database__DirectWorkerRole"]=postgres.ApplicationRole });
        Assert.NotEqual(0,rejected.ExitCode);
        await using var denied=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.list_direct_worker_tenants(uuid,integer)','EXECUTE')",admin);
        denied.Parameters.AddWithValue(postgres.ApplicationRole); Assert.Equal(false,await denied.ExecuteScalarAsync());
    }

    private async Task<DirectProvisionResult> LoseCommitReplyAsync(string connectionString, string role, string table,
        string? triggerWhen, bool afterCommit, Func<NpgsqlDataSource,Task<DirectProvisionResult>> start, Func<Task<bool>> isCommitted)
    {
        const long lockId=8642931;
        var when=triggerWhen is null ? "" : "WHEN ("+triggerWhen+")";
        await Sql($"""
            CREATE FUNCTION integration.direct_commit_test_hold() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock({lockId}); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER direct_commit_test_hold AFTER INSERT ON {table}
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW {when} EXECUTE FUNCTION integration.direct_commit_test_hold();
            """);
        await using var observer=new NpgsqlConnection(postgres.AdminConnectionString);await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(observer,$"SELECT pg_advisory_lock({lockId})");
        var settings=new NpgsqlConnectionStringBuilder(connectionString);
        await using var gate=new PostgresReplyGate(settings.Port);
        settings.Host="127.0.0.1"; settings.Port=gate.Port; settings.Pooling=false;
        await using var proxied=NpgsqlDataSource.Create(settings.ConnectionString);
        var task=start(proxied);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var blocked=new NpgsqlCommand("SELECT pid FROM pg_stat_activity WHERE usename=$1 AND pg_backend_pid()=ANY(pg_blocking_pids(pid)) AND lower(trim(query)) LIKE 'commit%'",observer);
        blocked.Parameters.AddWithValue(role);
        object? backend=null;
        try
        {
            while ((backend=await blocked.ExecuteScalarAsync(timeout.Token)) is null) await Task.Delay(25,timeout.Token);
            if (afterCommit)
            {
                gate.HoldReplies();
                await PostgresFixture.ExecuteAsync(observer,$"SELECT pg_advisory_unlock({lockId})");
                while (!await isCommitted()) await Task.Delay(25,timeout.Token);
                await gate.ReplyWithheld.WaitAsync(timeout.Token); gate.Disconnect();
            }
            else
            {
                await using var terminate=new NpgsqlCommand("SELECT pg_terminate_backend($1)",observer);
                terminate.Parameters.AddWithValue((int)backend); Assert.Equal(true,await terminate.ExecuteScalarAsync(timeout.Token));
                await PostgresFixture.ExecuteAsync(observer,$"SELECT pg_advisory_unlock({lockId})");
            }
            return await task.WaitAsync(timeout.Token);
        }
        finally
        {
            await PostgresFixture.ExecuteAsync(observer,$"SELECT pg_advisory_unlock({lockId})");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReserveCommitLossIsResolvedWithoutProviderTraffic(bool afterCommit)
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync(); var calls=0; var request=Guid.NewGuid();
            var result=await LoseCommitReplyAsync(postgres.ApplicationConnectionString,postgres.ApplicationRole,"integration.direct_credential_operations","NEW.operation_kind='write'",afterCommit,
                db=>new DirectCredentialProvisioner(db,worker,(_,_,_)=>{ calls++;return store; },key).SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default),
                async ()=>Equals(1L,await Sql("SELECT count(*) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND idempotency_key=$3",tenant,connection,request)));
            Assert.Equal(0,calls);
            if (afterCommit) { Assert.Equal("retry_required",result.State); Assert.Equal("DIRECT_CREDENTIAL_MATERIAL_NOT_CONFIRMED",result.Reason); Assert.NotNull(result.OperationId); }
            else { Assert.Equal("unknown",result.State); Assert.Null(result.OperationId); }
            var normal=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            var retry=await normal.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default);
            Assert.Equal("published",retry.State);
            if (afterCommit) Assert.Equal(result.OperationId,retry.OperationId);
            Assert.Equal(1L,await Sql("SELECT count(*) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND idempotency_key=$3",tenant,connection,request));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishCommitLossResolvesTerminalStateWithoutSecondSecretVersion(bool afterCommit)
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            string? workerConnection=null;await using var worker=await CreateWorkerAsync(capture: value=>workerConnection=value);
            var workerRole=new NpgsqlConnectionStringBuilder(workerConnection!).Username!; var request=Guid.NewGuid(); var calls=0;
            var result=await LoseCommitReplyAsync(workerConnection!,workerRole,"integration.direct_credential_bindings",null,afterCommit,
                db=>new DirectCredentialProvisioner(database,db,(_,_,_)=>{ calls++;return store; },key).SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default),
                async ()=>Equals(1L,await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,connection)));
            Assert.Equal(1,calls); Assert.NotNull(result.OperationId);
            Assert.Equal(afterCommit ? "published" : "unknown",result.State);
            if (!afterCommit)
            {
                await Sql("UPDATE integration.direct_credential_operations SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND connection_id=$2 AND id=$3",tenant,connection,result.OperationId!.Value);
                var recovery=new DirectCredentialProvisioner(worker,worker,(_,_,_)=>store,key);
                var reconciled=await recovery.ReconcileAsync(tenant,connection,result.OperationId.Value,default);
                Assert.Equal("published",reconciled.State);
            }
            using var op=bao.CreateOperatorClient();
            var stored=await op.GetFromJsonAsync<JsonElement>($"v1/secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{result.OperationId!.Value:D}");
            Assert.Equal(1,stored.GetProperty("data").GetProperty("metadata").GetProperty("version").GetInt32());
            Assert.Equal(1L,await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,connection));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokeCommitLossResolvesOrSafelyReplaysWithoutDuplicateAudit(bool afterCommit)
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var save=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            Assert.Equal("published",(await save.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default)).State);
            var request=Guid.NewGuid();
            var result=await LoseCommitReplyAsync(postgres.ApplicationConnectionString,postgres.ApplicationRole,"integration.direct_credential_operations","NEW.operation_kind='revoke'",afterCommit,
                db=>new DirectCredentialRevocation(db).RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",request,2,default),
                async ()=>Equals(1L,await Sql("SELECT count(*) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND idempotency_key=$3",tenant,connection,request)));
            Assert.Equal(afterCommit ? "revoked" : "unknown",result.State);
            if (afterCommit) Assert.NotNull(result.OperationId); else Assert.Null(result.OperationId);
            var retry=await new DirectCredentialRevocation(database).RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",request,2,default);
            Assert.Equal("revoked",retry.State);
            if (afterCommit) Assert.Equal(result.OperationId,retry.OperationId);
            Assert.Equal(1L,await Sql("SELECT count(*) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND idempotency_key=$3",tenant,connection,request));
            Assert.Equal(1L,await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='connection.credential_revoked'",tenant,connection));
        }
    }

    [Fact]
    public async Task RecoveryPublishLostCommitAckResolvesWithWorkerRoleOnly()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            string? workerConnection=null;await using var worker=await CreateWorkerAsync(capture:value=>workerConnection=value);
            var first=new DirectCredentialProvisioner(database,worker,(_,_,_)=>new LoseFirstWriteReply(store),key);
            var pending=await first.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("retry_required",pending.State);var role=new NpgsqlConnectionStringBuilder(workerConnection!).Username!;
            var recovered=await LoseCommitReplyAsync(workerConnection!,role,"integration.direct_credential_bindings",null,true,
                db=>new DirectCredentialProvisioner(db,db,(_,_,_)=>store,key).ReconcileAsync(tenant,connection,pending.OperationId!.Value,default),
                async ()=>Equals(1L,await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,connection)));
            Assert.Equal("published",recovered.State); Assert.Equal(pending.OperationId,recovered.OperationId);
            using var op=bao.CreateOperatorClient();
            var stored=await op.GetFromJsonAsync<JsonElement>($"v1/secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{pending.OperationId!.Value:D}");
            Assert.Equal(1,stored.GetProperty("data").GetProperty("metadata").GetProperty("version").GetInt32());
        }
    }

    [Fact]
    public async Task CommitOutcomeLookupDoesNotRevealOperationAfterAuthorizationLoss()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync(); var calls=0; var request=Guid.NewGuid();
            var result=await LoseCommitReplyAsync(postgres.ApplicationConnectionString,postgres.ApplicationRole,"integration.direct_credential_operations","NEW.operation_kind='write'",true,
                db=>new DirectCredentialProvisioner(db,worker,(_,_,_)=>{ calls++;return store; },key).SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",request,1,value,default),
                async ()=>
                {
                    if (!Equals(1L,await Sql("SELECT count(*) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND idempotency_key=$3",tenant,connection,request))) return false;
                    await Sql("UPDATE platform.memberships SET role='agent' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                    return true;
                });
            Assert.Equal("unknown",result.State); Assert.Null(result.OperationId); Assert.Equal(0,calls);
        }
    }

    [Fact]
    public async Task PublishCommitOutcomeLookupDoesNotRevealOperationAfterAuthorizationLoss()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            string? workerConnection=null; await using var worker=await CreateWorkerAsync(capture:value=>workerConnection=value);
            var role=new NpgsqlConnectionStringBuilder(workerConnection!).Username!;var calls=0;
            var result=await LoseCommitReplyAsync(workerConnection!,role,"integration.direct_credential_bindings",null,true,
                db=>new DirectCredentialProvisioner(database,db,(_,_,_)=>{ calls++;return store; },key).SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default),
                async ()=>
                {
                    if (!Equals(1L,await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,connection))) return false;
                    await Sql("UPDATE platform.memberships SET role='agent' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                    return true;
                });
            Assert.Equal("unknown",result.State);Assert.Null(result.OperationId);Assert.Equal(1,calls);
        }
    }

}

public sealed class HistoricalDirectSecretRollbackTests() : DirectSecretIntegrationFixture("20261201069000_DirectInboxStorage")
{
    private async Task<(Guid Connection, OpenBaoIdentity Identity)> DirectSetupAsync()
    {
        var connection = (Guid)(await Sql("SELECT platform.create_direct_connection($1,'Trading','https://example.test','issuer','subject','test')", tenant))!;
        using var admin = bao.CreateOperatorClient();
        using (var policy = await admin.PostAsJsonAsync("v1/sys/policies/acl/direct-writer", new { policy =
            $"path \"secret/data/direct/{tenant:D}/{connection:D}/*\" {{ capabilities = [\"read\",\"create\"] }}" })) policy.EnsureSuccessStatusCode();
        using (var role = await admin.PostAsJsonAsync("v1/auth/approle/role/direct-writer", new { token_policies="direct-writer",token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300 })) role.EnsureSuccessStatusCode();
        var roleId = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/direct-writer/role-id");
        using var wrap = new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/direct-writer/secret-id");
        wrap.Headers.Add("X-Vault-Wrap-TTL","5m");
        using var response = await admin.SendAsync(wrap); response.EnsureSuccessStatusCode();
        var wrapped=await response.Content.ReadFromJsonAsync<JsonElement>();
        return (connection,new OpenBaoIdentity(bao.Address,bao.Authority,"direct-writer",roleId.GetProperty("data").GetProperty("role_id").GetString()!,wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!));
    }

    private async Task<NpgsqlDataSource> CreateWorkerAsync()
    {
        var login = "historical_worker_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(postgres.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO {PostgresFixture.Quote(login)}", admin);
            await command.ExecuteNonQueryAsync();
        }
        await using (var owner = new NpgsqlConnection(postgres.MigrationConnectionString))
        {
            await owner.OpenAsync(); var role = PostgresFixture.Quote(login);
            await using var command = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA platform TO {role};
                GRANT EXECUTE ON FUNCTION platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid),
                    platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text),
                    platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid) TO {role};
                """, owner);
            await command.ExecuteNonQueryAsync();
        }
        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Username = login, Password = password }.ConnectionString);
    }

    [Fact]
    public async Task DowngradeWithPublishedSecretNeverDropsBinding()
    {
        var (connection, identity)=await DirectSetupAsync(); using(identity)
        {
            var direct=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>direct,key);
            var result=await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default);
            Assert.Equal("published",result.State);
            await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString);await owner.OpenAsync();
            var options=new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Platform.Infrastructure.Persistence.PlatformDbContext>()
                .UseNpgsql(owner,p=>p.MigrationsHistoryTable(Platform.Infrastructure.Persistence.PlatformDbContext.HistoryTable,Platform.Infrastructure.Persistence.PlatformDbContext.HistorySchema)).Options;
            await using var context=new Platform.Infrastructure.Persistence.PlatformDbContext(options);
            var migrator=context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync("20261201053000_DirectCredentialGrantAuthority"));
            Assert.Equal("DIRECT_CREDENTIAL_ROLLBACK_UNSAFE",error.MessageText);
            Assert.Equal(PostgresErrorCodes.CheckViolation,error.SqlState);
            Assert.Contains("20261201054000_DirectCredentialPublication",await context.Database.GetAppliedMigrationsAsync());
            Assert.True((long)(await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,connection))! > 0);
        }
    }

    [Fact]
    public async Task RollbackCannotDiscardRetiredCredentialHistory()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            Assert.Equal("published",(await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default)).State);
            Assert.Equal("published",(await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),default)).State);
            await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString); await owner.OpenAsync();
            var options=new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Platform.Infrastructure.Persistence.PlatformDbContext>()
                .UseNpgsql(owner,p=>p.MigrationsHistoryTable(Platform.Infrastructure.Persistence.PlatformDbContext.HistoryTable,Platform.Infrastructure.Persistence.PlatformDbContext.HistorySchema)).Options;
            await using var context=new Platform.Infrastructure.Persistence.PlatformDbContext(options);
            var error=await Assert.ThrowsAsync<PostgresException>(()=>context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync("20261201054000_DirectCredentialPublication"));
            Assert.Equal("DIRECT_CREDENTIAL_RETIREMENT_ROLLBACK_UNSAFE",error.MessageText);
            Assert.Equal(PostgresErrorCodes.CheckViolation,error.SqlState);
            Assert.Contains("20261201055000_DirectCredentialRetirement",await context.Database.GetAppliedMigrationsAsync());
            Assert.True((long)(await Sql("SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='revoked'",tenant,connection))! > 0);
        }
    }


    [Fact]
    public async Task RevocationLedgerBlocksUnsafeRollback()
    {
        var (connection,identity)=await DirectSetupAsync(); using(identity)
        {
            var store=new OpenBaoDirectSecretStore(identity,tenant,connection,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance);
            await using var worker=await CreateWorkerAsync();
            var service=new DirectCredentialProvisioner(database,worker,(_,_,_)=>store,key);
            Assert.Equal("published",(await service.SaveAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),1,value,default)).State);
            Assert.Equal("revoked",(await new DirectCredentialRevocation(database).RevokeAsync("issuer","subject",tenant,connection,"inbound-hmac",Guid.NewGuid(),2,default)).State);
            await using var owner=new NpgsqlConnection(postgres.MigrationConnectionString); await owner.OpenAsync();
            var options=new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Platform.Infrastructure.Persistence.PlatformDbContext>()
                .UseNpgsql(owner,p=>p.MigrationsHistoryTable(Platform.Infrastructure.Persistence.PlatformDbContext.HistoryTable,Platform.Infrastructure.Persistence.PlatformDbContext.HistorySchema)).Options;
            await using var context=new Platform.Infrastructure.Persistence.PlatformDbContext(options);
            var error=await Assert.ThrowsAsync<PostgresException>(()=>context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync("20261201055000_DirectCredentialRetirement"));
            Assert.Equal("DIRECT_CREDENTIAL_REVOCATION_ROLLBACK_UNSAFE",error.MessageText);
            Assert.Equal(PostgresErrorCodes.CheckViolation,error.SqlState);
            Assert.Contains("20261201056000_DirectCredentialRevocation",await context.Database.GetAppliedMigrationsAsync());
            Assert.True((long)(await Sql("SELECT count(*) FROM integration.direct_credential_operations WHERE tenant_id=$1 AND connection_id=$2 AND operation_kind='revoke'",tenant,connection))! > 0);
        }
    }

}
