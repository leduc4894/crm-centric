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
    private readonly string workerRole, applicationRole;
    private int started,ready;
    internal bool IsReady => Volatile.Read(ref ready)==1;

    internal InstallationWorkerRuntime(string connectionString,string applicationRole,ILogger logger)
    {
        NpgsqlConnectionStringBuilder options;
        try
        {
            if (string.IsNullOrWhiteSpace(applicationRole)) throw new ArgumentException();
            ArgumentNullException.ThrowIfNull(logger);
            options = new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(connectionString).ConnectionString)
            { IncludeErrorDetail=false, NoResetOnClose=false, Multiplexing=false };
            if (options.Host.Contains(',')) throw new ArgumentException();
        }
        catch (Exception error) when (error is ArgumentException or FormatException or NotSupportedException)
        { throw new BootstrapProcessingException("INSTALL_WORKER_CONFIGURATION_INVALID",Guid.NewGuid(),error); }
        workerRole=options.Username;
        this.applicationRole=applicationRole;
        var builder=new NpgsqlDataSourceBuilder(options.ConnectionString);
        builder.UseLoggerFactory(NullLoggerFactory.Instance).EnableParameterLogging(false);
        source=builder.Build();
        bootstrap=new BootstrapCapabilityClient(options.ConnectionString,Dns.GetHostAddressesAsync);
        schema=new SchemaCapabilityClient(options.ConnectionString,Dns.GetHostAddressesAsync);
        pump=InstallationWorkerPump.Create(source,bootstrap,schema,new SafeFetchClient(),logger);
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
        await schema.DisposeAsync();
        await bootstrap.DisposeAsync();
        await source.DisposeAsync();
    }
}
