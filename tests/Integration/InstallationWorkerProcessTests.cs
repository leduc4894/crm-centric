using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Integration;

public sealed class InstallationWorkerProcessTests
{
    [Fact]
    public async Task Issuer_worker_fails_closed_on_invalid_protected_profile()
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root); var marker=Guid.NewGuid().ToString("N");
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
#if DEBUG
        const string configuration="Debug";
#else
        const string configuration="Release";
#endif
        foreach (var arg in new[] { "run","--project","src/Platform.InstallationWorker","--no-build","-c",configuration,"--","--issuer-worker" }) start.ArgumentList.Add(arg);
        start.Environment["InstallationIssuer__ProfileFile"]=Path.Combine(Path.GetTempPath(),marker);
        using var process=Process.Start(start)!; var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); throw; }
        var output=await stdout; var error=await stderr;
        Assert.NotEqual(0,process.ExitCode); Assert.DoesNotContain(marker,output+error);
        using var diagnostic=JsonDocument.Parse(error.Trim());
        Assert.Equal("INSTALL_ISSUER_CONFIGURATION_INVALID",diagnostic.RootElement.GetProperty("reasonToken").GetString());
        Assert.Equal("issuer_worker_failed",diagnostic.RootElement.GetProperty("eventName").GetString());
        Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disable_reconciliation_process_fails_closed_on_invalid_protected_profile(bool daemon)
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root); var marker=Guid.NewGuid().ToString("N");
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
#if DEBUG
        const string configuration="Debug";
#else
        const string configuration="Release";
#endif
        foreach (var arg in new[] { "run","--project","src/Platform.InstallationWorker","--no-build","-c",configuration,"--" }) start.ArgumentList.Add(arg);
        foreach (var arg in daemon ? new[] { "--disable-worker" } : new[] { "--reconcile-disable",Guid.NewGuid().ToString(),Guid.NewGuid().ToString(),"6" }) start.ArgumentList.Add(arg);
        start.Environment["InstallationDisable__ProfileFile"]=Path.Combine(Path.GetTempPath(),marker);
        using var process=Process.Start(start)!; var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); throw; }
        var output=await stdout; var error=await stderr;
        Assert.NotEqual(0,process.ExitCode); Assert.DoesNotContain(marker,output+error);
        using var diagnostic=JsonDocument.Parse(error.Trim());
        Assert.Equal("INSTALL_DISABLE_CONFIGURATION_INVALID",diagnostic.RootElement.GetProperty("reasonToken").GetString());
        Assert.Equal(daemon ? "disable_worker_failed" : "disable_failed",diagnostic.RootElement.GetProperty("eventName").GetString());
        Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out _));
    }

    [Fact]
    public async Task Invalid_worker_configuration_fails_with_safe_correlated_diagnostic()
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var marker=Guid.NewGuid().ToString("N");
        var start=new ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
#if DEBUG
        const string configuration="Debug";
#else
        const string configuration="Release";
#endif
        foreach (var arg in new[] { "run","--project","src/Platform.InstallationWorker","--no-build","-c",configuration }) start.ArgumentList.Add(arg);
        start.Environment["ConnectionStrings__InstallationWorker"]=$"Host=one.example,two.example;Database=fixture;Username=fixture;Password={marker}";
        start.Environment["Database__ApplicationRole"]="app";
        using var process=Process.Start(start)!;
        var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); throw; }
        var output=await stdout; var error=await stderr;
        Assert.NotEqual(0,process.ExitCode); Assert.DoesNotContain(marker,output); Assert.DoesNotContain(marker,error);
        using var diagnostic=JsonDocument.Parse(error.Trim());
        Assert.Equal("INSTALL_WORKER_CONFIGURATION_INVALID",diagnostic.RootElement.GetProperty("reasonToken").GetString());
        Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out var correlation));
        Assert.NotEqual(Guid.Empty,correlation);
    }
}
