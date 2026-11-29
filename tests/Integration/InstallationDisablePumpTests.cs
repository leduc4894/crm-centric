using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationDisablePumpTests
{
    [Fact]
    public async Task Failure_is_reported_and_other_tenants_continue_across_pages()
    {
        var first=Guid.NewGuid(); var second=Guid.NewGuid(); var cursor=Guid.NewGuid();
        var seen=new List<Guid>(); var errors=new List<Guid>(); var scans=new List<Guid?>();
        var pump=new InstallationDisablePump((after,_) => {
            scans.Add(after);
            return Task.FromResult(after is null
                ? new InstallationDisablePage(cursor,[new(first,Guid.NewGuid(),1),new(second,Guid.NewGuid(),1)])
                : new InstallationDisablePage(null,[]));
        },(item,_) => {
            seen.Add(item.Tenant);
            return item.Tenant==first ? Task.FromException<bool>(new InvalidOperationException("fixture")) : Task.FromResult(true);
        },(item,_) => errors.Add(item.Tenant));
        await pump.RunOnceAsync(default); await pump.RunOnceAsync(default); await pump.RunOnceAsync(default);
        Assert.Equal(new[] { first,second,first,second },seen);
        Assert.Equal(new[] { first,first },errors); Assert.Equal(new Guid?[] { null,cursor,null },scans);
    }
}
