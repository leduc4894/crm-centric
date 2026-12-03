using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed partial class InstallationChallengeWorkerTests
{
    [Fact]
    public async Task Outbound_candidate_requires_current_attempt_and_rechecks_revocation()
    {
        await ApproveAsync();
        await using var receiver = SignedReceiver(() => Task.CompletedTask);
        await receiver.StartAsync();
        await using var dispatch = await WorkerLogin();
        Assert.Equal("INSTALLATION_ACTIVATED", (await new InstallationChallengeWorker(dispatch, receiver.Policy(privateOrigin: true))
            .ProcessAsync(tenant, default)).Reason);
        var registration = Guid.NewGuid();
        var issuer = Guid.NewGuid();
        await AllowOutboundStorageAsync(tenant, installation);
        var result = await Service()
            .ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Outbound, registration, value, default);
        Assert.Equal("pending", result.State);
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')", issuer);
        await Sql("""
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key)
            VALUES($1,$2,$3,'panel',$4,'candidate','demo',ARRAY['demo.panel.read'],$5)
            """, registration, tenant, installation, issuer, key);
        var settings = await OutboundProofLoginAsync();
        await using var proof = new NpgsqlConnection(settings.ConnectionString);
        await proof.OpenAsync();
        async Task<object?> Call(string sql, params object[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, proof);
            foreach (var p in parameters) command.Parameters.Add(new NpgsqlParameter { Value = p });
            return await command.ExecuteScalarAsync();
        }
        var fence = Assert.IsType<Guid>(await Call("SELECT fence FROM platform.outbound_proof_attempt($1,$2,$3,$4)",
            tenant, installation, registration, Guid.NewGuid()));
        Assert.Null(await Call("SELECT fence FROM platform.outbound_proof_attempt($1,$2,$3,$4)", tenant, installation, registration, Guid.NewGuid()));
        const string record = "SELECT platform.record_outbound_token_expiry($1,$2,$3,$4,$5)";
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        Assert.Equal(false, await Call(record, Guid.NewGuid(), installation, registration, fence, expiry));
        Assert.Equal(false, await Call(record, tenant, installation, registration, Guid.NewGuid(), expiry));
        Assert.Equal(false, await Call(record, tenant, installation, registration, fence, 1L));
        var absent = await Assert.ThrowsAsync<PostgresException>(() => Call(
            "SELECT platform.finish_outbound_proof($1,$2,$3,$4,$5,$6)",
            tenant, installation, registration, fence, key, Guid.NewGuid()));
        Assert.Equal("OUTBOUND_PROOF_STALE", absent.MessageText);
        Assert.Equal(true, await Call(record, tenant, installation, registration, fence, expiry));
        Assert.Equal(true, await Call(record, tenant, installation, registration, fence, expiry));
        Assert.Equal(false, await Call(record, tenant, installation, registration, fence, expiry + 1));
        // Simulate time passing between recording the issuer token and finishing proof.
        await Sql("UPDATE integration.outbound_proofs SET observed_token_exp=1 WHERE fence=$1", fence);
        var expired = await Assert.ThrowsAsync<PostgresException>(() => Call(
            "SELECT platform.finish_outbound_proof($1,$2,$3,$4,$5,$6)",
            tenant, installation, registration, fence, key, Guid.NewGuid()));
        Assert.Equal("OUTBOUND_PROOF_STALE", expired.MessageText);
        Assert.Equal("pending", await Sql("SELECT status FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2", tenant, registration));
        await Sql("UPDATE integration.outbound_proofs SET observed_token_exp=$2 WHERE fence=$1", fence, expiry);
        await using var application = new NpgsqlConnection(postgres.ApplicationConnectionString);
        await application.OpenAsync();
        await using var unauthorized = new NpgsqlCommand(record, application);
        foreach (var v in new object[] { tenant, installation, registration, fence, expiry })
            unauthorized.Parameters.Add(new NpgsqlParameter { Value = v });
        var denial = await Assert.ThrowsAsync<PostgresException>(() => unauthorized.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denial.SqlState);
        Assert.Equal("OUTBOUND_PROOF_STALE", await Call("SELECT platform.finish_outbound_proof($1,$2,$3,$4,$5,$6)",
            tenant, installation, registration, Guid.NewGuid(), key, Guid.NewGuid()));
        await Sql("UPDATE integration.outbound_issuers SET enabled=false WHERE id=$1", issuer);
        Assert.Equal("OUTBOUND_PROOF_STALE", await Call("SELECT platform.finish_outbound_proof($1,$2,$3,$4,$5,$6)",
            tenant, installation, registration, fence, key, Guid.NewGuid()));
        await Sql("UPDATE integration.outbound_issuers SET enabled=true WHERE id=$1", issuer);
        Assert.Equal("OUTBOUND_PROOF_STALE", await Call("SELECT platform.finish_outbound_proof($1,$2,$3,$4,$5,$6)",
            tenant, installation, registration, fence, key, Guid.NewGuid()));
        var mutation = await Assert.ThrowsAsync<PostgresException>(() => Sql("UPDATE integration.outbound_registrations SET audience='other' WHERE id=$1", registration));
        Assert.Equal("OUTBOUND_REGISTRATION_IMMUTABLE", mutation.MessageText);
        Assert.Equal("pending", await Sql("SELECT status FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2", tenant, registration));
    }
    private async Task<NpgsqlConnectionStringBuilder> OutboundProofLoginAsync()
    {
        var login = "outbound_proof_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
        { Username = login, Password = Guid.NewGuid().ToString("N"), Pooling = false };
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE {login} LOGIN PASSWORD '{settings.Password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO {login};
            GRANT USAGE ON SCHEMA platform TO {login};
            GRANT EXECUTE ON FUNCTION platform.outbound_proof_attempt(uuid,uuid,uuid,uuid),
                platform.record_outbound_token_expiry(uuid,uuid,uuid,uuid,bigint),
                platform.finish_outbound_proof(uuid,uuid,uuid,uuid,bytea,uuid), platform.outbound_proof_result(uuid,uuid,uuid) TO {login};
            """);
        await Sql("""
            INSERT INTO integration.outbound_verifiers(login_oid,login_name,tenant_id,installation_id,purpose)
            VALUES($1::regrole::oid,$1,$2,$3,'panel')
            """, login, tenant, installation);
        return settings;
    }

}
