using System.Security.Cryptography;
using Platform.Infrastructure.Secrets;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class DirectWorkerSecretFileTests
{
    private static void WritePrivate(string path, byte[] bytes)
    {
        using var file=new FileStream(path,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite });
        file.Write(bytes);
    }

    [Fact]
    public void ReadsRegularOwnerOnlyFile()
    {
        var directory=Directory.CreateTempSubdirectory("direct-secret-file-");
        try
        {
            var path=Path.Combine(directory.FullName,"value"); var expected=RandomNumberGenerator.GetBytes(32);
            WritePrivate(path,expected); var actual=DirectWorkerSecretFile.Read(path);
            Assert.True(CryptographicOperations.FixedTimeEquals(expected,actual));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void RejectsFinalAndParentSymlinks()
    {
        var directory=Directory.CreateTempSubdirectory("direct-secret-link-");
        try
        {
            var real=Path.Combine(directory.FullName,"real"); Directory.CreateDirectory(real);
            var path=Path.Combine(real,"value"); WritePrivate(path,RandomNumberGenerator.GetBytes(32));
            var fileLink=Path.Combine(directory.FullName,"file-link"); File.CreateSymbolicLink(fileLink,path);
            var dirLink=Path.Combine(directory.FullName,"dir-link"); Directory.CreateSymbolicLink(dirLink,real);
            Assert.Throws<UnauthorizedAccessException>(()=>DirectWorkerSecretFile.Read(fileLink));
            Assert.Throws<UnauthorizedAccessException>(()=>DirectWorkerSecretFile.Read(Path.Combine(dirLink,"value")));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void RejectsWritableUntrustedParentAndTraversal()
    {
        var directory=Directory.CreateTempSubdirectory("direct-secret-parent-");
        try
        {
            var path=Path.Combine(directory.FullName,"value"); WritePrivate(path,RandomNumberGenerator.GetBytes(32));
            File.SetUnixFileMode(directory.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupWrite);
            Assert.Throws<UnauthorizedAccessException>(()=>DirectWorkerSecretFile.Read(path));
            File.SetUnixFileMode(directory.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            Assert.Throws<UnauthorizedAccessException>(()=>DirectWorkerSecretFile.Read(Path.Combine(directory.FullName,"..",directory.Name,"value")));
        }
        finally { File.SetUnixFileMode(directory.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute); directory.Delete(true); }
    }

    [Fact]
    public async Task ParentReplacementRaceNeverReadsOtherDirectory()
    {
        var root=Directory.CreateTempSubdirectory("direct-secret-race-");
        var current=Path.Combine(root.FullName,"current"); var saved=Path.Combine(root.FullName,"saved"); var other=Path.Combine(root.FullName,"other");
        Directory.CreateDirectory(current); Directory.CreateDirectory(other);
        var expected=RandomNumberGenerator.GetBytes(32); var forbidden=RandomNumberGenerator.GetBytes(32);
        WritePrivate(Path.Combine(current,"value"),expected); WritePrivate(Path.Combine(other,"value"),forbidden);
        using var stop=new CancellationTokenSource();
        var churn=Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                Directory.Move(current,saved); Directory.CreateSymbolicLink(current,other);
                Thread.Yield(); Directory.Delete(current); Directory.Move(saved,current);
            }
        });
        try
        {
            for (var i=0;i<1000;i++)
            {
                try { var bytes=DirectWorkerSecretFile.Read(Path.Combine(current,"value")); Assert.True(CryptographicOperations.FixedTimeEquals(expected,bytes)); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        finally { stop.Cancel(); await churn; root.Delete(true); }
    }
    [Fact]
    public async Task DockerBindMountRejectsWrongOwnerAndAcceptsMatchingOwner()
    {
        var directory=Directory.CreateTempSubdirectory("direct-secret-bind-");
        try
        {
            var path=Path.Combine(directory.FullName,"value"); WritePrivate(path,RandomNumberGenerator.GetBytes(32));
            var image=ContainerImages.Pins["DOTNET_RUNTIME_IMAGE"];
            var uid=ContainerImages.RuntimeUid; var gid=ContainerImages.RuntimeGid;
            if (uid=="0")
            {
                var chown=await ContainerImages.Docker(false,["run","--rm","--network","none","--user","0:0","--cap-drop","ALL","--cap-add","CHOWN","--mount",$"type=bind,source={path},target=/tmp/direct-probe", "--entrypoint","/bin/chown",image,"65534:65534","/tmp/direct-probe"]);
                Assert.Equal(0,chown.ExitCode); uid=gid="65534";
            }
            var probe=Path.Combine(ContainerImages.Root,"tests/DirectWorkerSecretProbe/bin/Release/net10.0");
            async Task<int> Run(string user,string expected,bool privileged)
            {
                var args=new List<string> { "run","--rm","--network","none","--user",user,"--cap-drop","ALL" };
                if (privileged) { args.Add("--cap-add"); args.Add("DAC_OVERRIDE"); }
                args.AddRange(["--mount",$"type=bind,source={path},target=/tmp/direct-probe,readonly","--mount",$"type=bind,source={probe},target=/probe,readonly","--entrypoint","dotnet",image,"/probe/DirectWorkerSecretProbe.dll","/tmp/direct-probe",expected]);
                return (await ContainerImages.Docker(false,args.ToArray())).ExitCode;
            }
            Assert.Equal(0,await Run("0:0","reject",true));
            Assert.Equal(0,await Run(uid+":"+gid,"allow",false));
        }
        finally { directory.Delete(true); }
    }

    [System.Runtime.InteropServices.DllImport("libc",EntryPoint="mkfifo",SetLastError=true)]
    private static extern int MkFifo(string path,uint mode);

    [Fact]
    public void RejectsDirectoriesAndFifosWithoutBlocking()
    {
        var directory=Directory.CreateTempSubdirectory("direct-secret-kind-");
        try
        {
            var pipe=Path.Combine(directory.FullName,"pipe"); Assert.Equal(0,MkFifo(pipe,0x180));
            var clock=System.Diagnostics.Stopwatch.StartNew();
            Assert.Throws<UnauthorizedAccessException>(()=>DirectWorkerSecretFile.Read(pipe));
            Assert.Throws<UnauthorizedAccessException>(()=>DirectWorkerSecretFile.Read(directory.FullName));
            Assert.True(clock.Elapsed<TimeSpan.FromSeconds(2));
            Assert.Throws<FileNotFoundException>(()=>DirectWorkerSecretFile.Read(Path.Combine(directory.FullName,"missing")));
        }
        finally { directory.Delete(true); }
    }

}
