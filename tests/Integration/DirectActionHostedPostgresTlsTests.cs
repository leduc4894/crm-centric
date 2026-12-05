using Microsoft.Extensions.Configuration;
using Xunit;

namespace Integration;

public sealed class DirectActionHostedPostgresTlsTests
{
    [Fact]
    public async Task HostedWorkerVerifiesPostgresCaAndHostname()
    {
        await using var fixture = await DirectActionHostedTlsFixture.StartAsync();
        await fixture.AssertHostConnectsWithVerifiedServerAsync();
        await fixture.AssertHostRejectsHostnameMismatchAsync();
        await fixture.AssertHostRejectsUntrustedCaAsync();
    }
}

internal sealed class DirectActionHostedTlsFixture : IAsyncDisposable
{
    private readonly Testcontainers.PostgreSql.PostgreSqlContainer container;
    private readonly string directory;
    private readonly string trustedCa;
    private readonly string wrongCa;
    private DirectActionHostedTlsFixture(Testcontainers.PostgreSql.PostgreSqlContainer container, string directory, string trustedCa, string wrongCa)
        => (this.container, this.directory, this.trustedCa, this.wrongCa) = (container, directory, trustedCa, wrongCa);

    public static async Task<DirectActionHostedTlsFixture> StartAsync()
    {
        using var caKey = System.Security.Cryptography.RSA.Create(2048);
        var caRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Test CA", caKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var serverKey = System.Security.Cryptography.RSA.Create(2048);
        var serverRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", serverKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var names = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder(); names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        using var server = serverRequest.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        using var wrongKey = System.Security.Cryptography.RSA.Create(2048);
        var wrongRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Other CA", wrongKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var other = wrongRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var dir = Path.Combine(Path.GetTempPath(), "crm-worker-tls-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir); File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var caPath = Path.Combine(dir, "ca.pem"); var wrongPath = Path.Combine(dir, "wrong.pem");
        await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem()); await File.WriteAllTextAsync(wrongPath, other.ExportCertificatePem());
        var mode = DotNet.Testcontainers.Configurations.UnixFileModes.UserRead | DotNet.Testcontainers.Configurations.UnixFileModes.UserWrite;
        var pg = new Testcontainers.PostgreSql.PostgreSqlBuilder(Integration.Fixtures.ContainerImages.Pins["POSTGRES_IMAGE"])
            .WithPassword(Guid.NewGuid().ToString("N"))
            .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(server.ExportCertificatePem()), "/tmp/server.crt", 999, 999, mode)
            .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(serverKey.ExportPkcs8PrivateKeyPem()), "/tmp/server.key", 999, 999, mode)
            .WithCommand("-c", "ssl=on", "-c", "ssl_cert_file=/tmp/server.crt", "-c", "ssl_key_file=/tmp/server.key")
            .Build();
        await pg.StartAsync();
        return new(pg, dir, caPath, wrongPath);
    }

    internal string ContainerConnectionString => container.GetConnectionString();
    internal string TrustedCa => trustedCa;
    internal string DirectoryPath => directory;

    public async Task AssertHostConnectsWithVerifiedServerAsync()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunHostAsync("localhost", trustedCa));
        Assert.Equal("DIRECT_ACTION_WORKER_ROLE_INVALID", ex.Message);
    }
    public async Task AssertHostRejectsHostnameMismatchAsync() => Assert.IsType<Npgsql.NpgsqlException>(await Record.ExceptionAsync(() => RunHostAsync("127.0.0.1", trustedCa)));
    public async Task AssertHostRejectsUntrustedCaAsync() => Assert.IsType<Npgsql.NpgsqlException>(await Record.ExceptionAsync(() => RunHostAsync("localhost", wrongCa)));

    private async Task RunHostAsync(string hostname, string ca)
    {
        var db = new Npgsql.NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Host = hostname, SslMode = Npgsql.SslMode.VerifyFull, RootCertificate = ca, Pooling = false };
        var app = new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = "unrelated_app" };
        string Secret(string name, string value)
        {
            var path = Path.Combine(directory, name); File.WriteAllText(path, value);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); return path;
        }
        var settings = new Dictionary<string,string?> {
            ["ConnectionStrings:Platform"] = app.ConnectionString,
            ["DirectActions:Worker:DatabaseFile"] = Secret("database", db.ConnectionString),
            ["DirectActions:Worker:IntervalSeconds"] = "1", ["DirectActions:Worker:BaoOrigin"] = "https://localhost",
            ["DirectActions:Worker:ReaderRole"] = "reader", ["DirectActions:Worker:TransitRole"] = "transit",
            ["DirectActions:Worker:ReaderRoleIdFile"] = Secret("reader-id", "reader"), ["DirectActions:Worker:TransitRoleIdFile"] = Secret("transit-id", "transit"),
            ["DirectActions:Worker:ReaderWrapperFile"] = Path.Combine(directory, "reader-wrapper"), ["DirectActions:Worker:TransitWrapperFile"] = Path.Combine(directory, "transit-wrapper"),
            ["DirectActions:Worker:TransitProbeCiphertextFile"] = Secret("probe", "probe")
        };
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        await using var host = new Platform.Api.Operations.DirectActionWorkerHost(config, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var method = typeof(Platform.Api.Operations.DirectActionWorkerHost).GetMethod("RunConfiguredAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(host, [CancellationToken.None])!;
    }
    public async ValueTask DisposeAsync() { await container.DisposeAsync(); Directory.Delete(directory, recursive: true); }
}
