using Npgsql;
using System.Runtime.ExceptionServices;

namespace Platform.Infrastructure.Integration;

// Internal primitive. The caller must use a cancellation-cooperative operation.
internal static class InstallationLeaseHeartbeat
{
    internal static async Task RunAsync(NpgsqlDataSource source, Guid tenant, Guid work, long token, Guid correlation,
        TimeSpan interval, Func<CancellationToken, Task> process, CancellationToken ct, TimeSpan? heartbeatTimeout = null, bool schemaWork = false)
    {
        if (interval <= TimeSpan.Zero || interval > TimeSpan.FromSeconds(20)) throw new ArgumentOutOfRangeException(nameof(interval));
        var timeout = heartbeatTimeout ?? TimeSpan.FromSeconds(10);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(heartbeatTimeout));
        if (correlation == Guid.Empty) correlation = Guid.NewGuid();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Renew()
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                deadline.CancelAfter(timeout);
                await using var connection = await source.OpenConnectionAsync(deadline.Token);
                var sql = schemaWork ? "SELECT platform.heartbeat_installation_schema_work(@tenant,@work,@token)" : "SELECT platform.heartbeat_installation_work(@tenant,@work,@token)";
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("tenant", tenant); command.Parameters.AddWithValue("work", work); command.Parameters.AddWithValue("token", token);
                if (await command.ExecuteScalarAsync(deadline.Token) is not true)
                    throw new BootstrapProcessingException("INSTALL_LEASE_LOST", correlation, new InvalidOperationException("lease unavailable"));
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
            catch (BootstrapProcessingException) { throw; }
            catch (Exception ex) { throw new BootstrapProcessingException("INSTALL_LEASE_UNAVAILABLE", correlation, ex); }
        }
        async Task Monitor()
        {
            while (true) { await Task.Delay(interval, linked.Token); await Renew(); }
        }
        await Renew();
        var operation = process(linked.Token);
        var heartbeat = Monitor();
        await Task.WhenAny(operation, heartbeat);
        linked.Cancel();
        Exception? operationFailure = null, heartbeatFailure = null;
        try { await operation; } catch (Exception ex) { operationFailure = ex; }
        try { await heartbeat; } catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex) { heartbeatFailure = ex; }
        if (operationFailure is BootstrapProcessingException { Reason: "INSTALL_COMMIT_UNKNOWN" }) ExceptionDispatchInfo.Capture(operationFailure).Throw();
        if (heartbeatFailure is not null) ExceptionDispatchInfo.Capture(heartbeatFailure).Throw();
        if (operationFailure is not null) ExceptionDispatchInfo.Capture(operationFailure).Throw();
    }
}
