using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;

namespace Platform.Api.Operations;

// Dedicated database and decrypt-only OpenBao identities are operator provisioned.
internal sealed class DirectProjectionWorkerHost(IConfiguration configuration, ILoggerFactory logs) : IHostedService, IAsyncDisposable
{
    private readonly ILogger<DirectProjectionWorkerHost> logger = logs.CreateLogger<DirectProjectionWorkerHost>();
    private CancellationTokenSource? stop;
    private Task? running;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (running is not null) throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        stop = new CancellationTokenSource();
        running = RunAsync(stop.Token);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunConfiguredAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { logger.LogWarning("Projection worker retry required {Reason} {CorrelationId}", "DIRECT_PROJECTION_WORKER_UNAVAILABLE", Guid.NewGuid()); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task RunConfiguredAsync(CancellationToken ct)
    {
        string Setting(string name) => configuration["DirectEvents:Projection:" + name] is { Length: > 0 } value
            ? value : throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        string ReadText(string path)
        {
            var bytes = DirectWorkerSecretFile.Read(path);
            try { return new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r','\n'); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var application = new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(configuration.GetConnectionString("Platform")).ConnectionString);
        var worker = new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(ReadText(Setting("DatabaseFile"))).ConnectionString);
        if (!string.Equals(application.Host, worker.Host, StringComparison.OrdinalIgnoreCase) || application.Port != worker.Port ||
            application.Database != worker.Database || string.Equals(application.Username, worker.Username, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        if (worker.SslMode != SslMode.VerifyFull || string.IsNullOrWhiteSpace(worker.RootCertificate))
            throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        if (!int.TryParse(Setting("IntervalSeconds"), out var seconds) || seconds is < 1 or > 3600)
            throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        var origin = new Uri(Setting("BaoOrigin"), UriKind.Absolute);
        var role = Setting("DecryptRole"); var roleId = ReadText(Setting("DecryptRoleIdFile")); var wrapper = Setting("DecryptWrapperFile");
        if (string.IsNullOrWhiteSpace(roleId)) throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        X509Certificate2? authority = null;
        try
        {
            if (configuration["DirectEvents:Projection:AuthorityFile"] is { Length: > 0 } path)
            {
                var pem = DirectWorkerSecretFile.Read(path);
                try { authority = X509Certificate2.CreateFromPem(new UTF8Encoding(false,true).GetString(pem)); }
                finally { CryptographicOperations.ZeroMemory(pem); }
            }
            await using var database = NpgsqlDataSource.Create(worker.ConnectionString);
            await using (var connection = await database.OpenConnectionAsync(ct))
                await DirectProjectionWorkerRoleGrants.ValidateSelfAsync(connection, ct);
            using var provider = new ProtectedBaoIdentityProvider(origin, authority, role, roleId, wrapper);
            _ = provider.Get();
            async Task<DirectInboxTransitResult> Decrypt(Guid tenant, Guid connection, Guid inbox, string cipher, CancellationToken token)
            {
                var identity = provider.Get();
                return await new DirectInboxTransit(identity, identity).DecryptAsync(tenant, connection, inbox, cipher, token);
            }
            var service = new DirectProjectionWorker(database, Decrypt, logs.CreateLogger<DirectProjectionWorker>());
            while (true)
            {
                try { await service.RunOnceAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { logger.LogWarning("Projection worker retry required {Reason} {CorrelationId}", "DIRECT_PROJECTION_WORKER_UNAVAILABLE", Guid.NewGuid()); }
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            }
        }
        finally { authority?.Dispose(); }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        stop?.Cancel();
        if (running is not null) await running.WaitAsync(ct);
    }
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        stop?.Dispose(); stop = null; running = null;
    }
}

internal static class DirectProjectionWorkerRegistration
{
    internal static void Add(IServiceCollection services, IConfiguration configuration)
    {
        var setting = configuration["DirectEvents:Projection:Enabled"];
        if (setting is null) return;
        if (!bool.TryParse(setting, out var enabled)) throw new InvalidOperationException("DIRECT_PROJECTION_CONFIGURATION_INVALID");
        if (enabled) services.AddHostedService<DirectProjectionWorkerHost>();
    }
}
