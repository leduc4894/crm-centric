using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Observability;

using var stop=new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler=(_,eventArgs) => { eventArgs.Cancel=true; stop.Cancel(); };
Console.CancelKeyPress+=cancelHandler;
using var terminate=OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM,context =>
{ context.Cancel=true; stop.Cancel(); });
try
{
    if (args.Length==1 && args[0]=="--issuer-worker")
    {
        Guid? cursor=null;
        while (true)
        {
            stop.Token.ThrowIfCancellationRequested();
            InstallationIssuerProfile profile;
            try { profile=InstallationIssuerProfile.Load(Environment.GetEnvironmentVariable("InstallationIssuer__ProfileFile") ?? ""); }
            catch (ArgumentException)
            {
                ProcessDiagnostic.Write(Console.Error,"crm-install-worker","issuer_worker_failed",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_ISSUER_CONFIGURATION_INVALID");
                return 1;
            }
            using (profile)
            {
                var pump=new InstallationIssuerPump(profile.ScanAsync,profile.RunAsync,
                    (_,error) => ProcessDiagnostic.Write(Console.Error,"crm-install-worker","issuer_reconcile_failed",
                        error is BootstrapProcessingException issue ? issue.CorrelationId.ToString("D") : Guid.NewGuid().ToString("D"),
                        reasonToken:error is BootstrapProcessingException known ? known.Reason : "INSTALL_ISSUER_UNAVAILABLE"),cursor);
                try { await pump.RunOnceAsync(stop.Token); cursor=pump.Cursor; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception) { ProcessDiagnostic.Write(Console.Error,"crm-install-worker","issuer_scan_failed",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_ISSUER_UNAVAILABLE"); }
            }
            await Task.Delay(TimeSpan.FromSeconds(5),stop.Token);
        }
    }
    if (args.Length==1 && args[0]=="--disable-worker")
    {
        Guid? cursor=null;
        while (true)
        {
            stop.Token.ThrowIfCancellationRequested();
            InstallationDisableProfile profile;
            try { profile=InstallationDisableProfile.Load(Environment.GetEnvironmentVariable("InstallationDisable__ProfileFile") ?? ""); }
            catch (ArgumentException)
            {
                ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_worker_failed",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_DISABLE_CONFIGURATION_INVALID");
                return 1;
            }
            using (profile)
            {
                var pump=new InstallationDisablePump(profile.ScanAsync,async (item,ct) => {
                    var completed=await profile.RunAsync(item.Tenant,item.Installation,item.Revision,ct);
                    if (!completed) ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_pending",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_DISABLE_PENDING");
                    return completed;
                },
                    (_,_) => ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_reconcile_failed",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_DISABLE_UNAVAILABLE"),cursor);
                try { await pump.RunOnceAsync(stop.Token); cursor=pump.Cursor; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception) { ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_scan_failed",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_DISABLE_UNAVAILABLE"); }
            }
            await Task.Delay(TimeSpan.FromSeconds(5),stop.Token);
        }
    }
    if (args.Length!=0)
    {
        var correlation=Guid.NewGuid();
        try
        {
            if (args.Length!=4 || args[0]!="--reconcile-disable" || !Guid.TryParseExact(args[1],"D",out var tenant) || tenant==Guid.Empty ||
                !Guid.TryParseExact(args[2],"D",out var installation) || installation==Guid.Empty ||
                !long.TryParse(args[3],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var revision) || revision<1)
                throw new ArgumentException();
            var path=Environment.GetEnvironmentVariable("InstallationDisable__ProfileFile") ?? throw new ArgumentException();
            using var profile=InstallationDisableProfile.Load(path);
            if (!await profile.RunAsync(tenant,installation,revision,stop.Token))
            {
                ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_pending",correlation.ToString("D"),reasonToken:"INSTALL_DISABLE_PENDING");
                return 2;
            }
            ProcessDiagnostic.Write(Console.Out,"crm-install-worker","disable_completed",correlation.ToString("D"),status:"completed");
            return 0;
        }
        catch (ArgumentException)
        {
            ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_failed",correlation.ToString("D"),reasonToken:"INSTALL_DISABLE_CONFIGURATION_INVALID");
            return 1;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            ProcessDiagnostic.Write(Console.Error,"crm-install-worker","disable_failed",correlation.ToString("D"),reasonToken:"INSTALL_DISABLE_UNAVAILABLE");
            return 1;
        }
    }
    var connection=WorkerConnectionConfiguration.Read();
    var applicationRole=Environment.GetEnvironmentVariable("Database__ApplicationRole") ?? "";
    await using var runtime=new InstallationWorkerRuntime(connection,applicationRole,new WorkerLog());
    await runtime.RunAsync(TimeSpan.FromSeconds(5),stop.Token);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    ProcessDiagnostic.Write(Console.Out,"crm-install-worker","worker_stopped",Guid.NewGuid().ToString("D"),status:"stopped");
    return 0;
}
catch (BootstrapProcessingException error)
{
    var reason=error.Reason switch
    {
        "INSTALL_WORKER_CONFIGURATION_INVALID" or "INSTALL_WORKER_ALREADY_STARTED" or
        "INSTALL_WORKER_ROLE_UNSAFE" or "INSTALL_WORKER_UNAVAILABLE" => error.Reason,
        _ => "INSTALL_WORKER_UNAVAILABLE"
    };
    ProcessDiagnostic.Write(Console.Error,"crm-install-worker","worker_failed",error.CorrelationId.ToString("D"),reasonToken:reason);
    return 1;
}
catch (Exception)
{
    ProcessDiagnostic.Write(Console.Error,"crm-install-worker","worker_failed",Guid.NewGuid().ToString("D"),reasonToken:"INSTALL_WORKER_UNAVAILABLE");
    return 1;
}
finally { Console.CancelKeyPress-=cancelHandler; }

