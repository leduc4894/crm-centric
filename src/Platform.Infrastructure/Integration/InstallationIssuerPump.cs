namespace Platform.Infrastructure.Integration;

internal sealed class InstallationIssuerPump(Func<Guid?,CancellationToken,Task<InstallationIssuerPage>> scan,
    Func<Guid,CancellationToken,Task<bool>> process,Action<Guid,Exception> report,Guid? initialCursor=null)
{
    private Guid? cursor=initialCursor;
    internal Guid? Cursor => cursor;
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var page=await scan(cursor,ct);
        foreach (var tenant in page.Tenants)
        {
            ct.ThrowIfCancellationRequested();
            try { await process(tenant,ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { report(tenant,error); }
        }
        cursor=page.NextCursor;
    }
}
