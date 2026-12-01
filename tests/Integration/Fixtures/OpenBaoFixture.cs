using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Integration.Fixtures;

public sealed class OpenBaoFixture : IAsyncDisposable
{
    private readonly string name = "crm-bao-" + Guid.NewGuid().ToString("N");
    private readonly string tlsDirectory = Path.Combine("/dev/shm", "crm-bao-" + Guid.NewGuid().ToString("N"));
    private string[] shares = [];
    private string? operatorToken;
    public Uri Address { get; private set; } = null!;
    public X509Certificate2 Authority { get; private set; } = null!;

    public async Task StartAsync()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(tlsDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=OpenBao test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var ca = caRequest.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(3));
        Authority = X509CertificateLoader.LoadCertificate(ca.RawData);
        using var key = RSA.Create(2048);
        var leaf = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        leaf.CertificateExtensions.Add(names.Build());
        using var certificate = leaf.Create(ca, now.AddMinutes(-1), now.AddHours(2), RandomNumberGenerator.GetBytes(16));
        File.WriteAllText(Path.Combine(tlsDirectory, "server.crt"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(tlsDirectory, "server.key"), key.ExportPkcs8PrivateKeyPem());
        File.SetUnixFileMode(Path.Combine(tlsDirectory, "server.key"), UnixFileMode.UserRead);
        string uid = ContainerImages.RuntimeUid, gid = ContainerImages.RuntimeGid;
        await ContainerImages.Docker("run", "-d", "--name", name, "--user", uid + ":" + gid,
            "--cap-drop", "ALL", "--publish", "127.0.0.1::8200",
            "--tmpfs", $"/openbao/data:rw,noexec,nosuid,nodev,uid={uid},gid={gid},mode=0700",
            "--volume", tlsDirectory + ":/openbao/tls:ro",
            "--volume", Path.Combine(ContainerImages.Root, "infra/openbao/openbao.hcl") + ":/openbao/config.hcl:ro",
            "--entrypoint", "bao", ContainerImages.Pins["OPENBAO_IMAGE"], "server", "-config=/openbao/config.hcl");
        var port = await ContainerImages.Docker("port", name, "8200/tcp");
        Address = new Uri("https://" + port.Output.Trim() + "/");
        using var client = CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                using var health = await client.GetAsync("v1/sys/health", deadline.Token);
                if ((int)health.StatusCode == 501) return;
            }
            catch (HttpRequestException) when (!deadline.IsCancellationRequested) { /* Listener is starting. */ }
            await Task.Delay(100, deadline.Token);
        }
    }

    public HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler();
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            CustomTrustStore = { Authority },
            RevocationMode = X509RevocationMode.NoCheck
        };
        handler.AllowAutoRedirect = false;
        return new HttpClient(handler) { BaseAddress = Address };
    }

    public HttpClient CreateOperatorClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Vault-Token", operatorToken ?? throw new InvalidOperationException("Initialize the fixture first."));
        return client;
    }

    public async Task InitializeAsync()
    {
        using var client = CreateClient();
        using var response = await client.PutAsJsonAsync("v1/sys/init", new { secret_shares = 3, secret_threshold = 2 });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        operatorToken = result.GetProperty("root_token").GetString();
        shares = result.GetProperty("keys_base64").Deserialize<string[]>()!;
    }

    public async Task UnsealAsync()
    {
        using var client = CreateClient();
        foreach (var key in shares.Take(2))
        {
            using var response = await client.PutAsJsonAsync("v1/sys/unseal", new { key });
            response.EnsureSuccessStatusCode();
        }
    }

    public async Task SealAsync()
    {
        using var client = CreateOperatorClient();
        using var response = await client.PutAsync("v1/sys/seal", null);
        response.EnsureSuccessStatusCode();
    }

    public async Task<byte[]> SnapshotAsync()
    {
        using var client = CreateOperatorClient();
        return await client.GetByteArrayAsync("v1/sys/storage/raft/snapshot");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            var existing = await ContainerImages.Docker("ps", "-aq", "--filter", "name=^/" + name + "$");
            if (!string.IsNullOrWhiteSpace(existing.Output))
                await ContainerImages.Docker("rm", "--force", "--volumes", name);
        }
        finally
        {
            if (Directory.Exists(tlsDirectory)) Directory.Delete(tlsDirectory, recursive: true);
            Authority?.Dispose();
            operatorToken = null;
            Array.Clear(shares);
        }
    }
}