// Requires a trusted private mount; a writer who can replace the file or a
// parent directory during startup is outside this check's protection.
internal static class WorkerConnectionConfiguration
{
    internal static string Read()
    {
        try
        {
            var direct=Environment.GetEnvironmentVariable("ConnectionStrings__InstallationWorker");
            var path=Environment.GetEnvironmentVariable("InstallationWorker__ConnectionFile");
            if (string.IsNullOrEmpty(path)) return direct ?? "";
            if (!string.IsNullOrEmpty(direct) || !Path.IsPathFullyQualified(path) || OperatingSystem.IsWindows()) throw new ArgumentException();
            var file=new FileInfo(path);
            for (FileSystemInfo? entry=file; entry is not null; entry=entry is FileInfo f ? f.Directory : ((DirectoryInfo)entry).Parent)
                if (entry.LinkTarget is not null) throw new ArgumentException();
            if (!file.Exists || file.Length is <1 or >4096 || File.GetUnixFileMode(path)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite)) throw new ArgumentException();
            var value=File.ReadAllText(path);
            if (value.Length is <1 or >4096 || value.Contains('\0') || value.Contains('\n') || value.Contains('\r')) throw new ArgumentException();
            return value;
        }
        catch (Exception error)
        {
            throw new BootstrapProcessingException("INSTALL_WORKER_CONFIGURATION_INVALID",Guid.NewGuid(),error);
        }
    }
}

// Only structured reason/correlation fields are emitted; formatter, exception,
// configuration and arbitrary state are never written by this process logger.
internal sealed class WorkerLog : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => level>=LogLevel.Warning;
    public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter)
    {
        if (!IsEnabled(level)) return;
        string? reason=null; Guid correlation=default;
        if (state is IEnumerable<KeyValuePair<string,object?>> fields)
            foreach (var field in fields)
            {
                if (field.Key=="Reason") reason=field.Value as string;
                if (field.Key=="CorrelationId" && field.Value is Guid value) correlation=value;
            }
        reason=reason switch
        {
            "INSTALL_COMMIT_UNKNOWN" or "INSTALL_TRANSACTION_INVALID" or "INSTALL_GUARD_REJECTED" or "INSTALL_SIGNATURE_INVALID" or
            "INSTALL_LEASE_LOST" or "INSTALL_LEASE_UNAVAILABLE" or "INSTALL_MANIFEST_INVALID" or "INSTALL_INTERNAL_ERROR" or
            "INSTALL_FETCH_TIMEOUT" or "INSTALL_FETCH_TRANSPORT" or "INSTALL_FAILURE_NOT_RECORDED" or "INSTALL_FAILURE_STORE_UNAVAILABLE" or
            "INSTALL_WORKER_ROLE_UNSAFE" or "INSTALL_WORKER_UNAVAILABLE" or "INSTALL_WORKER_CONFIGURATION_INVALID" or
            "INSTALL_WORKER_ALREADY_STARTED" or "INSTALL_WORKER_SCAN_FAILED" or "INSTALL_BOOTSTRAP_FAILED" => reason,
            _ => "INSTALL_WORKER_UNAVAILABLE"
        };
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        ProcessDiagnostic.Write(Console.Error,"crm-install-worker","worker_warning",correlation.ToString("D"),reasonToken:reason);
    }
}
