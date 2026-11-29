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
    var connection=Environment.GetEnvironmentVariable("ConnectionStrings__InstallationWorker") ?? "";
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
