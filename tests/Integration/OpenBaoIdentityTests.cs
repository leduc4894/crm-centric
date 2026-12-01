using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class OpenBaoIdentityTests : IAsyncLifetime
{
    private readonly OpenBaoFixture server = new();
    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid installation = Guid.NewGuid();
    private readonly SecretReference reference = SecretReference.Create();
    private HttpClient admin = null!;
    private string roleId = null!;
    private readonly Capture log = new();

    public async Task InitializeAsync()
    {
        await server.StartAsync();
        await server.InitializeAsync();
        await server.UnsealAsync();
        admin = server.CreateOperatorClient();
        await Configure("sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        await Configure("sys/auth/approle", new { type = "approle" });
        var policy = "path \"secret/data/inbound/*\" { capabilities = [\"read\",\"create\",\"update\"] }\n" +
            "path \"secret/metadata/inbound/*\" { capabilities = [\"delete\"] }";
        await Configure("sys/policies/acl/inbound", new { policy });
        await Role("inbound", 900);
        await Role("other", 900);
        var data = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbound/role-id");
        roleId = data.GetProperty("data").GetProperty("role_id").GetString()!;
    }

    private Task Role(string name, int ttl) => Configure($"auth/approle/role/{name}", new
    {
        token_policies = "inbound", token_ttl = ttl, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 300
    });

    private async Task Configure(string path, object body)
    {
        using var response = await admin.PostAsJsonAsync("v1/" + path, body);
        response.EnsureSuccessStatusCode();
    }

    private async Task<string> Wrap(string role = "inbound", string ttl = "5m")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/auth/approle/role/{role}/secret-id");
        request.Headers.Add("X-Vault-Wrap-TTL", ttl);
        using var response = await admin.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        return data.GetProperty("wrap_info").GetProperty("token").GetString()!;
    }

    private OpenBaoIdentity Identity(string wrap, bool trust = true) =>
        new(server.Address, trust ? server.Authority : null, "inbound", roleId, wrap);

    private OpenBaoSecretStore Store(OpenBaoIdentity identity, SecretDirection direction = SecretDirection.Inbound) =>
        new(identity, tenant, installation, direction, log);

    [Fact]
    public void BaoTransportDisablesCertificateDownloadsForSystemAndCustomTrust()
    {
        using var system = OpenBaoIdentity.CreateTransport(null);
        var systemPolicy = Assert.IsType<System.Security.Cryptography.X509Certificates.X509ChainPolicy>(system.SslOptions.CertificateChainPolicy);
        Assert.True(systemPolicy.DisableCertificateDownloads);
        Assert.Equal(System.Security.Cryptography.X509Certificates.X509ChainTrustMode.System, systemPolicy.TrustMode);
        using var custom = OpenBaoIdentity.CreateTransport(server.Authority);
        var customPolicy = Assert.IsType<System.Security.Cryptography.X509Certificates.X509ChainPolicy>(custom.SslOptions.CertificateChainPolicy);
        Assert.True(customPolicy.DisableCertificateDownloads);
        Assert.Equal(System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust, customPolicy.TrustMode);
        Assert.Single(customPolicy.CustomTrustStore);
    }

    [Fact]
    public async Task BaoTransportStillValidatesHostnameWithCustomTrust()
    {
        using var handler = OpenBaoIdentity.CreateTransport(server.Authority);
        handler.ConnectCallback = async (_, ct) =>
        {
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Address.Port, ct);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        };
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"https://mismatch.invalid:{server.Address.Port}/v1/sys/health"));
    }

    [Fact]
    public async Task AppRolePolicyDeniesOtherWorkload()
    {
        var wrap = await Wrap();
        using var identity = Identity(wrap);
        var store = Store(identity);
        var value = RandomNumberGenerator.GetBytes(32);
        Assert.Equal(SecretStatus.Success, (await store.WriteAsync(reference, value, default)).Status);
        var read = await store.ReadAsync(reference, default);
        Assert.True(read.Value.Span.SequenceEqual(value));
        var other = Store(identity, SecretDirection.Outbound);
        Failure(await other.ReadAsync(reference, default), SecretStatus.Denied);
        Failure(await other.WriteAsync(reference, value, default), SecretStatus.Denied);
        Failure(await other.RevokeAsync(reference, default), SecretStatus.Denied);
        Assert.Equal(SecretStatus.Success, (await store.RevokeAsync(reference, default)).Status);
        Failure(await store.ReadAsync(reference, default), SecretStatus.NotFound);
        Assert.True(log.Messages.Count > 0 && log.Messages.All(message =>
            !message.Contains(wrap) && !message.Contains(Convert.ToBase64String(value)) && !message.Contains(roleId)));
    }

    [Fact]
    public async Task ExpiredTokenRequiresReauthentication()
    {
        await Role("inbound", 2);
        using var identity = Identity(await Wrap());
        Failure(await Store(identity).ReadAsync(reference, default), SecretStatus.NotFound);
        await Task.Delay(3100);
        Failure(await Store(identity).ReadAsync(reference, default), SecretStatus.OperatorRequired);
        using var replacement = Identity(await Wrap());
        Failure(await Store(replacement).ReadAsync(reference, default), SecretStatus.NotFound);
    }

    [Fact]
    public async Task ActiveIdentityRenewsBeforeExpiry()
    {
        await Role("inbound", 6);
        using var identity = Identity(await Wrap());
        var store = Store(identity);
        Failure(await store.ReadAsync(reference, default), SecretStatus.NotFound);
        await Task.Delay(3500);
        Failure(await store.ReadAsync(reference, default), SecretStatus.NotFound);
        await Task.Delay(3500);
        Failure(await store.ReadAsync(reference, default), SecretStatus.NotFound);
    }

    [Fact]
    public async Task SealedOrWrongCaFailsClosed()
    {
        var wrap = await Wrap();
        using var wrongCa = Identity(wrap, false);
        Failure(await Store(wrongCa).ReadAsync(reference, default), SecretStatus.Unavailable);
        using var identity = Identity(wrap);
        Failure(await Store(identity).ReadAsync(reference, default), SecretStatus.NotFound);
        await server.SealAsync();
        Failure(await Store(identity).ReadAsync(reference, default), SecretStatus.Unavailable);
    }

    [Fact]
    public async Task ExpiredOrUsedWrappedSecretIdRequiresOperator()
    {
        var used = await Wrap();
        using var first = Identity(used);
        Failure(await Store(first).ReadAsync(reference, default), SecretStatus.NotFound);
        using var second = Identity(used);
        Failure(await Store(second).ReadAsync(reference, default), SecretStatus.OperatorRequired);
        using var wrongPath = Identity(await Wrap("other"));
        Failure(await Store(wrongPath).ReadAsync(reference, default), SecretStatus.OperatorRequired);
        using var expired = Identity(await Wrap(ttl: "1s"));
        await Task.Delay(2100);
        Failure(await Store(expired).ReadAsync(reference, default), SecretStatus.OperatorRequired);
    }

    [Fact]
    public async Task InterruptedSingleUseLoginImmediatelyRequiresReissue()
    {
        using var identity = Identity(await Wrap());
        using var hook = BeforeLogin(() => server.SealAsync().GetAwaiter().GetResult());
        Failure(await Store(identity).ReadAsync(reference, default), SecretStatus.OperatorRequired);
    }

    [Fact]
    public async Task CancelledSingleUseLoginPreservesCallerCancellation()
    {
        using var identity = Identity(await Wrap());
        using var cancellation = new CancellationTokenSource();
        using var hook = BeforeLogin(cancellation.Cancel);
        var store = Store(identity);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadAsync(reference, cancellation.Token));
        Failure(await store.ReadAsync(reference, default), SecretStatus.OperatorRequired);
    }

    [Fact]
    public async Task DisposalDrainsAdmittedRequests()
    {
        using var identity = Identity(await Wrap());
        var store = Store(identity);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var hook = BeforeLogin(() =>
        {
            entered.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
        });
        var first = Task.Run(() => store.ReadAsync(reference, default));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var queued = store.ReadAsync(reference, default);
            identity.Dispose();
            resume.Set();
            var results = await Task.WhenAll(first, queued).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(results, result => Failure(result, SecretStatus.NotFound));
            Failure(await store.ReadAsync(reference, default), SecretStatus.OperatorRequired);
        }
        finally { resume.Set(); }
    }

    private IDisposable BeforeLogin(Action action)
    {
        var listener = DiagnosticListener.AllListeners;
        var subscriptions = new List<IDisposable>();
        var address = new Uri(server.Address, "v1/auth/approle/login");
        subscriptions.Add(listener.Subscribe(new Observer<DiagnosticListener>(source =>
        {
            if (source.Name != "HttpHandlerDiagnosticListener") return;
            subscriptions.Add(source.Subscribe(new Observer<KeyValuePair<string, object?>>(entry =>
            {
                if (entry.Key != "System.Net.Http.HttpRequestOut.Start") return;
                var request = entry.Value?.GetType().GetProperty("Request")?.GetValue(entry.Value) as HttpRequestMessage;
                if (request?.RequestUri == address) action();
            })));
        })));
        return new Subscriptions(subscriptions);
    }

    private sealed class Observer<T>(Action<T> receive) : IObserver<T>
    {
        public void OnNext(T value) => receive(value);
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
    }

    private sealed class Subscriptions(List<IDisposable> items) : IDisposable
    {
        public void Dispose() { foreach (var item in items) item.Dispose(); }
    }

    private static void Failure(SecretResult result, SecretStatus expected)
    {
        Assert.Equal(expected, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        Assert.True(result.Value.IsEmpty);
    }

    public async Task DisposeAsync()
    {
        admin?.Dispose();
        await server.DisposeAsync();
    }

    private sealed class Capture : ILogger<OpenBaoSecretStore>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            Record(format(state, error));
        private void Record(string message) { lock (Messages) Messages.Add(message); }
    }
}
