using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class BootstrapFailureLoggingTests
{
    private sealed class Capture : ILogger
    {
        public string? Message; public Exception? Exception;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { Message = formatter(state, exception); Exception = exception; }
    }

    [Fact]
    public void Logging_never_emits_exception_or_unrecognized_reason()
    {
        var log = new Capture(); var correlation = Guid.NewGuid();
        var error = new BootstrapProcessingException("untrusted-secret", correlation, new Exception("secret-in-inner"));
        BootstrapFailureLogging.Write(log, error);
        Assert.Null(log.Exception);
        Assert.DoesNotContain("secret", log.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INSTALL_BOOTSTRAP_FAILED", log.Message!);
        Assert.Contains(correlation.ToString(), log.Message!);
    }

    [Fact]
    public async Task Empty_correlation_is_replaced_for_closed_failure()
    {
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() =>
            InstallationBootstrapProcessor.ProcessAsync(null!, null!, null!, Guid.NewGuid(), Guid.NewGuid(), 1, "invalid", Guid.Empty, default));
        Assert.NotEqual(Guid.Empty, error.CorrelationId);
    }

    [Fact]
    public async Task Cancellation_before_processing_stays_cancellation()
    {
        using var source = new CancellationTokenSource(); source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstallationBootstrapProcessor.ProcessAsync(null!, null!, null!, Guid.NewGuid(), Guid.NewGuid(), 1, "invalid", Guid.NewGuid(), source.Token));
    }

    [Fact]
    public async Task Worker_scan_rejects_ambient_transaction_before_opening_connection()
    {
        using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationWorkerScan.ScanAsync(null!, null, 1,
            (_, _, _, _, _) => Task.CompletedTask, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default));
        Assert.Equal("INSTALL_TRANSACTION_INVALID", error.Reason);
        Assert.NotEqual(Guid.Empty, error.CorrelationId);
    }

    [Theory]
    [InlineData("Timeout", "INSTALL_FETCH_TIMEOUT")]
    [InlineData("Transport", "INSTALL_FETCH_TRANSPORT")]
    [InlineData("InvalidTarget", "INSTALL_MANIFEST_INVALID")]
    [InlineData("OriginDenied", "INSTALL_MANIFEST_INVALID")]
    [InlineData("AddressDenied", "INSTALL_MANIFEST_INVALID")]
    [InlineData("TooLarge", "INSTALL_MANIFEST_INVALID")]
    [InlineData("HttpStatus", "INSTALL_MANIFEST_INVALID")]
    public void Failure_classification_is_explicit_and_fail_closed(string failure, string expected)
    {
        Assert.Equal(expected, BootstrapFailureClassification.Reason(new ManifestFetchException(Enum.Parse<FetchFailure>(failure))));
        Assert.Equal("INSTALL_MANIFEST_INVALID", BootstrapFailureClassification.Reason(new IOException("unknown")));
    }
}
