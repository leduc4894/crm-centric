using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Platform.Infrastructure.Integration;

// Linux-specific by design. Keep a sealed anonymous copy alive until OpenSSH exits.
// The child opens /proc/<parent>/fd/N because OpenSSH closes inherited non-stdio fds.
internal sealed class InstallationSshInput : IDisposable
{
    private readonly SafeFileHandle snapshot;
    private InstallationSshInput(SafeFileHandle snapshot) => this.snapshot=snapshot;
    internal string Path => $"/proc/{Environment.ProcessId}/fd/{snapshot.DangerousGetHandle()}";
    public void Dispose() => snapshot.Dispose();

    internal static void RequirePlatform(bool linux,Architecture architecture)
    {
        if (!linux || architecture!=Architecture.X64)
            throw new PlatformNotSupportedException("INSTALL_SSH_ABI_UNSUPPORTED");
    }

    // OpenSSH may reopen a numbered /proc descriptor after the caller stops waiting.
    // Retain those exact descriptor numbers until positive observation of child exit.
    internal static async Task RetainUntilExitAsync(Process child,InstallationSshInput identity,InstallationSshInput host)
    {
        bool heldIdentity=false,heldHost=false;
        identity.snapshot.DangerousAddRef(ref heldIdentity);
        host.snapshot.DangerousAddRef(ref heldHost);
        while (true)
        {
            try
            {
                await child.WaitForExitAsync().ConfigureAwait(false);
                break;
            }
            catch (Win32Exception)
            {
                // A failed wait cannot establish exit. Keep both descriptors reserved.
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        identity.snapshot.DangerousRelease();
        host.snapshot.DangerousRelease();
    }

    internal static InstallationSshInput Open(string path,int limit)
    {
        RequirePlatform(OperatingSystem.IsLinux(),RuntimeInformation.ProcessArchitecture);
        if (limit is <1 or >16384 || !System.IO.Path.IsPathFullyQualified(path) ||
            System.IO.Path.GetFullPath(path)!=path || path.Any(c=>!(char.IsAsciiLetterOrDigit(c) || "/._-".Contains(c))))
            throw new InvalidDataException();
        const int directory=0x10000, noFollow=0x20000, closeOnExec=0x80000, nonBlocking=0x800;
        var uid=geteuid();
        var parts=path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length==0) throw new InvalidDataException();
        var parent=Handle(openat(-100,"/",directory|closeOnExec|noFollow));
        try
        {
            ValidateDirectory(parent,uid);
            foreach (var component in parts[..^1])
            {
                var next=Handle(openat(parent.DangerousGetHandle().ToInt32(),component,directory|closeOnExec|noFollow));
                parent.Dispose();
                parent=next;
                ValidateDirectory(parent,uid);
            }
            using var source=Handle(openat(parent.DangerousGetHandle().ToInt32(),parts[^1],nonBlocking|closeOnExec|noFollow));
            var before=ReadStatus(source);
            if ((before.Mode & 0xf000)!=0x8000 || before.Uid!=uid || (before.Mode & 63)!=0 ||
                before.Size==0 || before.Size>(ulong)limit) throw new InvalidDataException();
            var bytes=new byte[(int)before.Size];
            try
            {
                if (RandomAccess.Read(source,bytes,0)!=bytes.Length ||
                    !before.Equals(ReadStatus(source))) throw new InvalidDataException();
                var fd=Handle(memfd_create("crm-ssh-input",3)); // CLOEXEC + ALLOW_SEALING
                try
                {
                    RandomAccess.Write(fd,bytes,0);
                    if (fchmod(fd,0x180)!=0 || fcntl(fd,1033,15)!=0) throw new InvalidDataException();
                    return new(fd);
                }
                catch { fd.Dispose(); throw; }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { parent.Dispose(); }
    }

    private static void ValidateDirectory(SafeFileHandle directory,uint uid)
    {
        const int groupOrOtherWrite=0x12, stickyBit=0x200;
        var ancestor=ReadStatus(directory);
        // A root-owned sticky temp root protects a trusted next entry from replacement.
        if ((ancestor.Uid!=0 && ancestor.Uid!=uid) ||
            ((ancestor.Mode & groupOrOtherWrite)!=0 && !(ancestor.Uid==0 && (ancestor.Mode & stickyBit)!=0)))
            throw new InvalidDataException();
    }

    private static SafeFileHandle Handle(int fd) => fd>=0 ? new((IntPtr)fd,true) : throw new InvalidDataException();

    // statx has a fixed kernel UAPI layout across Linux architectures. Only compare
    // the source metadata needed to reject changes during a bounded snapshot.
    [StructLayout(LayoutKind.Explicit,Size=256)]
    private struct Status
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(96)] internal long ChangeSeconds;
        [FieldOffset(104)] internal uint ChangeNanoseconds;
    }

    private static Status ReadStatus(SafeFileHandle fd)
    {
        const uint required=0x28b; // TYPE, MODE, UID, CTIME, SIZE
        if (statx(fd,"",0x1000,required,out var status)!=0 || (status.Mask & required)!=required)
            throw new InvalidDataException();
        return status;
    }

    [DllImport("libc")] private static extern int openat(int parent,string path,int flags);
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc")] private static extern int statx(SafeFileHandle fd,string path,int flags,uint mask,out Status status);
    [DllImport("libc")] private static extern int memfd_create(string name,uint flags);
    [DllImport("libc")] private static extern int fchmod(SafeFileHandle fd,uint mode);
    [DllImport("libc")] private static extern int fcntl(SafeFileHandle fd,int command,int value);
}
