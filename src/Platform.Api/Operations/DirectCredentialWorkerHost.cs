using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Operations;

// Opt-in in-process worker. Workload identities remain separate and cannot issue SecretIDs.
public sealed class DirectCredentialWorkerHost(IConfiguration configuration, ILoggerFactory logs, IHostApplicationLifetime? lifetime = null, EndpointPolicy? probePolicy = null) : IHostedService, IAsyncDisposable
{
    private readonly ILogger<DirectCredentialWorkerHost> logger=logs.CreateLogger<DirectCredentialWorkerHost>();
    private NpgsqlDataSource? database, apiDatabase;
    private ProtectedBaoIdentityProvider? reader, cleaner, writer;
    private DirectCredentialProvisioner? apiProvisioner;
    private string? apiConnectionString;
    private DirectProbeProfiles? profiles;
    private EndpointPolicy? probes;
    private X509Certificate2? authority;
    private CancellationTokenSource? stop;
    private Task? running;
    private DirectRestoreFence? fence;
    public string? RestoreChallenge => fence?.Challenge;

    public DirectCredentialAccess? TryAcquireCredentialAccess()
    {
        var lease = fence?.TryAcquire();
        if (lease is null) return null;
        var provisioner = Volatile.Read(ref apiProvisioner);
        var approved=Volatile.Read(ref profiles); var transport=Volatile.Read(ref probes); var platformDb=Volatile.Read(ref apiConnectionString);
        if (provisioner is null || apiDatabase is null || approved is null || transport is null || platformDb is null) { lease.Dispose(); return null; }
        return new DirectCredentialAccess(lease, provisioner, new DirectCredentialRevocation(apiDatabase),approved,transport,platformDb);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (running is not null) throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
        fence = new DirectRestoreFence(configuration["DirectCredentials:Worker:FenceDirectory"] ?? "");
        // This nonce is public: it identifies this process, but cannot create a root-owned grant.
        logger.LogInformation("Direct worker awaiting operator grant {Challenge} {Reason} {CorrelationId}", fence.Challenge, "DIRECT_RESTORE_FENCE_REQUIRED", Guid.NewGuid());
        stop = new CancellationTokenSource();
        running = ObserveAsync(RunProtectedAsync(stop.Token),stop.Token);
        return Task.CompletedTask;
    }

