using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;

namespace Platform.Api.Operations;

// Opt-in only. Credentials and database privileges are provisioned separately by operators.
internal sealed class DirectActionWorkerHost(IConfiguration config,ILoggerFactory logs) : IHostedService,IAsyncDisposable
{
    internal static readonly Guid ProbeTenant=new("11111111-1111-4111-8111-111111111111");
    internal static readonly Guid ProbeConnection=new("22222222-2222-4222-8222-222222222222");
    internal static readonly Guid ProbeAction=new("33333333-3333-4333-8333-333333333333");
    private readonly ILogger<DirectActionWorkerHost> logger=logs.CreateLogger<DirectActionWorkerHost>();
    private CancellationTokenSource? stop;
    private Task? running;
    private DirectRestoreFence? fence;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if(running is not null) throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        fence=new DirectRestoreFence(config["DirectActions:Worker:FenceDirectory"] ?? "");
        logger.LogInformation("Direct action worker awaiting operator grant {Challenge} {Reason} {CorrelationId}",fence.Challenge,"DIRECT_RESTORE_FENCE_REQUIRED",Guid.NewGuid());
        stop=new CancellationTokenSource();running=RunAsync(stop.Token);return Task.CompletedTask;
    }
    private async Task RunAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try {await RunConfiguredAsync(ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
            catch(Exception ex) when(ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {logger.LogWarning("Direct action worker needs attention {Reason} {CorrelationId}","DIRECT_ACTION_WORKER_UNAVAILABLE",Guid.NewGuid());}
            try {await Task.Delay(TimeSpan.FromSeconds(5),ct);} catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
        }
    }
    private async Task RunConfiguredAsync(CancellationToken ct)
    {
        string Setting(string name)=>config["DirectActions:Worker:"+name] is {Length:>0} value ? value : throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        string ReadText(string path)
        {
            var bytes=DirectWorkerSecretFile.Read(path);
            try{return new UTF8Encoding(false,true).GetString(bytes).TrimEnd('\r','\n');}
            finally{CryptographicOperations.ZeroMemory(bytes);}
        }
        var application=new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(config.GetConnectionString("Platform")).ConnectionString);
        var worker=new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(ReadText(Setting("DatabaseFile"))).ConnectionString);
        ValidateDatabaseTls(worker);
        if(!string.Equals(application.Host,worker.Host,StringComparison.OrdinalIgnoreCase) || application.Port!=worker.Port || application.Database!=worker.Database || string.Equals(application.Username,worker.Username,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        if(!int.TryParse(Setting("IntervalSeconds"),out var seconds) || seconds is <1 or >3600) throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        var origin=new Uri(Setting("BaoOrigin"),UriKind.Absolute);
        var readerRole=Setting("ReaderRole");var transitRole=Setting("TransitRole");
        var readerId=ReadText(Setting("ReaderRoleIdFile"));var transitId=ReadText(Setting("TransitRoleIdFile"));
        var readerFile=Setting("ReaderWrapperFile");var transitFile=Setting("TransitWrapperFile");
        var probeCiphertext=ReadText(Setting("TransitProbeCiphertextFile"));
        if(string.IsNullOrWhiteSpace(probeCiphertext))throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        if(string.IsNullOrWhiteSpace(readerId)||string.IsNullOrWhiteSpace(transitId)||readerRole==transitRole||readerId==transitId||Path.GetFullPath(readerFile)==Path.GetFullPath(transitFile))
            throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        X509Certificate2? authority=null;
        try
        {
            if(config["DirectActions:Worker:AuthorityFile"] is {Length:>0} path)
            {
                var pem=DirectWorkerSecretFile.Read(path);
                try{authority=X509Certificate2.CreateFromPem(new UTF8Encoding(false,true).GetString(pem));}
                finally{CryptographicOperations.ZeroMemory(pem);}
            }
            await using var database=NpgsqlDataSource.Create(worker.ConnectionString);
            await using(var connection=await database.OpenConnectionAsync(ct)) await DirectActionWorkerRoleGrants.ValidateSelfAsync(connection,ct);
            using var reader=new ProtectedBaoIdentityProvider(origin,authority,readerRole,readerId,readerFile);
            using var transit=new ProtectedBaoIdentityProvider(origin,authority,transitRole,transitId,transitFile);
            var policy=EndpointPolicy.ForInstallationWorker(config["DirectActions:Worker:PrivateHttpsNetworks"]);
            var service=new DirectActionWorker(database,()=>
            {
                var identity=transit.Get();
                return new DirectActionDispatcher(database,new DirectActionTransit(identity,identity),policy,
                    (tenant,connection)=>new OpenBaoDirectSecretStore(reader.Get(),tenant,connection,"outbound-api-key",logs.CreateLogger<OpenBaoDirectSecretStore>()));
            },logs.CreateLogger<DirectActionWorker>());
            await RunBatchLoopAsync(async token=>
            {
                using var grant=fence?.TryAcquire();
                if(grant is null) return;
                await using(var connection=await database.OpenConnectionAsync(token))
                    await DirectActionWorkerRoleGrants.ValidateSelfAsync(connection,token);
                // Both identities authenticate and contact an unsealed OpenBao before each batch.
                await VerifyBaoAsync(reader.Get(),token);await VerifyBaoAsync(transit.Get(),token);
                var identity=transit.Get();
                await VerifyTransitAsync(new DirectActionTransit(identity,identity),probeCiphertext,token);
                await service.RunOnceAsync(token);
            },TimeSpan.FromSeconds(seconds),logger,ct);
        }
        finally{authority?.Dispose();}
    }
    internal static void ValidateDatabaseTls(NpgsqlConnectionStringBuilder database)
    {
        if(database.SslMode!=SslMode.VerifyFull || string.IsNullOrWhiteSpace(database.RootCertificate))
            throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
    }
    internal static async Task RunBatchLoopAsync(Func<CancellationToken,Task> batch,TimeSpan interval,ILogger logger,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try {await batch(ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
            catch(Exception ex) when(ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {logger.LogWarning("Direct action worker needs attention {Reason} {CorrelationId}","DIRECT_ACTION_WORKER_UNAVAILABLE",Guid.NewGuid());}
            try {await Task.Delay(interval,ct);} catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
        }
    }
    internal static async Task VerifyTransitAsync(DirectActionTransit transit,string ciphertext,CancellationToken ct)
    {
        var result=await transit.DecryptAsync(ProbeTenant,ProbeConnection,ProbeAction,1,ciphertext,ct);
        try
        {
            if(!result.Success || result.Plaintext is null || !result.Plaintext.AsSpan().SequenceEqual("crm-action-readiness-v1"u8))
                throw new InvalidOperationException("DIRECT_ACTION_WORKER_BAO_UNAVAILABLE");
        }
        finally {if(result.Plaintext is not null)CryptographicOperations.ZeroMemory(result.Plaintext);}
    }
    internal static async Task VerifyBaoAsync(OpenBaoIdentity identity,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var request=new HttpRequestMessage(HttpMethod.Get,"v1/sys/health");
        using var response=await identity.SendAsync(request,deadline.Token,HttpCompletionOption.ResponseHeadersRead);
        if(!response.IsSuccessStatusCode) throw new InvalidOperationException("DIRECT_ACTION_WORKER_BAO_UNAVAILABLE");
    }
    public async Task StopAsync(CancellationToken ct){stop?.Cancel();if(running is not null) await running.WaitAsync(ct);}
    public async ValueTask DisposeAsync(){await StopAsync(CancellationToken.None);fence?.Dispose();fence=null;stop?.Dispose();stop=null;running=null;}
}
internal static class DirectActionWorkerRegistration
{
    internal static void Add(IServiceCollection services,IConfiguration configuration)
    {
        var setting=configuration["DirectActions:Worker:Enabled"];
        if(setting is null)return;
        if(!bool.TryParse(setting,out var enabled))throw new InvalidOperationException("DIRECT_ACTION_WORKER_CONFIGURATION_INVALID");
        if(enabled) services.AddHostedService<DirectActionWorkerHost>();
    }
}
