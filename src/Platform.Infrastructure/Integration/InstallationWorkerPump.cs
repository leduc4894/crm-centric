using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Scheduling composition only. It is not registered as a hosted service and
// does not establish the isolated database/network authority required to run.
internal sealed class InstallationWorkerPump
{
    private readonly Func<Guid?,CancellationToken,Task<Guid?>> manifest;
    private readonly Func<Guid?,CancellationToken,Task<Guid?>> schemas;
    private readonly Func<Guid?,CancellationToken,Task<Guid?>> consents;
    private readonly ILogger logger;
    private Guid? manifestCursor,schemaCursor,consentCursor;

    internal InstallationWorkerPump(Func<Guid?,CancellationToken,Task<Guid?>> manifest,Func<Guid?,CancellationToken,Task<Guid?>> schemas,ILogger logger,
        Func<Guid?,CancellationToken,Task<Guid?>>? consents=null)
    { this.manifest=manifest; this.schemas=schemas; this.logger=logger; this.consents=consents ?? ((_,_) => Task.FromResult<Guid?>(null)); }

    internal static InstallationWorkerPump Create(NpgsqlDataSource source,BootstrapCapabilityClient bootstrap,SchemaCapabilityClient schema,
        SafeFetchClient fetch,ILogger logger,int pageSize=100)
    {
        if (pageSize is <1 or >100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return new((cursor,ct) => InstallationWorkerCycle.RunPageAsync(source,cursor,pageSize,bootstrap,fetch,logger,ct),
            (cursor,ct) => InstallationSchemaWorkerCycle.RunPageAsync(source,cursor,pageSize,schema,fetch,logger,ct),logger,
            (cursor,ct) => InstallationConsentWorker.RunPageAsync(source,cursor,pageSize,logger,ct));
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        manifestCursor=await RunPageAsync(manifest,manifestCursor,ct);
        ct.ThrowIfCancellationRequested();
        schemaCursor=await RunPageAsync(schemas,schemaCursor,ct);
        ct.ThrowIfCancellationRequested();
        consentCursor=await RunPageAsync(consents,consentCursor,ct);
    }

    internal async Task RunAsync(TimeSpan interval,CancellationToken ct)
    {
        if (interval<TimeSpan.FromSeconds(1) || interval>TimeSpan.FromMinutes(5)) throw new ArgumentOutOfRangeException(nameof(interval));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await RunOnceAsync(ct);
            await Task.Delay(interval,ct);
        }
    }

    private async Task<Guid?> RunPageAsync(Func<Guid?,CancellationToken,Task<Guid?>> page,Guid? cursor,CancellationToken ct)
    {
        try { return await page(cursor,ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (BootstrapProcessingException error)
        {
            BootstrapFailureLogging.Write(logger,error);
            return cursor;
        }
        catch (Exception)
        {
            logger.LogWarning("Installation worker failure {Reason} {CorrelationId}","INSTALL_WORKER_SCAN_FAILED",Guid.NewGuid());
            return cursor;
        }
    }
}
