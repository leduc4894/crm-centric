using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed partial class InstallationChallengeWorkerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outbound_proof_and_revocation_do_not_deadlock(bool revokeFirst)
    {
        await ApproveAsync();
        await using var receiver = SignedReceiver(() => Task.CompletedTask);
        await receiver.StartAsync();
        await using var dispatch = await WorkerLogin();
        Assert.Equal("INSTALLATION_ACTIVATED", (await new InstallationChallengeWorker(dispatch, receiver.Policy(privateOrigin: true))
            .ProcessAsync(tenant, default)).Reason);
        var registration = Guid.NewGuid(); var issuer = Guid.NewGuid();
        await AllowOutboundStorageAsync(tenant, installation);
        var staged = await Service().ProvisionAsync("issuer", "subject", tenant, installation,
            SecretDirection.Outbound, registration, value, default);
        Assert.Equal("pending", staged.State);
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')", issuer);
        await Sql("""
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key)
            VALUES($1,$2,$3,'panel',$4,'race-client','demo',ARRAY['demo.panel.read'],$5)
            """, registration, tenant, installation, issuer, key);
        var settings = await OutboundProofLoginAsync();
        await using var proof = new NpgsqlConnection(settings.ConnectionString);
        await using var owner = new NpgsqlConnection(postgres.MigrationConnectionString);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await proof.OpenAsync(); await owner.OpenAsync(); await observer.OpenAsync();
        await using var proofTx = await proof.BeginTransactionAsync();
        await using var ownerTx = await owner.BeginTransactionAsync();
        await using (var selector = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, ownerTx))
        { selector.Parameters.AddWithValue(tenant.ToString()); await selector.ExecuteScalarAsync(); }
        await using var lockBinding = new NpgsqlCommand("SELECT reference_id FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2 FOR UPDATE", owner, ownerTx);
        lockBinding.Parameters.AddWithValue(tenant); lockBinding.Parameters.AddWithValue(registration);
        await using var revoke = new NpgsqlCommand("UPDATE integration.credential_bindings SET status='revoked',revoked_at=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2", owner, ownerTx);
        revoke.Parameters.AddWithValue(tenant); revoke.Parameters.AddWithValue(registration);
        await using var claim = new NpgsqlCommand("SELECT fence FROM platform.outbound_proof_attempt($1,$2,$3,$4)", proof, proofTx);
        foreach (var p in new object[] { tenant, installation, registration, Guid.NewGuid() }) claim.Parameters.AddWithValue(p);
        if (revokeFirst)
        {
            Assert.NotNull(await lockBinding.ExecuteScalarAsync());
            var attempt = claim.ExecuteScalarAsync();
            await WaitForLock(proof.ProcessID);
            Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
            await ownerTx.CommitAsync();
            Assert.Null(await attempt.WaitAsync(TimeSpan.FromSeconds(15)));
            await proofTx.CommitAsync();
        }
        else
        {
            Assert.IsType<Guid>(await claim.ExecuteScalarAsync());
            var update = revoke.ExecuteNonQueryAsync();
            await WaitForLock(owner.ProcessID);
            await proofTx.CommitAsync();
            Assert.Equal(1, await update.WaitAsync(TimeSpan.FromSeconds(15)));
            await ownerTx.CommitAsync();
        }
        Assert.Equal(true, await Sql("SELECT disabled FROM integration.outbound_registrations WHERE id=$1", registration));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM integration.outbound_retirements WHERE registration_id=$1", registration));

        async Task WaitForLock(int pid)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var cmd = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid=$1 AND wait_event_type='Lock')", observer);
            cmd.Parameters.AddWithValue(pid);
            while (await cmd.ExecuteScalarAsync(deadline.Token) is not true) await Task.Delay(20, deadline.Token);
        }
    }
}