    private async Task RunProtectedAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            (DirectCredentialRecoveryWorker Worker, DirectCredentialTenantSource Source, int Seconds)? initialized = null;
            using (var lease = fence!.TryAcquire())
            {
                if (lease is not null)
                {
                    try { initialized = await InitializeAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    { await ClearDependenciesAsync(); throw; }
                    catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                    {
                        await ClearDependenciesAsync();
                        logger.LogWarning("Direct worker initialization needs retry {Reason} {CorrelationId}","DIRECT_WORKER_INITIALIZATION_RETRY_REQUIRED",Guid.NewGuid());
                    }
                }
            }
            if (initialized is { } ready)
            {
                await ready.Worker.RunStreamAsync(ready.Source.EnumerateAsync,TimeSpan.FromSeconds(ready.Seconds),ct,fence.TryAcquire);
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(2),ct);
        }
    }

    private async Task<(DirectCredentialRecoveryWorker Worker, DirectCredentialTenantSource Source, int Seconds)> InitializeAsync(CancellationToken cancellationToken)
    {
        byte[]? mac=null;
        try
        {
            string Setting(string name) => configuration["DirectCredentials:Worker:"+name] is { Length: > 0 } text
                ? text : throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
            string ReadText(string name)
            {
                var bytes=DirectWorkerSecretFile.Read(Setting(name));
                try { return new UTF8Encoding(false,true).GetString(bytes).TrimEnd('\r','\n'); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            var databaseOptions=DatabaseOptions.Parse(ReadText("DatabaseFile"));
            var approvedProfiles=new DirectProbeProfiles(configuration["DirectCredentials:Worker:ProbeProfiles"]);
            var approvedTransport=probePolicy ?? EndpointPolicy.ForInstallationWorker(configuration["DirectCredentials:Worker:ProbePrivateNetworks"]);
            mac=DirectWorkerSecretFile.Read(Setting("FingerprintFile"));
            if (mac.Length<32) throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
            var address=new Uri(Setting("BaoOrigin"),UriKind.Absolute);
            var readerRole=Setting("ReaderRole"); var cleanerRole=Setting("CleanupRole");
            var readerId=ReadText("ReaderRoleIdFile"); var cleanerId=ReadText("CleanupRoleIdFile");
            var readerFile=Setting("ReaderWrapperFile"); var cleanerFile=Setting("CleanupWrapperFile");
            if (string.IsNullOrWhiteSpace(readerId) || string.IsNullOrWhiteSpace(cleanerId) || readerRole==cleanerRole || readerId==cleanerId || Path.GetFullPath(readerFile)==Path.GetFullPath(cleanerFile))
                throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
            if (!int.TryParse(Setting("IntervalSeconds"),out var seconds) || seconds is <30 or >3600)
                throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
            if (configuration["DirectCredentials:Worker:AuthorityFile"] is { Length: > 0 } authorityFile)
            {
                var pem=DirectWorkerSecretFile.Read(authorityFile);
                try { authority=X509Certificate2.CreateFromPem(new UTF8Encoding(false,true).GetString(pem)); }
                finally { CryptographicOperations.ZeroMemory(pem); }
            }
            database=NpgsqlDataSource.Create(databaseOptions.ConnectionString);
            await using (var db=await database.OpenConnectionAsync(cancellationToken))
                await DirectWorkerRoleGrants.ValidateSelfAsync(db,cancellationToken);
            reader=new(address,authority,readerRole,readerId,readerFile);
            cleaner=new(address,authority,cleanerRole,cleanerId,cleanerFile);
            _=reader.Get(); _=cleaner.Get(); // Validate protected files before starting the loop.
            var provisioner=new DirectCredentialProvisioner(database,database,(t,c,s)=>
                new OpenBaoDirectSecretStore(GetIdentity(reader),t,c,s,logs.CreateLogger<OpenBaoDirectSecretStore>()),mac);
            DirectCredentialProvisioner? candidate=null;
            if (configuration["DirectCredentials:Worker:WriterRole"] is { Length: > 0 } writerRole)
            {
                var writerId=ReadText("WriterRoleIdFile"); var writerFile=Setting("WriterWrapperFile");
                if (string.IsNullOrWhiteSpace(writerId) || writerRole==readerRole || writerRole==cleanerRole ||
                    writerId==readerId || writerId==cleanerId || Path.GetFullPath(writerFile)==Path.GetFullPath(readerFile) ||
                    Path.GetFullPath(writerFile)==Path.GetFullPath(cleanerFile))
                    throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
                writer=new(address,authority,writerRole,writerId,writerFile);
                _=writer.Get();
                var platformDb=DatabaseOptions.Parse(configuration.GetConnectionString("Platform")).ConnectionString;
                apiDatabase=NpgsqlDataSource.Create(platformDb);
                Volatile.Write(ref apiConnectionString,platformDb);
                candidate=new DirectCredentialProvisioner(apiDatabase,database,(t,c,s)=>
                    new OpenBaoDirectSecretStore(GetIdentity(reader),GetIdentity(writer),t,c,s,logs.CreateLogger<OpenBaoDirectSecretStore>()),mac);
            }
            var cleanup=new DirectCredentialCleanup(database,(t,c,s)=>
                new OpenBaoDirectSecretCleanup(GetIdentity(cleaner),t,c,s,logs.CreateLogger<OpenBaoDirectSecretCleanup>()));
            var source=new DirectCredentialTenantSource(database);
            var worker=new DirectCredentialRecoveryWorker(provisioner,cleanup,logs.CreateLogger<DirectCredentialRecoveryWorker>());
            Volatile.Write(ref profiles,approvedProfiles);
            Volatile.Write(ref probes,approvedTransport);
            Volatile.Write(ref apiProvisioner,candidate);
            return (worker,source,seconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        { throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID"); }
        finally { if (mac is not null) CryptographicOperations.ZeroMemory(mac); }
    }

    private OpenBaoIdentity GetIdentity(ProtectedBaoIdentityProvider provider)
    {
        try { return provider.Get(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            logger.LogWarning("Direct worker needs identity reissue {Reason} {CorrelationId}","OPENBAO_REISSUE_REQUIRED",Guid.NewGuid());
            throw;
        }
    }

    private async Task ObserveAsync(Task operation,CancellationToken ct)
    {
        try { await operation; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        { logger.LogError("Direct worker stopped {Reason} {CorrelationId}","DIRECT_WORKER_STOPPED",Guid.NewGuid()); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        stop?.Cancel();
        if (running is not null) await running.WaitAsync(cancellationToken);
    }

    private async Task ClearDependenciesAsync()
    {
        Volatile.Write(ref apiProvisioner,null);
        Volatile.Write(ref apiConnectionString,null);
        Volatile.Write(ref profiles,null);
        Volatile.Write(ref probes,null);
        writer?.Dispose(); writer=null;
        reader?.Dispose(); reader=null;
        cleaner?.Dispose(); cleaner=null;
        if (database is not null) { await database.DisposeAsync(); database=null; }
        if (apiDatabase is not null) { await apiDatabase.DisposeAsync(); apiDatabase=null; }
        authority?.Dispose(); authority=null;
    }

    public async ValueTask DisposeAsync()
    {
        stop?.Cancel();
        if (running is not null) { await running; running=null; }
        await ClearDependenciesAsync();
        stop?.Dispose(); stop=null;
        fence?.Dispose(); fence=null;
    }
}

public sealed class DirectCredentialAccess(IDisposable lease, DirectCredentialProvisioner provisioner, DirectCredentialRevocation revocation,
    DirectProbeProfiles profiles, EndpointPolicy transport, string connectionString) : IDisposable
{
    public DirectCredentialProvisioner Provisioner { get; } = provisioner;
    public DirectCredentialRevocation Revocation { get; } = revocation;
    public DirectProbeProfiles Profiles { get; } = profiles;
    public EndpointPolicy Transport { get; } = transport;
    internal string ConnectionString { get; } = connectionString;
    public void Dispose() => lease.Dispose();
}

public static class DirectCredentialWorkerRegistration
{
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        var setting=configuration["DirectCredentials:Worker:Enabled"];
        if (setting is null) return;
        if (!bool.TryParse(setting,out var enabled)) throw new InvalidOperationException("DIRECT_WORKER_CONFIGURATION_INVALID");
        if (enabled) services.AddHostedService<DirectCredentialWorkerHost>();
    }
}
