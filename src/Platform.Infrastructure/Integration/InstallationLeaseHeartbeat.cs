using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal primitive. The caller must use a cancellation-cooperative operation.
internal static class InstallationLeaseHeartbeat
{
    internal static async Task RunAsync(NpgsqlDataSource source, Guid tenant, Guid work, long token, Guid correlation,
        TimeSpan interval, Func<CancellationToken, Task> process, CancellationToken ct)
    {
        if (interval <= TimeSpan.Zero || interval > TimeSpan.FromSeconds(20)) throw new ArgumentOutOfRangeException(nameof(interval));
        if (correlation == Guid.Empty) correlation = Guid.NewGuid();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Monitor()
        {
            while (true)
            {
                await Task.Delay(interval, linked.Token);
                try
                {
                    await using var connection = await source.OpenConnectionAsync(linked.Token);
                    await using var command = new NpgsqlCommand("SELECT platform.heartbeat_installation_work(@tenant,@work,@token)", connection);
                    command.Parameters.AddWithValue("tenant", tenant); command.Parameters.AddWithValue("work", work); command.Parameters.AddWithValue("token", token);
                    if (await command.ExecuteScalarAsync(linked.Token) is not true)
                        throw new BootstrapProcessingException("INSTALL_LEASE_LOST", correlation, new InvalidOperationException("lease unavailable"));
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
                catch (BootstrapProcessingException) { throw; }
                catch (Exception ex) { throw new BootstrapProcessingException("INSTALL_LEASE_UNAVAILABLE", correlation, ex); }
            }
        }
        var operation = process(linked.Token);
        var heartbeat = Monitor();
        var completed = await Task.WhenAny(operation, heartbeat);
        if (completed == heartbeat)
        {
            linked.Cancel();
            try { await operation; } catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            await heartbeat;
        }
        linked.Cancel();
        try { await heartbeat; } catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        await operation;
    }
}
