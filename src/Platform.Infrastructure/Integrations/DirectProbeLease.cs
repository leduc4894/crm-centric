using Npgsql;

namespace Platform.Infrastructure.Integrations;

// A dedicated non-pooled session owns the shared advisory lock. No transaction is kept open.
public sealed class DirectProbeLease : IAsyncDisposable
{
    private readonly NpgsqlConnection connection;
    private readonly Guid tenant, target;
    private bool disposed;
    private DirectProbeLease(NpgsqlConnection connection,Guid tenant,Guid target) =>
        (this.connection,this.tenant,this.target)=(connection,tenant,target);

    public static async Task<DirectProbeLease> AcquireAsync(string connectionString,Guid tenant,Guid target,CancellationToken ct)
    {
        if (tenant==Guid.Empty || target==Guid.Empty) throw new ArgumentException("DIRECT_PROBE_LEASE_INVALID");
        var options=new NpgsqlConnectionStringBuilder(connectionString) { Pooling=false };
        var connection=new NpgsqlConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var command=LockCommand(connection,tenant,target,false);
            await command.ExecuteNonQueryAsync(ct);
            return new(connection,tenant,target);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed=true;
        try
        {
            await using var command=LockCommand(connection,tenant,target,true);
            if (await command.ExecuteScalarAsync() is not true) throw new InvalidOperationException("DIRECT_PROBE_LEASE_RELEASE_FAILED");
        }
        finally { await connection.DisposeAsync(); }
    }


    public async Task EnsureActiveAsync(CancellationToken ct)
    {
        if (disposed) throw new InvalidOperationException("DIRECT_PROBE_LEASE_CLOSED");
        await using var command=new NpgsqlCommand("SELECT 1",connection) { CommandTimeout=5 };
        if (await command.ExecuteScalarAsync(ct) is not 1) throw new InvalidOperationException("DIRECT_PROBE_LEASE_CLOSED");
    }

    private static NpgsqlCommand LockCommand(NpgsqlConnection connection,Guid tenant,Guid target,bool release)
    {
        var function=release ? "pg_advisory_unlock_shared" : "pg_advisory_lock_shared";
        var command=new NpgsqlCommand($"SELECT {function}(hashtextextended($1::text||':'||$2::text,429112))",connection) { CommandTimeout=5 };
        command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(target);
        return command;
    }
}
