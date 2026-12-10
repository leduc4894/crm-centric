using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Integration.Fixtures;

public sealed class OpenBaoFixture(bool useIsolatedCompose = false) : IAsyncDisposable
{
    private readonly string name = "crm-bao-" + Guid.NewGuid().ToString("N");
    private readonly string fixtureDirectory = Path.Combine("/dev/shm", "crm-bao-" + Guid.NewGuid().ToString("N"));
    private string tlsDirectory => Path.Combine(fixtureDirectory, "tls");
    private string container = "";
    private string? networkId;
    private string[] shares = [];
    private string? operatorToken;
    public Uri Address { get; private set; } = null!;
    public X509Certificate2 Authority { get; private set; } = null!;

    public async Task StartAsync()
    {
        try { await StartContainerAsync(); }
        catch { await DisposeAsync(); throw; }
    }

    private async Task StartContainerAsync()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(fixtureDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
        File.WriteAllText(Path.Combine(tlsDirectory, "ca.crt"), ca.ExportCertificatePem());
        File.WriteAllText(Path.Combine(tlsDirectory, "server.crt"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(tlsDirectory, "server.key"), key.ExportPkcs8PrivateKeyPem());
        File.SetUnixFileMode(Path.Combine(tlsDirectory, "server.key"), UnixFileMode.UserRead);
        string uid = ContainerImages.RuntimeUid, gid = ContainerImages.RuntimeGid;
        if (useIsolatedCompose)
        {
            Directory.CreateDirectory(Path.Combine(fixtureDirectory, "data"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            await Compose("up", "-d");
            container = (await Compose("ps", "-q", "openbao")).Output.Trim();
        }
        else
        {
            var network = await ContainerImages.Docker("network", "create",
                "--opt", "com.docker.network.bridge.enable_ip_masquerade=false", "--label",
                "io.crm-centric.ci-owner=" + (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") ?? "local"), name + "_fixture");
            networkId = network.Output.Trim();
            await ContainerImages.Docker("run", "-d", "--name", name, "--network", networkId, "--user", uid + ":" + gid,
                "--cap-drop", "ALL", "--publish", "127.0.0.1::8200",
                "--tmpfs", $"/openbao/data:rw,noexec,nosuid,nodev,uid={uid},gid={gid},mode=0700",
                "--volume", tlsDirectory + ":/openbao/tls:ro",
                "--volume", Path.Combine(ContainerImages.Root, "infra/openbao/openbao.hcl") + ":/openbao/config.hcl:ro",
                "--entrypoint", "bao", ContainerImages.Pins["OPENBAO_IMAGE"], "server", "-config=/openbao/config.hcl");
            container = name;
        }
        await RefreshAddressAsync();
        await WaitForHealthAsync(501);
    }

    private async Task RefreshAddressAsync()
    {
        var port = await ContainerImages.Docker("port", container, "8200/tcp");
        Address = new Uri("https://" + port.Output.Trim() + "/");
    }

    private async Task WaitForHealthAsync(int status)
    {
        using var client = CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                using var health = await client.GetAsync("v1/sys/health", deadline.Token);
                if ((int)health.StatusCode == status) return;
            }
            catch (HttpRequestException) when (!deadline.IsCancellationRequested) { /* Listener is starting. */ }
            await Task.Delay(100, deadline.Token);
        }
    }

    private Task<ContainerImages.Capture> Compose(params string[] args) =>
        ContainerImages.Docker(true, ["compose", "--project-name", name, "--file", "infra/openbao/compose.test.yaml", .. args],
            null, new Dictionary<string, string>
            {
                ["OPENBAO_IMAGE"] = ContainerImages.Pins["OPENBAO_IMAGE"],
                ["BAO_TEST_UID"] = ContainerImages.RuntimeUid,
                ["BAO_TEST_GID"] = ContainerImages.RuntimeGid,
                ["BAO_TEST_DIR"] = fixtureDirectory
            });

    public async Task AssertDedicatedNetworkAsync()
    {
        var attached = await ContainerImages.Docker("inspect", "--format",
            "{{range $name, $_ := .NetworkSettings.Networks}}{{$name}}{{end}}", container);
        Xunit.Assert.Equal(name + "_fixture", attached.Output.Trim());
        var peers = await ContainerImages.Docker("network", "inspect", "--format", "{{len .Containers}}", attached.Output.Trim());
        Xunit.Assert.Equal("1", peers.Output.Trim());
    }

    public async Task RestartSealedAsync()
    {
        await Compose("restart", "openbao");
        await RefreshAddressAsync();
        await WaitForHealthAsync(503);
    }

    public async Task WaitForContainerHealthAsync(string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var state = await ContainerImages.Docker("inspect", "--format", "{{.State.Health.Status}}", container);
            if (state.Output.Trim() == expected) return;
            await Task.Delay(250, deadline.Token);
        }
    }

    public async Task AssertCleanRuntimeEvidenceAsync(string value)
    {
        var forbidden = new List<string>(shares) { operatorToken!, value };
        forbidden.AddRange(shares.Select(share => Convert.ToHexString(Convert.FromBase64String(share)).ToLowerInvariant()));
        forbidden.AddRange(File.ReadAllLines(Path.Combine(tlsDirectory, "server.key")).Where(line => !line.StartsWith('-')));
        var pin = ContainerImages.Pins["OPENBAO_IMAGE"];
        foreach (var args in new string[][] { ["inspect", container], ["logs", container], ["image", "inspect", pin], ["history", "--no-trunc", pin] })
        {
            var capture = await ContainerImages.Docker(false, args);
            Xunit.Assert.Equal(0, capture.ExitCode);
            var evidence = capture.Output + capture.Error;
            Xunit.Assert.False(string.IsNullOrWhiteSpace(evidence));
            var leaked = forbidden.Any(secret => evidence.Contains(secret, StringComparison.Ordinal));
            Xunit.Assert.False(leaked, "Fixture secret present in runtime evidence.");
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

    public async Task<OpenBaoFixture> RestoreToIsolatedTargetAsync(byte[] snapshot, bool retainQuorum = true)
    {
        var target = new OpenBaoFixture();
        try
        {
            await target.StartAsync();
            await target.InitializeAsync();
            await target.UnsealAsync();
            using var client = target.CreateOperatorClient();
            using var body = new ByteArrayContent(snapshot);
            using var response = await client.PostAsync("v1/sys/storage/raft/snapshot-force", body);
            response.EnsureSuccessStatusCode();
            await target.WaitForHealthAsync(503);
            target.operatorToken = operatorToken;
            Array.Clear(target.shares);
            target.shares = shares.Take(retainQuorum ? 2 : 1).ToArray();
            return target;
        }
        catch
        {
            await target.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (useIsolatedCompose)
            {
                await Compose("down", "--volumes");
                return;
            }
            var existing = await ContainerImages.Docker("ps", "-aq", "--filter", "name=^/" + name + "$");
            if (!string.IsNullOrWhiteSpace(existing.Output))
                await ContainerImages.Docker("rm", "--force", "--volumes", name);
            if (networkId is not null)
            {
                await ContainerImages.Docker("network", "rm", networkId);
                networkId = null;
            }
        }
        finally
        {
            if (Directory.Exists(fixtureDirectory)) Directory.Delete(fixtureDirectory, recursive: true);
            Authority?.Dispose();
            operatorToken = null;
            Array.Clear(shares);
        }
    }
}
