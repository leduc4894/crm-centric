using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Platform.Infrastructure.Secrets;

// A trusted root operator owns this runtime directory and never replaces its lock inode.
// A lease pins a shared flock until all database and provider work is finished.
public sealed class DirectRestoreFence : IDisposable
{
    private const int OPath=0x200000, ODirectory=0x10000, ONoFollow=0x20000, OCloseOnExec=0x80000, ONonBlock=0x800;
    private const int AtEmptyPath=0x1000, StatxBasicStats=0x7ff;
    private readonly string path;
    private bool disposed;
    public string Challenge { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public DirectRestoreFence(string path)
    {
        this.path=path;
    }

    // Absence, contention, invalid ownership, malformed evidence and unsupported filesystems all close the gate.
    public IDisposable? TryAcquire()
    {
        if (disposed || !OperatingSystem.IsLinux() || !IsUnprivileged() || !HasNoCapabilities() || string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0')) return null;
        var parts=path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length==0 || parts.Any(p=>p is "." or "..")) return null;
        SafeFileHandle? current=null, lease=null;
        try
        {
            current=OpenPath("/", OPath|ODirectory|ONoFollow|OCloseOnExec);
            CheckDirectory(current, false);
            for (var i=0;i<parts.Length;i++)
            {
                var next=OpenChild(current,parts[i],OPath|ODirectory|ONoFollow|OCloseOnExec);
                current.Dispose(); current=next;
                CheckDirectory(current,i==parts.Length-1);
                if (i==parts.Length-1 && !IsTmpfs(current)) throw Invalid();
            }
            lease=OpenChild(current,"lock",ONoFollow|OCloseOnExec|ONonBlock);
            CheckFile(lease);
            if (flock(lease.DangerousGetHandle().ToInt32(),1|4)!=0) return null;
            using var grant=OpenChild(current,"grant",ONoFollow|OCloseOnExec|ONonBlock);
            CheckFile(grant);
            using var file=new FileStream(grant,FileAccess.Read);
            if (file.Length!=152) return null;
            var bytes=new byte[152]; file.ReadExactly(bytes);
            if (file.ReadByte()!=-1) return null;
            var text=Encoding.ASCII.GetString(bytes);
            var lines=text.Split('\n');
            if (lines.Length!=4 || lines[0]!="crm-direct-restore-v1" || lines[1]!=Challenge ||
                lines[2].Length!=64 || lines[2].Any(c=>!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c)) || lines[3]!="") return null;
            var result=lease; lease=null; return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        { return null; }
        finally { lease?.Dispose(); current?.Dispose(); }
    }

    public void Dispose() => disposed=true;
    private static void CheckDirectory(SafeFileHandle h,bool control)
    {
        var s=Stat(h);
        if ((s.Mode & 0xf000)!=0x4000 || s.Uid!=0 || ((s.Mode & 0x12)!=0 && (control || (s.Mode & 0x200)==0))) throw Invalid();
    }
    private static void CheckFile(SafeFileHandle h)
    {
        var s=Stat(h);
        if ((s.Mode & 0xf000)!=0x8000 || s.Uid!=0 || (s.Mode & 0x12)!=0) throw Invalid();
    }
    private static bool IsUnprivileged() => getresuid(out var real,out var effective,out var saved)==0 &&
        effective!=0 && real==effective && saved==effective;
    private static bool HasNoCapabilities()
    {
        var header=new CapHeader { Version=0x20080522, Pid=0 };
        var data=new CapData[2];
        return capget(ref header,data)==0 && data.All(x=>x.Effective==0 && x.Permitted==0 && x.Inheritable==0);
    }
    private static bool IsTmpfs(SafeFileHandle h)
    {
        var buffer=Marshal.AllocHGlobal(256);
        try { return fstatfs(h.DangerousGetHandle().ToInt32(),buffer)==0 && Marshal.ReadInt64(buffer)==0x01021994; }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static StatxResult Stat(SafeFileHandle h)
    {
        if (statx(h.DangerousGetHandle().ToInt32(),"",AtEmptyPath,StatxBasicStats,out var s)!=0 || (s.Mask & 0x0b)!=0x0b) throw Invalid();
        return s;
    }
    private static SafeFileHandle OpenPath(string p,int flags) { var fd=open(p,flags); if (fd<0) throw Invalid(); return new((IntPtr)fd,true); }
    private static SafeFileHandle OpenChild(SafeFileHandle h,string p,int flags) { var fd=openat(h.DangerousGetHandle().ToInt32(),p,flags); if (fd<0) throw Invalid(); return new((IntPtr)fd,true); }
    private static IOException Invalid() => new("DIRECT_RESTORE_FENCE_INVALID");
    [StructLayout(LayoutKind.Sequential)] private struct CapHeader { public uint Version; public int Pid; }
    [StructLayout(LayoutKind.Sequential)] private struct CapData { public uint Effective, Permitted, Inheritable; }
    [StructLayout(LayoutKind.Explicit,Size=256)] private struct StatxResult { [FieldOffset(0)] public uint Mask; [FieldOffset(20)] public uint Uid; [FieldOffset(28)] public ushort Mode; }
    [DllImport("libc",SetLastError=true)] private static extern int open(string path,int flags);
    [DllImport("libc",SetLastError=true)] private static extern int openat(int directory,string path,int flags);
    [DllImport("libc",SetLastError=true)] private static extern int statx(int fd,string path,int flags,int mask,out StatxResult value);
    [DllImport("libc",SetLastError=true)] private static extern int flock(int fd,int operation);
    [DllImport("libc",SetLastError=true)] private static extern int fstatfs(int fd,IntPtr buffer);
    [DllImport("libc",SetLastError=true)] private static extern int capget(ref CapHeader header,[Out] CapData[] data);
    [DllImport("libc",SetLastError=true)] private static extern int getresuid(out uint real,out uint effective,out uint saved);
}
