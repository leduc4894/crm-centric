using System.Diagnostics;
using System.Runtime.InteropServices;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationSshInputTests
{
    [Fact]
    public void Only_validated_linux_x64_abi_allows_native_open()
    {
        InstallationSshInput.RequirePlatform(true,Architecture.X64);
        Assert.Throws<PlatformNotSupportedException>(()=>InstallationSshInput.RequirePlatform(false,Architecture.X64));
        foreach (var architecture in Enum.GetValues<Architecture>().Where(a=>a!=Architecture.X64))
            Assert.Throws<PlatformNotSupportedException>(()=>InstallationSshInput.RequirePlatform(true,architecture));
    }

    [Fact]
    public async Task Child_keeps_its_snapshot_after_caller_timeout_and_disposal()
    {
        var directory=Directory.CreateTempSubdirectory("ssh-lifetime-").FullName;
        try
        {
            var source=Path.Combine(directory,"input");
            await File.WriteAllTextAsync(source,"original");
            File.SetUnixFileMode(source,(UnixFileMode)384);
            using var identity=InstallationSshInput.Open(source,512);
            using var host=InstallationSshInput.Open(source,512);
            var identityPath=identity.Path;
            var hostPath=host.Path;
            static async Task<string?> InodeAsync(string path)
            {
                var start=new ProcessStartInfo("/usr/bin/stat") { RedirectStandardOutput=true,RedirectStandardError=true };
                foreach (var arg in new[]{"-L","-c","%d:%i","--",path}) start.ArgumentList.Add(arg);
                using var stat=Process.Start(start)!;
                var value=await stat.StandardOutput.ReadToEndAsync();
                await stat.WaitForExitAsync();
                return stat.ExitCode==0 ? value.Trim() : null;
            }
            var identityInode=await InodeAsync(identityPath);
            var hostInode=await InodeAsync(hostPath);
            Assert.NotNull(identityInode);
            Assert.NotNull(hostInode);
            var start=new ProcessStartInfo("/usr/bin/python3") { RedirectStandardInput=true,RedirectStandardOutput=true };
            foreach (var arg in new[]{"-I","-c","import sys; sys.stdin.buffer.read(1); print(open(sys.argv[1]).read(),open(sys.argv[2]).read(),flush=True); sys.stdin.buffer.read(1)",identityPath,hostPath})
                start.ArgumentList.Add(arg);
            using var child=Process.Start(start)!;
            try
            {
                var reaped=InstallationSshInput.RetainUntilExitAsync(child,identity,host);
                await Assert.ThrowsAsync<TimeoutException>(()=>reaped.WaitAsync(TimeSpan.FromMilliseconds(25)));
                identity.Dispose();
                host.Dispose();
                using var different=File.OpenRead(source);
                await child.StandardInput.BaseStream.WriteAsync(new byte[]{1});
                await child.StandardInput.BaseStream.FlushAsync();
                Assert.Equal("original original",await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2)));
                child.StandardInput.Close();
                await reaped.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.NotEqual(identityInode,await InodeAsync(identityPath));
                Assert.NotEqual(hostInode,await InodeAsync(hostPath));
            }
            finally { if (!child.HasExited) child.Kill(); await child.WaitForExitAsync(); }
        }
        finally { Directory.Delete(directory,true); }
    }

    [Fact]
    public async Task Snapshot_rejects_fifo_links_unsafe_directory_and_oversized_file_and_survives_replacement()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var directory=Directory.CreateTempSubdirectory("delivery-snapshot-").FullName;
        try
        {
            var file=Path.Combine(directory,"input");
            using (var fifo=Process.Start("mkfifo",["-m","600",file])!) await fifo.WaitForExitAsync();
            await Task.Run(()=>Assert.Throws<InvalidDataException>(()=>InstallationSshInput.Open(file,512))).WaitAsync(TimeSpan.FromSeconds(2));
            File.Delete(file);
            await File.WriteAllBytesAsync(file,new byte[513]);
            File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidDataException>(()=>InstallationSshInput.Open(file,512));
            await File.WriteAllTextAsync(file,"verified bytes");
            File.CreateSymbolicLink(file+".link",file);
            Assert.Throws<InvalidDataException>(()=>InstallationSshInput.Open(file+".link",512));
            File.SetUnixFileMode(directory,(UnixFileMode)511);
            Assert.Throws<InvalidDataException>(()=>InstallationSshInput.Open(file,512));
            File.SetUnixFileMode(directory,(UnixFileMode)448);
            using var snapshot=InstallationSshInput.Open(file,512);
            File.Move(file,file+".old");
            await File.WriteAllTextAsync(file,"new bytes");
            await File.WriteAllTextAsync(file+".old","modified old inode");
            Assert.Equal("verified bytes",await File.ReadAllTextAsync(snapshot.Path));
            Assert.Throws<UnauthorizedAccessException>(()=>File.WriteAllText(snapshot.Path,"overwrite snapshot"));
        }
        finally { Directory.Delete(directory,true); }
    }
}
