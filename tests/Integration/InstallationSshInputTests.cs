using System.Diagnostics;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationSshInputTests
{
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
