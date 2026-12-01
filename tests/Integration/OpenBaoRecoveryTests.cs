using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class OpenBaoRecoveryTests : SecretStoreIntegrationFixture
{
    private async Task<SecretReference> ActiveReference()
    {
        Assert.Equal("active", (await Provision(Service())).State);
        return SecretReference.Restore(Assert.IsType<Guid>(
            await Sql("SELECT reference_id FROM integration.credential_bindings WHERE operation_id=$1", operation)));
    }

    [Fact]
    public async Task SnapshotRestoreRequiresUnsealAndRetainsReferences()
    {
        var reference = await ActiveReference();
        var snapshot = await bao.SnapshotAsync();
        try
        {
            await using var target = await bao.RestoreToIsolatedTargetAsync(snapshot);
            using var client = target.CreateOperatorClient();
            var path = $"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}";
            using var denied = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, denied.StatusCode);
            await target.UnsealAsync();
            var document = await client.GetFromJsonAsync<JsonElement>(path);
            var data = document.GetProperty("data").GetProperty("data");
            Assert.Equal(operation, data.GetProperty("operation_id").GetGuid());
            Assert.True(CryptographicOperations.FixedTimeEquals(value, data.GetProperty("value").GetBytesFromBase64()));
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    [Fact]
    public async Task RestoreBeforeRevocationQuarantinesCredential()
    {
        var reference = await ActiveReference();
        async Task Pg(params string[] args)
        {
            var result = await ContainerImages.Docker(false, ["exec", "-u", "postgres", postgres.Container.Id, .. args]);
            Assert.Equal(0, result.ExitCode);
        }

        await Pg("sh", "-c", "umask 077 && exec pg_dump -Fc -f /dev/shm/recovery.dump \"$1\"", "pg_dump", postgres.DatabaseName);
        var snapshot = await bao.SnapshotAsync();
        OpenBaoFixture target;
        try { target = await bao.RestoreToIsolatedTargetAsync(snapshot); }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
        await using var restoredBao = target;
        await restoredBao.UnsealAsync();
        var lifecycle = new SecretLifecycle(database, Store, Service());
        var revoked = await lifecycle.RevokeAsync("issuer", "subject", tenant, installation, reference, default);
        Assert.Equal("revoked", revoked.State);
        Assert.Equal(reference.Id, await Sql("SELECT target_id FROM audit.entries WHERE action='secret.binding.revoked' AND correlation_id=$1", revoked.CorrelationId.ToString()));
        await Pg("createdb", "recovery");
        await Pg("pg_restore", "--exit-on-error", "-d", "recovery", "/dev/shm/recovery.dump");
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = "recovery" };
        await using var restored = new NpgsqlConnection(connectionString.ConnectionString);
        await restored.OpenAsync();
        async Task<object?> Query(string sql, params object[] parameters)
        {
            await using var cmd = new NpgsqlCommand(sql, restored);
            foreach (var parameter in parameters) cmd.Parameters.Add(new NpgsqlParameter { Value = parameter });
            return await cmd.ExecuteScalarAsync();
        }
        Assert.Equal("active", await Query("SELECT status FROM integration.credential_bindings"));
        using var operatorClient = restoredBao.CreateOperatorClient();
        var data = await operatorClient.GetFromJsonAsync<JsonElement>(
            $"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}");
        Assert.Equal(operation, data.GetProperty("data").GetProperty("data").GetProperty("operation_id").GetGuid());
        var quarantine = await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/openbao/quarantine-restored-bindings.sql"));
        await Query(quarantine);
        await Query(quarantine);
        Assert.Equal("quarantined", await Query("SELECT status FROM integration.credential_bindings"));
        Assert.Equal(1L, await Query("SELECT count(*) FROM audit.entries WHERE action='secret.binding.quarantined'"));
        connectionString = new(postgres.ApplicationConnectionString) { Database = "recovery" };
        await using var app = NpgsqlDataSource.Create(connectionString.ConnectionString);
        var reader = new SecretLifecycle(app, (_, _, _) => throw new InvalidOperationException("Quarantined read reached the store"), Service());
        Assert.Equal("CREDENTIAL_INELIGIBLE", (await reader.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Reason);
        await using var transaction = await restored.BeginTransactionAsync();
        await Query("SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(true, await Query("SELECT platform.recover_secret($1,$2,$3,true,$4)",
            tenant, installation, reference.Id, revoked.CorrelationId));
        await transaction.CommitAsync();
        Assert.Equal("revoked", await Query("SELECT status FROM integration.credential_bindings"));
    }

    [Fact]
    public async Task LostUnlockMaterialFailsClosed()
    {
        var reference = await ActiveReference();
        var snapshot = await bao.SnapshotAsync();
        try
        {
            await using var target = await bao.RestoreToIsolatedTargetAsync(snapshot, retainQuorum: false);
            await target.UnsealAsync();
            using var client = target.CreateOperatorClient();
            using var read = await client.GetAsync($"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    [Fact]
    public async Task SecretStoreUnavailableDoesNotExposeSecrets()
    {
        var reference = await ActiveReference();
        await bao.SealAsync();
        var result = await Store(tenant, installation, SecretDirection.Inbound).ReadAsync(reference, default);
        Assert.Equal(SecretStatus.Unavailable, result.Status);
        Assert.True(result.Value.IsEmpty);
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        await bao.AssertCleanRuntimeEvidenceAsync(Convert.ToBase64String(value));
    }
}
