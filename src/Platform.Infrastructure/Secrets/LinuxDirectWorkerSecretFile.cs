using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Platform.Infrastructure.Secrets;

// Walk from / using pinned directory descriptors. Neither symlinks nor untrusted writable
// ancestors may redirect a read between validation and open. Linux statx has a stable ABI.
internal static class LinuxDirectWorkerSecretFile
{
    private const int OReadOnly=0, ONonBlock=0x800, ODirectory=0x10000, ONoFollow=0x20000, OCloseOnExec=0x80000, OPath=0x200000;
    private const int AtEmptyPath=0x1000, AtSymlinkNoFollow=0x100, StatxBasicStats=0x7ff;
    private const ushort FileTypeMask=0xf000, RegularFile=0x8000, DirectoryFile=0x4000;
    private const ushort GroupOrOtherWrite=0x12, Sticky=0x200, OwnerRead=0x100, OwnerReadWrite=0x180;

    public static byte[] Read(string path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0'))
            throw new InvalidOperationException("DIRECT_WORKER_SECRET_INVALID");
        var parts=path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length==0 || parts.Any(p=>p is "." or "..")) throw Invalid();
        var uid=GetEffectiveUserId();
        using var root=OpenRoot();
        ValidateDirectory(root,uid);
        SafeFileHandle current=root;
        try
        {
            for (var index=0;index<parts.Length-1;index++)
            {
                var next=OpenAt(current,parts[index],OPath|ODirectory|ONoFollow|OCloseOnExec,true);
                try { ValidateDirectory(next,uid); }
                catch { next.Dispose(); throw; }
                if (!ReferenceEquals(current,root)) current.Dispose();
                current=next;
            }
            using var handle=OpenAt(current,parts[^1],OReadOnly|ONonBlock|ONoFollow|OCloseOnExec,false);
            var info=ReadStat(handle);
            if ((info.Mode & FileTypeMask)!=RegularFile || info.Uid!=uid ||
                (info.Mode & 0x0fff & ~OwnerReadWrite)!=0 || (info.Mode & OwnerRead)==0) throw Invalid();
            using var file=new FileStream(handle,FileAccess.Read);
            var length=file.Length;
            if (length is <= 0 or > 65536) throw new InvalidOperationException("DIRECT_WORKER_SECRET_INVALID");
            var bytes=new byte[checked((int)length)];
            try
            {
                file.ReadExactly(bytes);
                if (file.ReadByte()!=-1) throw new IOException("DIRECT_WORKER_SECRET_INVALID");
                return bytes;
            }
            catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        }
        finally { if (!ReferenceEquals(current,root)) current.Dispose(); }
    }

    private static void ValidateDirectory(SafeFileHandle handle,uint uid)
    {
        var info=ReadStat(handle);
        if ((info.Mode & FileTypeMask)!=DirectoryFile || (info.Uid!=0 && info.Uid!=uid) ||
            ((info.Mode & GroupOrOtherWrite)!=0 && (info.Mode & Sticky)==0)) throw Invalid();
    }

    private static SafeFileHandle OpenRoot()
    {
        int fd;
        do { fd=Open("/",OPath|ODirectory|ONoFollow|OCloseOnExec); } while (fd<0 && Marshal.GetLastPInvokeError()==4);
        if (fd<0) throw new IOException("DIRECT_WORKER_SECRET_INVALID");
        return new SafeFileHandle((IntPtr)fd,true);
    }

    private static SafeFileHandle OpenAt(SafeFileHandle directory,string name,int flags,bool parent)
    {
        int fd;
        do { fd=OpenAtNative(directory.DangerousGetHandle().ToInt32(),name,flags); } while (fd<0 && Marshal.GetLastPInvokeError()==4);
        if (fd>=0) return new SafeFileHandle((IntPtr)fd,true);
        var error=Marshal.GetLastPInvokeError();
        if (error==2)
        {
            if (parent) throw new DirectoryNotFoundException("DIRECT_WORKER_SECRET_MISSING");
            throw new FileNotFoundException("DIRECT_WORKER_SECRET_MISSING");
        }
        if (error is 13 or 20 or 40) throw Invalid();
        throw new IOException("DIRECT_WORKER_SECRET_INVALID");
    }

    private static StatxResult ReadStat(SafeFileHandle handle)
    {
        int result;
        StatxResult value;
        do { result=Statx(handle.DangerousGetHandle().ToInt32(),"",AtEmptyPath|AtSymlinkNoFollow,StatxBasicStats,out value); }
        while (result<0 && Marshal.GetLastPInvokeError()==4);
        if (result<0 || (value.Mask & 0x0b)!=0x0b) throw new IOException("DIRECT_WORKER_SECRET_INVALID");
        return value;
    }

    private static UnauthorizedAccessException Invalid() => new("DIRECT_WORKER_SECRET_INVALID");

    [StructLayout(LayoutKind.Explicit,Size=256)]
    private struct StatxResult
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc",EntryPoint="open",SetLastError=true)] private static extern int Open(string path,int flags);
    [DllImport("libc",EntryPoint="openat",SetLastError=true)] private static extern int OpenAtNative(int directory,string name,int flags);
    [DllImport("libc",EntryPoint="statx",SetLastError=true)] private static extern int Statx(int fd,string path,int flags,int mask,out StatxResult result);
    [DllImport("libc",EntryPoint="geteuid")] private static extern uint GetEffectiveUserId();
}
