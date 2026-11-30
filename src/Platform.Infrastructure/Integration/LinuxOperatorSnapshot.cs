using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Platform.Infrastructure.Integration;

internal static class LinuxOperatorSnapshot
{
    internal static byte[] Read(string path,int limit,bool requireControlledParent)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture!=Architecture.X64)
            throw new PlatformNotSupportedException();
        if (limit is <1 or >262144 || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path)!=path || path.Contains('\0'))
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
            if (requireControlledParent && (ReadStatus(parent).Mode & 0x12)!=0) throw new InvalidDataException();
            using var source=Handle(openat(parent.DangerousGetHandle().ToInt32(),parts[^1],nonBlocking|closeOnExec|noFollow));
            var before=ReadStatus(source);
            if ((before.Mode & 0xf000)!=0x8000 || before.Uid!=uid || (before.Mode & 63)!=0 ||
                before.Size==0 || before.Size>(ulong)limit) throw new InvalidDataException();
            var bytes=new byte[(int)before.Size];
            try
            {
                if (RandomAccess.Read(source,bytes,0)!=bytes.Length ||
                    !before.Equals(ReadStatus(source))) throw new InvalidDataException();
                return bytes;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw;
            }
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
}
