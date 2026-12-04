using System.Net;
using System.Net.Sockets;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Integration.Fixtures;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; }
    public string? TlsAuthorityPath { get; }
    private readonly string? tlsDirectory;

    public PostgresFixture(bool stableHostPort = false, bool durableCommits = false, bool tls = false)
    {
        if (tls)
        {
            tlsDirectory = Path.Combine(Path.GetTempPath(), "projection-db-tls-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tlsDirectory);
            TlsAuthorityPath = Path.Combine(tlsDirectory, "ca.pem");
        }
        Container = CreateContainer(stableHostPort, durableCommits, TlsAuthorityPath);
    }

    private static PostgreSqlContainer CreateContainer(bool stableHostPort, bool durableCommits, string? caPath)
    {
        var builder = new PostgreSqlBuilder(
            ContainerImages.Pins["POSTGRES_IMAGE"])
            .WithPassword(Guid.NewGuid().ToString("N"));
        var settings = new List<string>();
        if (caPath is not null)
        {
            using var caKey = System.Security.Cryptography.RSA.Create(2048);
            var caRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Projection Test CA", caKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
            caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign, true));
            using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            using var key = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var names = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder(); names.AddDnsName("localhost"); request.CertificateExtensions.Add(names.Build());
            using var cert = request.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            File.WriteAllText(caPath, ca.ExportCertificatePem());
            var mode = DotNet.Testcontainers.Configurations.UnixFileModes.UserRead | DotNet.Testcontainers.Configurations.UnixFileModes.UserWrite;
            builder = builder.WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(cert.ExportCertificatePem()), "/tmp/server.crt", 999, 999, mode)
                .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()), "/tmp/server.key", 999, 999, mode);
            settings.AddRange(["-c", "ssl=on", "-c", "ssl_cert_file=/tmp/server.crt", "-c", "ssl_key_file=/tmp/server.key"]);
        }
        if (durableCommits)
            settings.AddRange(["-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on"]);
        if (settings.Count > 0) builder = builder.WithCommand(settings.ToArray());
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner)
            builder = builder.WithLabel("io.crm-centric.ci-owner", owner);
        if (stableHostPort)
        {
            // Docker can reassign dynamic mappings on restart. Outage tests need
            // the same dependency address for the lifetime of their API host.
            using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            builder = builder.WithPortBinding(((IPEndPoint)reservation.LocalEndPoint!).Port, 5432);
        }
        return builder.Build();
    }

    public string MigrationConnectionString { get; private set; } = "";
    public string ApplicationConnectionString { get; private set; } = "";
    public string ApplicationRole { get; } = "app-\"" + Guid.NewGuid().ToString("N");
    public string MigrationRole { get; } = "migrator_" + Guid.NewGuid().ToString("N");
    public string DatabaseName { get; } = "test_" + Guid.NewGuid().ToString("N");
    public string AdminConnectionString => new NpgsqlConnectionStringBuilder(Container.GetConnectionString())
        { Database = DatabaseName }.ConnectionString;
    public static string Quote(string identifier) => new NpgsqlCommandBuilder().QuoteIdentifier(identifier);

    public async Task InitializeAsync()
    {
        await Container.StartAsync();
        await ContainerImages.CaptureImageEvidence(Container.Id, new NpgsqlConnectionStringBuilder(Container.GetConnectionString()).Password!);
        await using var admin = new NpgsqlConnection(Container.GetConnectionString());
        await admin.OpenAsync();
        var migrationPassword = Guid.NewGuid().ToString("N");
        var appPassword = Guid.NewGuid().ToString("N");
        // Passwords are generated hex values, never caller-controlled SQL or logged.
        await ExecuteAsync(admin, $"CREATE ROLE {Quote(MigrationRole)} LOGIN PASSWORD '{migrationPassword}' NOSUPERUSER NOBYPASSRLS; CREATE ROLE {Quote(ApplicationRole)} LOGIN PASSWORD '{appPassword}' NOSUPERUSER NOBYPASSRLS");
        await ExecuteAsync(admin, $"CREATE DATABASE {Quote(DatabaseName)}");
        await using var databaseAdmin = new NpgsqlConnection(AdminConnectionString);
        await databaseAdmin.OpenAsync();
        await ExecuteAsync(databaseAdmin, $"REVOKE ALL ON DATABASE {Quote(DatabaseName)} FROM PUBLIC; REVOKE ALL ON SCHEMA public FROM PUBLIC; GRANT CONNECT, CREATE ON DATABASE {Quote(DatabaseName)} TO {Quote(MigrationRole)}; GRANT CONNECT ON DATABASE {Quote(DatabaseName)} TO {Quote(ApplicationRole)}");
        MigrationConnectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString)
            { Username = MigrationRole, Password = migrationPassword }.ConnectionString;
        ApplicationConnectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString)
            { Username = ApplicationRole, Password = appPassword }.ConnectionString;
    }

    public static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await Container.DisposeAsync();
        if (tlsDirectory is not null) Directory.Delete(tlsDirectory, recursive: true);
    }
}
