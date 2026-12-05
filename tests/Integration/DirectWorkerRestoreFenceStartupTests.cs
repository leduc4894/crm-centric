using System.Text.Json;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class DirectWorkerRestoreFenceStartupTests
{
    [Fact]
    public async Task InvalidWorkerSwitchCannotStartProcess()
    {
        var result=await MigratorProcess.RunAsync(null,null,api:true,environment:new Dictionary<string,string?>
        { ["DirectCredentials__Worker__Enabled"]="unexpected" });
        Assert.Equal(1,result.ExitCode);
        using var diagnostic=JsonDocument.Parse(result.StandardError);
        Assert.Equal("DIRECT_WORKER_CONFIGURATION_INVALID",diagnostic.RootElement.GetProperty("reasonToken").GetString());
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.RootElement.GetProperty("correlationId").GetString()));
    }
}
