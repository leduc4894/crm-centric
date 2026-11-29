using System.Text.Json;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class InstallationWorkerImageTests
{
    [Fact]
    public async Task Worker_image_runs_as_nonroot_and_fails_closed_without_configuration()
    {
        var image="crm-install-worker-test-"+Guid.NewGuid().ToString("N");
        try
        {
            await ContainerImages.BuildSerialized("build","--file","infra/docker/InstallationWorker.Dockerfile",
                "--build-arg","DOTNET_SDK_IMAGE="+ContainerImages.Pins["DOTNET_SDK_IMAGE"],
                "--build-arg","DOTNET_RUNTIME_IMAGE="+ContainerImages.Pins["DOTNET_RUNTIME_IMAGE"],"--tag",image,".");
            var inspect=await ContainerImages.Docker("image","inspect","--format","{{.Config.User}}",image);
            Assert.Equal("10001:10001",inspect.Output.Trim());
            var run=await ContainerImages.Docker(false,"run","--rm","--network","none",image);
            Assert.NotEqual(0,run.ExitCode);
            using var diagnostic=JsonDocument.Parse(run.Error.Trim());
            Assert.Equal("INSTALL_WORKER_CONFIGURATION_INVALID",diagnostic.RootElement.GetProperty("reasonToken").GetString());
            Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out var correlation)); Assert.NotEqual(Guid.Empty,correlation);
        }
        finally { await ContainerImages.Docker(false,"image","rm","--force",image); }
    }
}
