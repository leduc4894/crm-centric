using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationWorkerPumpTests
{
    [Theory]
    [InlineData("INSTALL_PERMIT_ISSUE_UNKNOWN")]
    [InlineData("INSTALL_PERMIT_COMMIT_UNKNOWN")]
    public void Ambiguous_permit_commit_keeps_work_recoverable(string reason)
    {
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",BootstrapFailureClassification.Reason(new InvalidOperationException(reason)));
    }

    [Fact]
    public void Runtime_rejects_multiple_database_hosts_before_opening_connections()
    {
        var error=Assert.Throws<BootstrapProcessingException>(() => new InstallationWorkerRuntime(
            "Host=db-one.example,db-two.example;Database=fixture;Username=fixture", "app", new TestLog()));
        Assert.Equal("INSTALL_WORKER_CONFIGURATION_INVALID",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
    }

    [Theory]
    [InlineData("Pooling=true;Maximum Pool Size=1")]
    [InlineData("Pooling=true;Maximum Pool Size=2")]
    [InlineData("Pooling=true;Maximum Pool Size=1;Minimum Pool Size=10")]
    [InlineData("Pooling=true;Maximum Pool Size=3;Minimum Pool Size=10")]
    public void Runtime_rejects_unsafe_pool_configuration_with_safe_reason(string pool)
    {
        var error=Assert.Throws<BootstrapProcessingException>(() => new InstallationWorkerRuntime(
            $"Host=database.example;Database=fixture;Username=fixture;{pool}", "app", new TestLog()));
        Assert.Equal("INSTALL_WORKER_CONFIGURATION_INVALID",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
    }

    private sealed class TestLog : ILogger
    {
        public readonly List<string> Messages=[];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? exception,Func<TState,Exception?,string> formatter)
        { Assert.Null(exception); Messages.Add(formatter(state,exception)); }
    }

    [Fact]
    public async Task Pump_processes_consent_requests_with_an_independent_cursor()
    {
        var log=new TestLog(); var seen=new List<Guid?>(); var next=Guid.NewGuid();
        var pump=new InstallationWorkerPump((_,_) => Task.FromResult<Guid?>(null),(_,_) => Task.FromResult<Guid?>(null),log,
            (cursor,_) => { seen.Add(cursor); return Task.FromResult<Guid?>(seen.Count==1 ? next : null); });
        await pump.RunOnceAsync(default); await pump.RunOnceAsync(default);
        Assert.Equal(new Guid?[] { null,next },seen); Assert.Empty(log.Messages);
    }

    [Fact]
    public async Task Cycles_both_phases_with_independent_cursors_and_recovers_after_failure()
    {
        var log=new TestLog(); var first=Guid.NewGuid(); var second=Guid.NewGuid();
        var manifestCursors=new List<Guid?>(); var schemaCursors=new List<Guid?>();
        var pump=new InstallationWorkerPump((cursor,_) =>
        {
            manifestCursors.Add(cursor);
            if (manifestCursors.Count==2) throw new InvalidOperationException("private failure detail");
            return Task.FromResult<Guid?>(manifestCursors.Count==1 ? first : null);
        },(cursor,_) => { schemaCursors.Add(cursor); return Task.FromResult<Guid?>(schemaCursors.Count==1 ? second : null); },log);
        await pump.RunOnceAsync(default);
        await pump.RunOnceAsync(default);
        await pump.RunOnceAsync(default);
        Assert.Equal(new Guid?[] { null,first,first },manifestCursors);
        Assert.Equal(new Guid?[] { null,second,null },schemaCursors);
        Assert.Single(log.Messages);
        Assert.Contains("INSTALL_WORKER_SCAN_FAILED",log.Messages[0]);
        Assert.DoesNotContain("private failure detail",log.Messages[0]);
    }

    [Fact]
    public async Task Cancellation_stops_without_starting_the_other_phase_or_logging_failure()
    {
        var log=new TestLog(); var called=false; using var cancel=new CancellationTokenSource();
        var pump=new InstallationWorkerPump((_,_) => { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); },
            (_,_) => { called=true; return Task.FromResult<Guid?>(null); },log);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.RunOnceAsync(cancel.Token));
        Assert.False(called); Assert.Empty(log.Messages);
    }

    [Fact]
    public async Task Scheduled_pump_runs_again_and_stops_on_cancellation()
    {
        var log=new TestLog(); using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(5)); var cycles=0;
        var pump=new InstallationWorkerPump((_,_) => Task.FromResult<Guid?>(null),(_,_) =>
        {
            if (++cycles==2) cancel.Cancel();
            return Task.FromResult<Guid?>(null);
        },log);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.RunAsync(TimeSpan.FromSeconds(1),cancel.Token));
        Assert.Equal(2,cycles); Assert.Empty(log.Messages);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pump.RunAsync(TimeSpan.Zero,default));
    }

    [Fact]
    public async Task Known_commit_failure_keeps_its_reason_and_original_correlation_without_exception_details()
    {
        var log=new TestLog(); var correlation=Guid.NewGuid();
        var pump=new InstallationWorkerPump((_,_) => throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,new InvalidOperationException("sensitive detail")),
            (_,_) => Task.FromResult<Guid?>(null),log);
        await pump.RunOnceAsync(default);
        var entry=Assert.Single(log.Messages);
        Assert.Contains("INSTALL_COMMIT_UNKNOWN",entry); Assert.Contains(correlation.ToString(),entry);
        Assert.DoesNotContain("sensitive detail",entry);
    }
}
