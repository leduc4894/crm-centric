namespace Platform.Infrastructure.Integration;

internal sealed class InstallationDisablePump(Func<Guid?,CancellationToken,Task<InstallationDisablePage>> scan,
    Func<PendingInstallationDisable,CancellationToken,Task<bool>> process,Action<PendingInstallationDisable,Exception> report,Guid? initialCursor=null)
{
    private Guid? cursor=initialCursor;
    internal Guid? Cursor => cursor;
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var page=await scan(cursor,ct);
        foreach (var item in page.Items)
        {
            ct.ThrowIfCancellationRequested();
            try { await process(item,ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { report(item,error); }
        }
        cursor=page.NextCursor;
    }
}
