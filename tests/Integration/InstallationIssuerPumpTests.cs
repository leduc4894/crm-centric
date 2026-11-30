using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationIssuerPumpTests
{
    [Fact]
    public async Task Failure_is_reported_and_other_tenants_continue_across_pages()
    {
        var first=Guid.NewGuid(); var second=Guid.NewGuid(); var cursor=Guid.NewGuid();
        var seen=new List<Guid>(); var errors=new List<Guid>(); var scans=new List<Guid?>();
        var pump=new InstallationIssuerPump((after,_) => {
            scans.Add(after);
            return Task.FromResult(after is null ? new InstallationIssuerPage(cursor,[first,second]) : new InstallationIssuerPage(null,[]));
        },(tenant,_) => {
            seen.Add(tenant);
            return tenant==first ? Task.FromException<bool>(new InvalidOperationException("fixture")) : Task.FromResult(true);
        },(tenant,_) => errors.Add(tenant));
        await pump.RunOnceAsync(default); await pump.RunOnceAsync(default); await pump.RunOnceAsync(default);
        Assert.Equal(new[] { first,second,first,second },seen);
        Assert.Equal(new[] { first,first },errors); Assert.Equal(new Guid?[] { null,cursor,null },scans);
    }
}
