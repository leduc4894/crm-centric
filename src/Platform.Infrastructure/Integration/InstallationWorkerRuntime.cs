using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

// Internal composition only. Do not register or grant production privileges
// until the worker process and its credential are isolated and reviewed.
internal sealed class InstallationWorkerRuntime : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly BootstrapCapabilityClient bootstrap;
    private readonly SchemaCapabilityClient schema;
    private readonly InstallationWorkerPump pump;
    private readonly ILogger logger;
    private readonly string workerRole, applicationRole;
    private int started,ready;
    // This is the last privilege-check result, not a current database health signal.
    internal bool HasPassedLatestPrivilegeCheck => Volatile.Read(ref ready)==1;

    internal InstallationWorkerRuntime(string connectionString,string applicationRole,ILogger logger)
    {
        NpgsqlDataSource? allocatedSource=null;
        BootstrapCapabilityClient? allocatedBootstrap=null;
        SchemaCapabilityClient? allocatedSchema=null;
        try
        {
            if (string.IsNullOrWhiteSpace(applicationRole)) throw new ArgumentException();
            ArgumentNullException.ThrowIfNull(logger);
            var options = new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(connectionString).ConnectionString)
            { IncludeErrorDetail=false, NoResetOnClose=false, Multiplexing=false };
            // A scan, its processor and a concurrent heartbeat can hold three source connections.
            if (options.Host.Contains(',') || (options.Pooling && options.MaxPoolSize<3)) throw new ArgumentException();
            workerRole=options.Username;
            this.applicationRole=applicationRole;
            this.logger=logger;
            var builder=new NpgsqlDataSourceBuilder(options.ConnectionString);
            builder.UseLoggerFactory(NullLoggerFactory.Instance).EnableParameterLogging(false);
            allocatedSource=builder.Build();
            allocatedBootstrap=new BootstrapCapabilityClient(options.ConnectionString,Dns.GetHostAddressesAsync);
            allocatedSchema=new SchemaCapabilityClient(options.ConnectionString,Dns.GetHostAddressesAsync);
            pump=InstallationWorkerPump.Create(allocatedSource,allocatedBootstrap,allocatedSchema,new SafeFetchClient(),logger);
            source=allocatedSource; bootstrap=allocatedBootstrap; schema=allocatedSchema;
        }
        catch (Exception error)
        {
            var failures=new List<Exception> { error };
            try { allocatedSchema?.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
            try { allocatedBootstrap?.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
            try { allocatedSource?.Dispose(); } catch (Exception cleanup) { failures.Add(cleanup); }
            throw new BootstrapProcessingException("INSTALL_WORKER_CONFIGURATION_INVALID",Guid.NewGuid(),
                failures.Count==1 ? error : new AggregateException(failures));
        }
    }

    internal async Task RunAsync(TimeSpan interval,CancellationToken ct)
    {
        if (interval<TimeSpan.FromSeconds(1) || interval>TimeSpan.FromMinutes(5))
            throw new BootstrapProcessingException("INSTALL_WORKER_CONFIGURATION_INVALID",Guid.NewGuid(),new ArgumentOutOfRangeException(nameof(interval)));
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref started,1)!=0)
            throw new BootstrapProcessingException("INSTALL_WORKER_ALREADY_STARTED",Guid.NewGuid(),new InvalidOperationException());
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Volatile.Write(ref ready,0);
                try
                {
                    await using var connection=await source.OpenConnectionAsync(ct);
                    await DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(connection,workerRole,applicationRole,ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is NpgsqlException { IsTransient: true } or TimeoutException or IOException)
                {
                    BootstrapFailureLogging.Write(logger,new BootstrapProcessingException("INSTALL_WORKER_UNAVAILABLE",Guid.NewGuid(),error));
                    await Task.Delay(interval,ct);
                    continue;
                }
                catch (Exception error)
                {
                    var reason = error is InvalidOperationException { Message: "INSTALL_WORKER_ROLE_UNSAFE" }
                        ? "INSTALL_WORKER_ROLE_UNSAFE" : "INSTALL_WORKER_UNAVAILABLE";
                    throw new BootstrapProcessingException(reason,Guid.NewGuid(),error);
                }
                Volatile.Write(ref ready,1);
                await pump.RunOnceAsync(ct);
                await Task.Delay(interval,ct);
            }
        }
        finally { Volatile.Write(ref ready,0); }
    }

    public async ValueTask DisposeAsync()
    {
        var failures=new List<Exception>();
        try { await schema.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
        try { await bootstrap.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
        try { await source.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count>0) throw new BootstrapProcessingException("INSTALL_WORKER_UNAVAILABLE",Guid.NewGuid(),new AggregateException(failures));
    }
}
