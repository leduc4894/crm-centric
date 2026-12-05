using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration.Fixtures;

public abstract class DirectSecretIntegrationFixture(string? initialMigration = null) : IAsyncLifetime
{
    protected readonly PostgresFixture postgres = new(durableCommits: true);
    protected readonly OpenBaoFixture bao = new();
    protected readonly Guid tenant = Guid.NewGuid();
    protected readonly byte[] key = RandomNumberGenerator.GetBytes(32), value = RandomNumberGenerator.GetBytes(32);
    protected NpgsqlDataSource database = null!;
    private NpgsqlConnection owner = null!;
    private HttpClient admin = null!;

    public async Task InitializeAsync()
    {
        await postgres.InitializeAsync();
        database = NpgsqlDataSource.Create(postgres.ApplicationConnectionString);
        owner = new(postgres.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        if (initialMigration is null)
        {
            await context.Database.MigrateAsync();
            await DatabaseRoleGrants.ApplyAsync(owner, postgres.ApplicationRole, default);
        }
        else
        {
            await context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync(initialMigration);
            var role = PostgresFixture.Quote(postgres.ApplicationRole);
            await using var grant = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA platform TO {role};
                GRANT SELECT ON platform.memberships TO {role};
                GRANT EXECUTE ON FUNCTION platform.lock_verified_staff(text,text), platform.lock_active_membership(text,text,uuid),
                    platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text),
                    platform.poll_direct_credential(uuid,uuid,uuid,text,text), platform.poll_direct_credential_details(uuid,uuid,uuid,text,text),
                    platform.revoke_direct_credential(uuid,uuid,text,uuid,bigint,text,text,text) TO {role};
                """, owner);
            await grant.ExecuteNonQueryAsync();
        }
        await Sql("INSERT INTO platform.staff_bindings VALUES('issuer','subject','active','fixture')");
        await Sql("SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','test')", tenant);
        await Sql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await bao.StartAsync();
        await bao.InitializeAsync();
        await bao.UnsealAsync();
        admin = bao.CreateOperatorClient();
        await Configure("sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        await Configure("sys/auth/approle", new { type = "approle" });
    }

    private async Task Configure(string path, object body)
    {
        using var response = await admin.PostAsJsonAsync("v1/" + path, body);
        response.EnsureSuccessStatusCode();
    }

    protected async Task<object?> Sql(string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, owner);
        foreach (var v in values) command.Parameters.Add(new NpgsqlParameter { Value = v });
        return await command.ExecuteScalarAsync();
    }

    public async Task DisposeAsync()
    {
        admin?.Dispose();
        await bao.DisposeAsync();
        await owner.DisposeAsync();
        await database.DisposeAsync();
        await postgres.DisposeAsync();
    }
}
