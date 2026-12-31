using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeNinja.Cli;

// File.Exists and FileInfo.Length don't distinguish an empty file from a FIFO. Never open a
// candidate for content inspection until we've checked type and link count without following links.
internal readonly partial record struct TurnNode(string Id, string Revision, long Size, int Mode, bool Directory, bool Regular)
{
    internal string Stamp => $"{Id}:{Revision}:{Size}:{Mode}";

    internal uint GeneratedLinkCount { get; init; }
    internal ulong LinuxMount { get; init; }
    private const uint _StatxMountId = 0x1000;

    // Only installed tools may use allowHardLinks without accounting for the aliases.
    internal static TurnNode? Inspect(string path, bool allowHardLinks = false) => Inspect(path, allowHardLinks, generatedArtifact: false);

    internal static TurnNode? InspectGeneratedArtifact(string path) => Inspect(path, allowHardLinks: true, generatedArtifact: true);

    internal static ulong InspectLinuxMount(string path) =>
        Statx(-100, path, 0x100, _StatxMountId, out var s) == 0 ? RequireLinuxMount(s) : throw new IOException("Cannot inspect the Verify mirror mount.");

    private static ulong RequireLinuxMount(LinuxStat s) =>
        (s.Mask & _StatxMountId) != 0 ? s.Mount : throw new IOException("Cannot establish containment of hard-linked Verify artifacts on this filesystem.");

    private static TurnNode? Inspect(string path, bool allowHardLinks, bool generatedArtifact)
    {
        if (OperatingSystem.IsWindows()) return InspectWindows(path, allowHardLinks, generatedArtifact);
        if (OperatingSystem.IsLinux())
        {
            // statx has the same layout on x64 and arm64. AT_FDCWD, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS.
            if (Statx(-100, path, 0x100, generatedArtifact ? 0x7ff | _StatxMountId : 0x7ff, out var s) != 0) return MissingOrThrow(path);
            if ((s.Mask & 0x3c7) != 0x3c7) throw new IOException("Incomplete file metadata.");
            var node = Unix($"{s.Major}:{s.Minor}:{s.Inode}", s.Seconds, s.Nanos, s.Size, s.Mode, s.Links, allowHardLinks);
            return generatedArtifact && node.Regular && s.Links > 1 ? node with { GeneratedLinkCount = s.Links, LinuxMount = RequireLinuxMount(s) } : node;
        }
        if (OperatingSystem.IsMacOS())
        {
            DarwinStat s;
            var code = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? LStat64(path, out s) : LStat(path, out s);
            if (code != 0) return MissingOrThrow(path);
            var node = Unix($"{s.Device}:{s.Inode}", s.Seconds, s.Nanos, s.Size, s.Mode, s.Links, allowHardLinks);
            return generatedArtifact && node.Regular && s.Links > 1 ? node with { GeneratedLinkCount = s.Links } : node;
        }
        throw new PlatformNotSupportedException("Cannot establish file identity on this platform.");
    }

    private static TurnNode? MissingOrThrow(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        return error == 2 || OperatingSystem.IsWindows() && error == 3
            ? null : throw new IOException($"Cannot verify {path} (OS error {error}).");
    }

    private static TurnNode Unix(
        string id,
        long seconds,
        long nanos,
        long size,
        int mode,
        uint links,
        bool allowHardLinks) =>
        new(id, $"{seconds}:{nanos}", size, mode & 511, (mode & 0xf000) == 0x4000,
            (mode & 0xfe00) == 0x8000 && (links == 1 || allowHardLinks && links > 1)); // No set-id or sticky bits.

    // Mode stores only metadata we can reproduce on a replacement. Archive/Normal are incidental;
    // never clear ReadOnly or silently drop compression, encryption or other unsupported attributes.
    private const FileAttributes _WindowsMode = FileAttributes.Hidden | FileAttributes.NotContentIndexed;

    internal static bool ValidMode(int mode) => OperatingSystem.IsWindows()
        ? ((FileAttributes)mode & ~_WindowsMode) == 0 : mode is >= 0 and <= 511;

    private static TurnNode? InspectWindows(string path, bool allowHardLinks, bool generatedArtifact)
    {
        // Metadata only; OPEN_REPARSE_POINT | BACKUP_SEMANTICS also handles directories and dangling links.
        using var handle = Open(path, 0, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid || GetInfo(handle, out var s) == 0) return MissingOrThrow(path);
        var safe = (s.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        var dir = (s.Attributes & FileAttributes.Directory) != 0;
        var mode = dir ? 0 : (int)(s.Attributes & _WindowsMode);
        var unsupported = s.Attributes & ~(FileAttributes.Archive | FileAttributes.Normal | _WindowsMode);
        var regular = safe && !dir && (s.Links == 1 || allowHardLinks && s.Links > 1) && unsupported == 0;
        return new TurnNode($"{s.Volume}:{s.High}:{s.Low}", $"{s.Written}", ((long)s.SizeHigh << 32) + s.SizeLow, mode, safe && dir, regular)
        {
            GeneratedLinkCount = generatedArtifact && regular && s.Links > 1 ? s.Links : 0,
        };
    }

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

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int fd, string path, int flags, uint mask, out LinuxStat stat);
    [LibraryImport("libc", EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStat(string path, out DarwinStat stat);
    [LibraryImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStat64(string path, out DarwinStat stat);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle Open(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    private static partial int GetInfo(SafeFileHandle file, out WindowsInfo info);
}
