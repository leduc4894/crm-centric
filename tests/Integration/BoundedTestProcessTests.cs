using System.Diagnostics;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class BoundedTestProcessTests
{
    [Fact]
    public async Task Timeout_kills_the_child_process()
    {
        var result = await BoundedTestProcess.RunAsync(new ProcessStartInfo("/bin/sleep", "30"), TimeSpan.FromMilliseconds(250));
        Assert.True(result.TimedOut);
        Assert.Throws<ArgumentException>(() => { using var ignored = Process.GetProcessById(result.ProcessId); });
    }

    [Fact]
    public async Task Completed_child_reports_exit_code()
    {
        var result = await BoundedTestProcess.RunAsync(new ProcessStartInfo("/bin/true"), TimeSpan.FromSeconds(5));
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
    }
}