public sealed partial class InstallationChallengeWorkerTests
{
    [Theory]
    [InlineData("eligible", true)]
    [InlineData("metadata", true)]
    [InlineData("eligible", false)]
    [InlineData("metadata", false)]
    public async Task Outbound_read_and_revocation_do_not_deadlock(string kind, bool revokeFirst)
    {
        await ApproveAsync();
        await using var receiver = SignedReceiver(() => Task.CompletedTask);
        await receiver.StartAsync();
        await using var dispatch = await WorkerLogin();
        Assert.Equal("INSTALLATION_ACTIVATED", (await new InstallationChallengeWorker(dispatch, receiver.Policy(privateOrigin: true))
            .ProcessAsync(tenant, default)).Reason);
        var registration = Guid.NewGuid(); var issuer = Guid.NewGuid();
        await AllowOutboundStorageAsync(tenant, installation);
        var staged = await Service().ProvisionAsync("issuer", "subject", tenant, installation,
            SecretDirection.Outbound, registration, value, default);
        Assert.Equal("pending", staged.State);
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')", issuer);
        await Sql("""
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key)
            VALUES($1,$2,$3,'panel',$4,'read-race-client','demo',ARRAY['demo.panel.read'],$5)
            """, registration, tenant, installation, issuer, key);
        var reference = Assert.IsType<Guid>(await Sql("SELECT reference_id FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2", tenant, registration));
        await Sql("""
            INSERT INTO integration.outbound_proofs(tenant_id,installation_id,registration_id,fence,nonce,issued_at,expires_at,
                installation_revision,reference_id,receipt_digest,verified_by,correlation_id,verified_at,observed_token_exp)
            SELECT $1,$2,$3,gen_random_uuid(),$4,clock_timestamp(),clock_timestamp()+interval '5 minutes',
                revision,$5,$4,current_user,gen_random_uuid(),clock_timestamp(),extract(epoch FROM clock_timestamp()+interval '5 minutes')::bigint
            FROM integration.installations WHERE tenant_id=$1 AND id=$2
            """, tenant, installation, registration, key, reference);
        await Sql("UPDATE integration.credential_bindings SET status='active' WHERE tenant_id=$1 AND operation_id=$2", tenant, registration);
        await using var reader = new NpgsqlConnection(postgres.ApplicationConnectionString);
        await using var owner = new NpgsqlConnection(postgres.MigrationConnectionString);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await reader.OpenAsync(); await owner.OpenAsync(); await observer.OpenAsync();
        await using var readerTx = await reader.BeginTransactionAsync();
        await using (var selector = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", reader, readerTx))
        { selector.Parameters.AddWithValue(tenant.ToString()); await selector.ExecuteScalarAsync(); }
        await using var ownerTx = await owner.BeginTransactionAsync();
        await using (var selector = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, ownerTx))
        { selector.Parameters.AddWithValue(tenant.ToString()); await selector.ExecuteScalarAsync(); }
        await using var lockBinding = new NpgsqlCommand("SELECT reference_id FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2 FOR UPDATE", owner, ownerTx);
        lockBinding.Parameters.AddWithValue(tenant); lockBinding.Parameters.AddWithValue(registration);
        await using var revoke = new NpgsqlCommand("UPDATE integration.credential_bindings SET status='revoked',revoked_at=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2", owner, ownerTx);
        revoke.Parameters.AddWithValue(tenant); revoke.Parameters.AddWithValue(registration);
        var readSql = kind == "eligible" ? "SELECT direction FROM platform.eligible_secret($1,$2,$3,'issuer','subject')" :
            "SELECT status FROM platform.read_secret_binding($1,$2,$3,'issuer','subject')";
        await using var read = new NpgsqlCommand(readSql, reader, readerTx);
        read.Parameters.AddWithValue(tenant); read.Parameters.AddWithValue(installation); read.Parameters.AddWithValue(reference);
        if (revokeFirst)
        {
            Assert.NotNull(await lockBinding.ExecuteScalarAsync());
            var pending = read.ExecuteScalarAsync();
            await WaitForLock(reader.ProcessID);
            Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
            await ownerTx.CommitAsync();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(15));
            if (kind == "eligible") Assert.Null(result); else Assert.Equal("revoked", result);
            await readerTx.CommitAsync();
        }
        else
        {
            Assert.Equal(kind == "eligible" ? "outbound" : "active", await read.ExecuteScalarAsync());
            var pending = revoke.ExecuteNonQueryAsync();
            await WaitForLock(owner.ProcessID);
            await readerTx.CommitAsync();
            Assert.Equal(1, await pending.WaitAsync(TimeSpan.FromSeconds(15)));
            await ownerTx.CommitAsync();
        }
        async Task WaitForLock(int pid)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var cmd = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid=$1 AND wait_event_type='Lock')", observer);
            cmd.Parameters.AddWithValue(pid);
            while (await cmd.ExecuteScalarAsync(deadline.Token) is not true) await Task.Delay(20, deadline.Token);
        }
    }
}

public sealed partial class InstallationChallengeWorkerTests
{
    [Fact]
    public async Task Read_does_not_cross_missing_binding_into_a_new_snapshot()
    {
        const long barrier = 77381921;
        const string needle = "PERFORM FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=r FOR SHARE OF b;";
        var definition = Assert.IsType<string>(await Sql("SELECT pg_get_functiondef('platform.read_secret_binding(uuid,uuid,uuid,text,text)'::regprocedure)"));
        Assert.Contains(needle, definition, StringComparison.Ordinal);
        var instrumented = definition.Replace(needle, needle + " IF pg_advisory_xact_lock(" + barrier + ") IS NULL THEN NULL; END IF;", StringComparison.Ordinal);
        await Sql(instrumented);
        var reference = Guid.NewGuid(); var nextOperation = Guid.NewGuid();
        await using var reader = new NpgsqlConnection(postgres.ApplicationConnectionString);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await reader.OpenAsync(); await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_lock(" + barrier + ")");
        await using var tx = await reader.BeginTransactionAsync();
        await using (var selector = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", reader, tx))
        { selector.Parameters.AddWithValue(tenant.ToString()); await selector.ExecuteScalarAsync(); }
        await using var query = new NpgsqlCommand("SELECT status FROM platform.read_secret_binding($1,$2,$3,'issuer','subject')", reader, tx);
        query.Parameters.AddWithValue(tenant); query.Parameters.AddWithValue(installation); query.Parameters.AddWithValue(reference);
        var pending = query.ExecuteScalarAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var wait = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid=$1 AND wait_event_type='Lock')", observer);
        wait.Parameters.AddWithValue(reader.ProcessID);
        while (await wait.ExecuteScalarAsync(deadline.Token) is not true) await Task.Delay(20, deadline.Token);
        await Sql("""
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,reference_id,direction,key_id,status,operation_id,payload_mac)
            VALUES($1,$2,$3,'outbound','concurrent-binding','pending',$4,$5)
            """, tenant, installation, reference, nextOperation, key);
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_unlock(" + barrier + ")");
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
        await tx.CommitAsync();
    }
}
