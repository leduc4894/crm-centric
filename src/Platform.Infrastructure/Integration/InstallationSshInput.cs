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
        if (limit is <1 or >16384 || path.Any(c=>!(char.IsAsciiLetterOrDigit(c) || "/._-".Contains(c))))
            throw new InvalidDataException();
        var bytes=LinuxOperatorSnapshot.Read(path,limit,requireControlledParent:false);
        try
        {
            var fd=memfd_create("crm-ssh-input",3); // CLOEXEC + ALLOW_SEALING
            if (fd<0) throw new InvalidDataException();
            var handle=new SafeFileHandle((IntPtr)fd,true);
            try
            {
                RandomAccess.Write(handle,bytes,0);
                if (fchmod(handle,0x180)!=0 || fcntl(handle,1033,15)!=0) throw new InvalidDataException();
                return new(handle);
            }
            catch { handle.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    [DllImport("libc")] private static extern int memfd_create(string name,uint flags);
    [DllImport("libc")] private static extern int fchmod(SafeFileHandle fd,uint mode);
    [DllImport("libc")] private static extern int fcntl(SafeFileHandle fd,int command,int value);
}
