using Integration.Fixtures;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectRestoreFenceTests
{
    [Fact]
    public async Task RootGrantedProcessCannotReuseGrantAfterRestartAndExclusiveRestoreWaitsForLease()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateDirectory(Path.Combine("/dev/shm", "direct-restore-fence-" + Guid.NewGuid().ToString("N")));
        var image = ContainerImages.Pins["POSTGRES_IMAGE"];
        async Task Root(params string[] args) => await ContainerImages.Docker(["run", "--rm", "--network", "none", "--user", "0:0",
            "--mount", $"type=bind,source={directory.FullName},target=/fence", "--entrypoint", "/bin/sh", image, "-c", args[0], "sh", .. args.Skip(1)]);
        try
        {
            await Root("chown 0:0 /fence && chmod 755 /fence && touch /fence/lock && chmod 644 /fence/lock");
            using var first = new DirectRestoreFence(directory.FullName);
            Assert.Null(first.TryAcquire());
            await Root("printf 'crm-direct-restore-v1\\n%s\\n%s\\n' \"$1\" \"$2\" > /fence/grant && chmod 644 /fence/grant", first.Challenge, new string('a',64));
            using var lease = Assert.IsAssignableFrom<IDisposable>(first.TryAcquire());
            using var restarted = new DirectRestoreFence(directory.FullName);
            Assert.Null(restarted.TryAcquire());
            var exclusive = ContainerImages.Docker("run", "--rm", "--network", "none", "--user", "0:0", "--mount",
                $"type=bind,source={directory.FullName},target=/fence", "--entrypoint", "/usr/bin/flock", image,
                "-x", "/fence/lock", "/bin/sh", "-c", "touch /fence/exclusive");
            await Task.Delay(1000);
            Assert.False(File.Exists(Path.Combine(directory.FullName,"exclusive")));
            lease.Dispose();
            await exclusive.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(File.Exists(Path.Combine(directory.FullName,"exclusive")));
            await Root("chmod 666 /fence/grant");
            Assert.Null(first.TryAcquire());
            await Root("chmod 644 /fence/grant && chown \"$1:$2\" /fence/grant", ContainerImages.RuntimeUid, ContainerImages.RuntimeGid);
            Assert.Null(first.TryAcquire());
            await Root("rm /fence/grant && ln -s /etc/passwd /fence/grant");
            Assert.Null(first.TryAcquire());
            await Root("rm /fence/grant && chmod 777 /fence");
            Assert.Null(first.TryAcquire());
            await Root("chmod 755 /fence");
        }
        finally
        {
            await Root("rm -f /fence/grant /fence/lock /fence/exclusive && chown \"$1:$2\" /fence", ContainerImages.RuntimeUid, ContainerImages.RuntimeGid);
            directory.Delete();
        }
    }
}
