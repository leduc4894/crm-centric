using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Api.Operations;
using Xunit;

namespace Integration;

public sealed class DirectProjectionWorkerSecurityTests
{
    [Fact]
    public async Task HostedProjectionRejectsUnverifiedDatabaseTlsBeforeConnecting()
    {
        var directory = Directory.CreateTempSubdirectory("projection-tls-");
        try
        {
            string Secret(string name, string value)
            {
                var path = Path.Combine(directory.FullName, name);
                using var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
                using var writer = new StreamWriter(file); writer.Write(value); return path;
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["ConnectionStrings:Platform"] = "Host=127.0.0.1;Port=1;Database=crm;Username=app;Password=synthetic",
                ["DirectEvents:Projection:DatabaseFile"] = Secret("db", "Host=127.0.0.1;Port=1;Database=crm;Username=worker;Password=synthetic;SSL Mode=Disable"),
                ["DirectEvents:Projection:IntervalSeconds"] = "1",
                ["DirectEvents:Projection:BaoOrigin"] = "https://localhost",
                ["DirectEvents:Projection:DecryptRole"] = "projection",
                ["DirectEvents:Projection:DecryptRoleIdFile"] = Secret("role", "synthetic"),
                ["DirectEvents:Projection:DecryptWrapperFile"] = Path.Combine(directory.FullName, "wrapper")
            }).Build();
            await using var host = new DirectProjectionWorkerHost(config, NullLoggerFactory.Instance);
            var method = typeof(DirectProjectionWorkerHost).GetMethod("RunConfiguredAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)method.Invoke(host, [CancellationToken.None])!);
            Assert.Equal("DIRECT_PROJECTION_CONFIGURATION_INVALID", error.Message);
        }
        finally { directory.Delete(true); }
    }
}
