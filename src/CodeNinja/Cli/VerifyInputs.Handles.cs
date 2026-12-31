using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeNinja.Cli;

internal static partial class VerifyInputHandles
{
    // Metadata-only checks at the pathname are insufficient if it is replaced between lstat and open.
    // Open Unix ancestors relative to verified directory handles, never following links, and use
    // NONBLOCK on the leaf so a racing FIFO cannot make the scan wait for a writer.
    // Only installed executables and fully accounted generated artifacts may opt into shared file identities.
    internal static SafeFileHandle Open(string root, string relative, TurnNode expected, bool allowHardLinks = false)
    {
        if (OperatingSystem.IsWindows()) return OpenWindows(root, relative, expected, allowHardLinks);
        var linux = OperatingSystem.IsLinux();
        if (!linux && !OperatingSystem.IsMacOS()) throw new IOException("Verify file inspection is unsupported on this platform.");

        var full = Path.Combine(root, relative);
        var parts = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var noFollow = linux ? 0x20000 : 0x100;
        var closeOnExec = linux ? 0x80000 : 0x1000000;
        var directory = linux ? 0x210000 : 0x100000; // Linux O_PATH | O_DIRECTORY; macOS O_DIRECTORY.
        var nonBlocking = linux ? 0x800 : 0x4;
        var ancestor = OpenAt(-2, "/", directory | noFollow | closeOnExec); // absolute name ignores dirfd
        try
        {
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (ancestor.IsInvalid) throw Unstable(relative);
                var child = OpenAt(ancestor.DangerousGetHandle().ToInt32(), parts[i], directory | noFollow | closeOnExec);
                ancestor.Dispose();
                ancestor = child;
            }
            if (ancestor.IsInvalid) throw Unstable(relative);
            var file = OpenAt(ancestor.DangerousGetHandle().ToInt32(), parts[^1], noFollow | closeOnExec | nonBlocking);
            if (!file.IsInvalid && MatchesUnix(file, expected, linux, allowHardLinks)) return file;
            file.Dispose();
            throw Unstable(relative);
        }
        finally
        {
            ancestor.Dispose();
        }
    }

    private static bool MatchesUnix(SafeFileHandle file, TurnNode expected, bool linux, bool allowHardLinks)
    {
        if (linux)
        {
            // AT_EMPTY_PATH binds statx to the open descriptor, not to the current pathname.
            var mask = expected.GeneratedLinkCount > 1 ? 0x17ffu : 0x7ffu;
            return Statx(file, "", 0x1000, mask, out var s) == 0 && (s.Mask & 0x3c7) == 0x3c7 &&
                (expected.GeneratedLinkCount == 0 || (s.Mask & 0x1000) != 0 && expected.LinuxMount == s.Mount) &&
                Matches(expected, $"{s.Major}:{s.Minor}:{s.Inode}", s.Seconds, s.Nanos, s.Size, s.Mode, s.Links, allowHardLinks);
        }

        DarwinStat d;
        var code = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? FStat64(file, out d) : FStat(file, out d);
        return code == 0 && Matches(expected, $"{d.Device}:{d.Inode}", d.Seconds, d.Nanos, d.Size, d.Mode, d.Links, allowHardLinks);
    }

    private static bool Matches(
        TurnNode expected,
        string id,
        long seconds,
        long nanos,
        long size,
        int mode,
        uint links,
        bool allowHardLinks) =>
        (mode & 0xfe00) == 0x8000 && MatchesLinks(expected, links, allowHardLinks) &&
        expected.Id == id && expected.Revision == $"{seconds}:{nanos}" && expected.Size == size && expected.Mode == (mode & 511);

    private static bool MatchesLinks(TurnNode expected, uint links, bool allowHardLinks) => expected.GeneratedLinkCount > 1
        ? allowHardLinks && links == expected.GeneratedLinkCount
        : links == 1 || allowHardLinks && links > 1;

    private static SafeFileHandle OpenWindows(string root, string relative, TurnNode expected, bool allowHardLinks)
    {
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var parts = relative.Split('/');
        var parents = new List<SafeFileHandle>(parts.Length);
        var path = root;
        try
        {
            foreach (var part in parts)
            {
                // No FILE_SHARE_DELETE for parents: keep the verified real directories in place
                // during the leaf open. The leaf itself shares delete to allow normal live edits.
                var dir = OpenWindowsFile(path, 0, 3, 0, 3, openReparsePoint | backupSemantics, 0);
                parents.Add(dir);
                if (dir.IsInvalid || GetInfo(dir, out var d) == 0 || !d.Attributes.HasFlag(FileAttributes.Directory) ||
                    (d.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw Unstable(relative);
                path = Path.Combine(path, part);
            }
            var file = OpenWindowsFile(path, 0x80000000, 7, 0, 3, openReparsePoint, 0);
            if (!file.IsInvalid && GetInfo(file, out var s) != 0 && MatchesWindows(expected, s, allowHardLinks)) return file;
            file.Dispose();
            throw Unstable(relative);
        }
        finally
        {
            foreach (var dir in parents) dir.Dispose();
        }
    }

    private static bool MatchesWindows(TurnNode expected, WindowsInfo s, bool allowHardLinks)
    {
        const FileAttributes mode = FileAttributes.Hidden | FileAttributes.NotContentIndexed;
        return (s.Attributes & ~(FileAttributes.Archive | FileAttributes.Normal | mode)) == 0 &&
            MatchesLinks(expected, s.Links, allowHardLinks) &&
            expected.Id == $"{s.Volume}:{s.High}:{s.Low}" && expected.Revision == $"{s.Written}" &&
            expected.Size == ((long)s.SizeHigh << 32) + s.SizeLow && expected.Mode == (int)(s.Attributes & mode);
    }

    private static IOException Unstable(string relative) => new($"Cannot safely open Verify file: {relative}.");

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public long Size;
        [FieldOffset(96)] public long Seconds;
        [FieldOffset(104)] public uint Nanos;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
        [FieldOffset(144)] public ulong Mount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(64)] public long Seconds;
        [FieldOffset(72)] public long Nanos;
        [FieldOffset(96)] public long Size;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsInfo
    {
        [FieldOffset(0)] private uint _attributes;
        public readonly FileAttributes Attributes => (FileAttributes)_attributes;
        [FieldOffset(20)] public long Written;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(32)] public uint SizeHigh;
        [FieldOffset(36)] public uint SizeLow;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
    }

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle OpenAt(int directory, string path, int flags);
    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(SafeFileHandle file, string path, int flags, uint mask, out LinuxStat stat);
    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int FStat(SafeFileHandle file, out DarwinStat stat);
    [LibraryImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static partial int FStat64(SafeFileHandle file, out DarwinStat stat);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenWindowsFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    private static partial int GetInfo(SafeFileHandle file, out WindowsInfo info);
}
