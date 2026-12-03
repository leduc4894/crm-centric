using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;

namespace Platform.Api.Integrations;

// OpenBao policies are provisioned and managed by the operator. This host
// validates its dependencies, but does not claim to audit all effective rights.
internal sealed class DirectEventIngressHost(IConfiguration configuration, ILoggerFactory logs) : IHostedService, IAsyncDisposable
{
    private readonly ILogger logger = logs.CreateLogger<DirectEventIngressHost>();
    private readonly object sync = new();
    private DirectEventIngressRuntime? runtime;
    private Dependencies? dependencies;
    private bool stopped;
    private CancellationTokenSource? lifetime;
    private Task? running;
    internal DirectEventIngressRuntime? Runtime => Volatile.Read(ref runtime);

    public async Task StartAsync(CancellationToken ct)
    {
        if (!string.Equals(configuration["DirectEvents:Enabled"], "true", StringComparison.OrdinalIgnoreCase)) return;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            if (stopped || running is not null) throw new InvalidOperationException("DIRECT_INGRESS_STOPPED");
            lifetime = new CancellationTokenSource();
            running = InitializeLoopAsync(first, lifetime.Token);
        }
        try { await first.Task.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { await StopAsync(CancellationToken.None); throw; }
    }

    private async Task InitializeLoopAsync(TaskCompletionSource first, CancellationToken ct)
    {
        Dependencies? candidate = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    if (string.Equals(configuration["FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("TLS_CONFIGURATION_INVALID");
                    candidate ??= await CreateAsync(deadline.Token);
                    await candidate.CheckAsync(deadline.Token);
                    lock (sync)
                    {
                        if (stopped) return;
                        dependencies = candidate;
                        Volatile.Write(ref runtime, candidate.Runtime);
                        candidate = null;
                    }
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                {
                    logger.LogWarning("Direct ingress initialization failed {Reason} {CorrelationId}", "DIRECT_INGRESS_INITIALIZATION_FAILED", Guid.NewGuid());
                }
                finally { first.TrySetResult(); }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { first.TrySetResult(); if (candidate is not null) await candidate.DisposeAsync(); }
    }

    private async Task<Dependencies> CreateAsync(CancellationToken ct)
    {
        string Setting(string name) => configuration["DirectEvents:Ingress:" + name] is { Length: > 0 } value
            ? value : throw new InvalidOperationException("DIRECT_INGRESS_CONFIGURATION_INVALID");
        string ReadText(string path)
        {
            var bytes = DirectWorkerSecretFile.Read(path);
            try { return new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n'); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var appString = DatabaseOptions.Parse(configuration.GetConnectionString("Platform")).ConnectionString;
        var ingressString = DatabaseOptions.Parse(ReadText(Setting("DatabaseFile"))).ConnectionString;
        var app = new NpgsqlConnectionStringBuilder(appString); var ingress = new NpgsqlConnectionStringBuilder(ingressString);
        if (!string.Equals(app.Host, ingress.Host, StringComparison.OrdinalIgnoreCase) || app.Port != ingress.Port ||
            app.Database != ingress.Database || string.Equals(app.Username, ingress.Username, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DIRECT_INGRESS_CONFIGURATION_INVALID");
        var address = new Uri(Setting("BaoOrigin"), UriKind.Absolute);
        var bindingRole = Setting("BindingRole"); var dedupRole = Setting("DedupRole"); var encryptRole = Setting("EncryptRole");
        var bindingId = ReadText(Setting("BindingRoleIdFile")); var dedupId = ReadText(Setting("DedupRoleIdFile")); var encryptId = ReadText(Setting("EncryptRoleIdFile"));
        var bindingFile = Setting("BindingWrapperFile"); var dedupFile = Setting("DedupWrapperFile"); var encryptFile = Setting("EncryptWrapperFile");
        if (new[] { bindingRole, dedupRole, encryptRole }.Distinct(StringComparer.Ordinal).Count() != 3 ||
            new[] { bindingId, dedupId, encryptId }.Any(string.IsNullOrWhiteSpace) ||
            new[] { bindingId, dedupId, encryptId }.Distinct(StringComparer.Ordinal).Count() != 3 ||
            new[] { bindingFile, dedupFile, encryptFile }.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Count() != 3)
            throw new InvalidOperationException("DIRECT_INGRESS_CONFIGURATION_INVALID");
        X509Certificate2? ca = null; NpgsqlDataSource? appDb = null, ingressDb = null;
        ProtectedBaoIdentityProvider? binding = null, dedup = null, encrypt = null;
        try
        {
            if (configuration["DirectEvents:Ingress:AuthorityFile"] is { Length: > 0 } authority)
            {
                var pem = DirectWorkerSecretFile.Read(authority);
                try { ca = X509Certificate2.CreateFromPem(new UTF8Encoding(false, true).GetString(pem)); }
                finally { CryptographicOperations.ZeroMemory(pem); }
            }
            appDb = NpgsqlDataSource.Create(appString); ingressDb = NpgsqlDataSource.Create(ingressString);
            await using (var ingressConnection = await ingressDb.OpenConnectionAsync(ct))
                await DirectInboxIngressRoleGrants.ValidateSelfAsync(ingressConnection, ct);
            await using (var appConnection = await appDb.OpenConnectionAsync(ct))
            {
                await DirectInboxAppRoleGrants.ValidateSelfAsync(appConnection, ct);
            }
            binding = new(address, ca, bindingRole, bindingId, bindingFile);
            dedup = new(address, ca, dedupRole, dedupId, dedupFile);
            encrypt = new(address, ca, encryptRole, encryptId, encryptFile);
            var bindProvider = binding; var dedupProvider = dedup; var encryptProvider = encrypt;
            // The dedicated reader owns only inbound-hmac operations by construction.
            var resolver = new DirectEventPostgresBindingResolver(appDb, (tenant, connection) =>
                new OpenBaoDirectSecretStore(bindProvider.Get(), tenant, connection, "inbound-hmac", logs.CreateLogger<OpenBaoDirectSecretStore>()));
            var guard = new DirectInboxDedupGuard(appDb, token => new DirectInboxDedupOpenBao(dedupProvider.Get()).ReadAsync(token));
            async Task<DirectInboxTransitResult> Encrypt(Guid tenant, Guid connection, Guid inbox, byte[] body, CancellationToken token)
            {
                var identity = encryptProvider.Get();
                return await new DirectInboxTransit(identity, identity).EncryptAsync(tenant, connection, inbox, body, token);
            }
            var store = new DirectEventInboxStore(ingressDb, guard, Encrypt);
            var validationAppDb = appDb; var validationIngressDb = ingressDb;
            var capability = DirectEventIngressRuntime.CreateConfigured(configuration, resolver, store) ?? throw new InvalidOperationException("DIRECT_INGRESS_CONFIGURATION_INVALID");
            async Task Check(CancellationToken token)
            {
                await using (var db = await validationIngressDb.OpenConnectionAsync(token))
                    await DirectInboxIngressRoleGrants.ValidateSelfAsync(db, token);
                await using (var db = await validationAppDb.OpenConnectionAsync(token))
                    await DirectInboxAppRoleGrants.ValidateSelfAsync(db, token);
                var probe = await new OpenBaoDirectSecretStore(bindProvider.Get(), Guid.NewGuid(), Guid.NewGuid(), "inbound-hmac", logs.CreateLogger<OpenBaoDirectSecretStore>()).ReadAsync(Guid.NewGuid(), token);
                if (probe.Status != SecretStatus.NotFound) throw new InvalidOperationException("DIRECT_INGRESS_PROVIDER_UNAVAILABLE");
                var check = await guard.ComputeAsync(Guid.NewGuid(), Guid.NewGuid(), "urn:direct-ingress:startup", "startup", token);
                if (!check.Success) throw new InvalidOperationException("DIRECT_INGRESS_DEDUP_UNAVAILABLE");
                var encryptionCheck = await Encrypt(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Array.Empty<byte>(), token);
                if (!encryptionCheck.Success) throw new InvalidOperationException("DIRECT_INGRESS_PROVIDER_UNAVAILABLE");
            }
            var result = new Dependencies(capability, appDb, ingressDb, binding, dedup, encrypt, ca, Check);
            appDb = null; ingressDb = null; binding = null; dedup = null; encrypt = null; ca = null;
            return result;
        }
        finally
        {
            binding?.Dispose(); dedup?.Dispose(); encrypt?.Dispose(); ca?.Dispose();
            if (appDb is not null) await appDb.DisposeAsync();
            if (ingressDb is not null) await ingressDb.DisposeAsync();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Task? pending; CancellationTokenSource? stop;
        lock (sync)
        {
            stopped = true;
            Volatile.Write(ref runtime, null);
            pending = running; stop = lifetime;
            stop?.Cancel();
        }
        if (pending is not null) await pending.WaitAsync(ct);
        Dependencies? prior; CancellationTokenSource? completed;
        lock (sync) { prior = dependencies; dependencies = null; completed = lifetime; lifetime = null; }
        if (prior is not null) await prior.DisposeAsync();
        completed?.Dispose();
    }
    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    private sealed class Dependencies(DirectEventIngressRuntime runtime, NpgsqlDataSource app, NpgsqlDataSource ingress,
        ProtectedBaoIdentityProvider binding, ProtectedBaoIdentityProvider dedup, ProtectedBaoIdentityProvider encrypt, X509Certificate2? ca,
        Func<CancellationToken,Task> check) : IAsyncDisposable
    {
        internal DirectEventIngressRuntime Runtime => runtime;
        internal Task CheckAsync(CancellationToken ct) => check(ct);
        public async ValueTask DisposeAsync()
        {
            binding.Dispose(); dedup.Dispose(); encrypt.Dispose();
            await app.DisposeAsync(); await ingress.DisposeAsync(); ca?.Dispose();
        }
    }
}
