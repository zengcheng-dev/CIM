using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CIM.Core;

// Check the opened handle, not only the path that was examined before opening.
// In particular FileAttributes.ReparsePoint does not identify hard links or Unix mounts.
internal sealed class ShareHandle : IDisposable
{
    internal readonly record struct Identity(ulong Volume, ulong File);
    private readonly SafeFileHandle _handle;
    private readonly string _path;
    private readonly bool _directory;
    private readonly (Identity Key, long Length, DateTimeOffset Modified) _info;
    internal Identity Key => _info.Key;
    internal long Length => _info.Length;
    internal DateTimeOffset Modified => _info.Modified;

    public ShareHandle(string path, bool directory, bool contents = false)
    {
        _path = path;
        _directory = directory;
        if (OperatingSystem.IsWindows())
        {
            // Disallow replacement while enumerating a directory or reading a file.
            const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
            _handle = CreateFileW(path, contents ? 0x80000000u : 0x80u,
                contents ? 1u : 3u, 0, 3, backupSemantics | openReparsePoint, 0);
        }
        else
        {
            // Read only, no following symlinks, no blocking on pipes, close on exec.
            int flags = OperatingSystem.IsLinux() ? 0x80000 | 0x20000 | 0x800 : 0x1000000 | 0x100 | 4;
            _handle = new SafeFileHandle(open(path, flags), true);
        }
        try
        {
            if (_handle.IsInvalid) throw Denied();
            _info = Inspect();
        }
        catch { _handle.Dispose(); throw; }
    }

    internal static IOException Denied() => new("文件不存在、已更改或不在允许共享的范围内。请刷新后重试。");

    internal async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken token)
    {
        if (offset < 0 || offset > Length - destination.Length) throw Denied();
        int done = 0;
        while (done < destination.Length)
        {
            int n = await RandomAccess.ReadAsync(_handle, destination[done..], offset + done, token).ConfigureAwait(false);
            if (n == 0) throw Denied();
            done += n;
        }
        if (Inspect() != _info) throw Denied();
        token.ThrowIfCancellationRequested();
    }

    private (Identity, long, DateTimeOffset) Inspect()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(_handle, out var win) ||
                (win.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline |
                    FileAttributes.System | FileAttributes.Hidden)) != 0 ||
                win.Attributes.HasFlag(FileAttributes.Directory) != _directory || (!_directory && win.Links != 1))
                throw Denied();
            var name = new StringBuilder(_path.Length + 8);
            uint count = GetFinalPathNameByHandleW(_handle, name, (uint)name.Capacity, 0);
            if (count == 0 || count >= name.Capacity ||
                !string.Equals(name.ToString(), @"\\?\" + _path, StringComparison.OrdinalIgnoreCase))
                throw Denied();
            // BY_HANDLE_FILE_INFORMATION already contains the size and timestamp.
            return (new(win.Volume, (ulong)win.High << 32 | win.Low),
                _directory ? 0 : (long)win.SizeHigh << 32 | win.SizeLow, DateTime.FromFileTimeUtc(win.Modified));
        }

        var actual = new byte[4096];
        int length;
        Identity key;
        uint mode, links;
        if (OperatingSystem.IsLinux())
        {
            // A Linux bind mount can have the same device ID as its parent.
            const uint mount = 0x1000, type = 1, nlink = 4, inode = 0x100;
            const uint fields = type | nlink | inode;
            if (statx(_handle, "", 0x1000, fields | mount, out var linux) != 0 || (linux.Mask & fields) != fields)
                throw Denied();
            mode = linux.Mode;
            links = linux.Links;
            // Older kernels expose the mount ID in fdinfo but not through statx.
            // Never substitute a device number: it cannot distinguish bind mounts.
            var fd = _handle.DangerousGetHandle();
            ulong id = (linux.Mask & mount) != 0 ? linux.Mount :
                LinuxMountId(File.ReadLines($"/proc/self/fdinfo/{fd}"));
            key = new(id, linux.Inode);
            length = (int)readlink($"/proc/self/fd/{fd}", actual, (nuint)actual.Length);
        }
        else if (OperatingSystem.IsMacOS())
        {
            int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? MacStat64(_handle, out var mac) : MacStat(_handle, out mac);
            if (result != 0 || fcntl(_handle, 50, actual) != 0) throw Denied(); // F_GETPATH
            mode = mac.Mode;
            links = mac.Links;
            key = new(mac.Device, mac.Inode);
            length = Array.IndexOf(actual, (byte)0);
        }
        else throw Denied();
        if (length is < 1 or >= 4096 || (mode & 0xf000) != (_directory ? 0x4000 : 0x8000) ||
            (!_directory && links != 1) || Encoding.UTF8.GetString(actual, 0, length) != _path)
            throw Denied();
        return (key, _directory ? 0 : RandomAccess.GetLength(_handle), File.GetLastWriteTimeUtc(_handle));
    }

    internal static ulong LinuxMountId(IEnumerable<string> lines)
    {
        foreach (var line in lines)
            if (line.StartsWith("mnt_id:", StringComparison.Ordinal) &&
                ulong.TryParse(line.AsSpan(7), out ulong mount) && mount > 0) return mount;
        throw Denied();
    }

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WinInfo
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(20)] public long Modified;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(32)] public uint SizeHigh;
        [FieldOffset(36)] public uint SizeLow;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
    }
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxInfo
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(144)] public ulong Mount;
    }
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacInfo
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint mode, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WinInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint size, uint flags);
    [DllImport("libc")] private static extern int open(string path, int flags);
    [DllImport("libc")] private static extern int statx(SafeFileHandle file, string path, int flags, uint mask, out LinuxInfo info);
    [DllImport("libc")] private static extern nint readlink(string path, byte[] target, nuint size);
    [DllImport("libc", EntryPoint = "fstat$INODE64")] private static extern int MacStat64(SafeFileHandle file, out MacInfo info);
    [DllImport("libc", EntryPoint = "fstat")] private static extern int MacStat(SafeFileHandle file, out MacInfo info);
    [DllImport("libc")] private static extern int fcntl(SafeFileHandle file, int command, byte[] path);
}
