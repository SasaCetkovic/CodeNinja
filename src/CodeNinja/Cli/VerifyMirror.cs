using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CodeNinja.Cli;

// The room owns the lease. Call Delete only after known process cleanup and with no other
// mirror users. This is private storage for trusted recipes, not a filesystem sandbox.
internal sealed partial class VerifyMirror
{
    private const UnixFileMode _OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _identity;
    private readonly string _parent;
    private readonly string _parentIdentity;
    private string? _windowsAcl;
    private bool _deleted;

    internal string Root { get; }
    internal string DirectoryId => _identity;

    private VerifyMirror(string root, string identity, string parent, string parentIdentity)
    {
        Root = root;
        _identity = identity;
        _parent = parent;
        _parentIdentity = parentIdentity;
    }

    internal static VerifyMirror Create(string checkout)
    {
        try
        {
            var configuredTemp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            // Do not validate a lexically collapsed path if the runtime will allocate through the
            // original spelling: a Unix parent step after a symlink can resolve differently.
            if (!Path.IsPathFullyQualified(configuredTemp) || Path.GetFullPath(configuredTemp) != configuredTemp)
                throw new IOException("Verify requires an absolute temporary folder without path traversal.");
            var temp = ProjectTrust.Canonical(configuredTemp, ProjectTrust.Canonical(checkout));
            var tempNode = RequireDirectory(temp);
            // The runtime allocates the name exclusively (and creates it with 0700 on Unix).
            var created = Directory.CreateTempSubdirectory("codeninja-verify-");
            var root = Path.Combine(temp, created.Name);
            RequireDirectory(temp, tempNode.Id);
            var node = RequireDirectory(root);
            if (ProjectTrust.Canonical(created.FullName) != root || Directory.EnumerateFileSystemEntries(root).Any())
                throw new IOException("Verify did not receive an empty directory in the checked temporary folder.");

            var mirror = new VerifyMirror(root, node.Id, temp, tempNode.Id);
            if (OperatingSystem.IsWindows()) mirror._windowsAcl = RestrictWindowsAccess(root);
            mirror.Check();
            return mirror;
        }
        catch (Exception ex) when (WrapFileSystemFailure(ex))
        {
            throw new IOException("Cannot create a private Verify mirror.", ex);
        }
    }

    internal void Check()
    {
        try
        {
            if (_deleted || FindRoot() == null) throw new IOException("The Verify mirror is missing.");
        }
        catch (Exception ex) when (WrapFileSystemFailure(ex))
        {
            throw new IOException("Cannot check the private Verify mirror.", ex);
        }
    }

    internal void Delete() => Delete(requirePresent: false);

    internal void Delete(bool requirePresent)
    {
        if (_deleted) return;
        try
        {
            if (FindRoot() is { } node) DeleteTree(Root, node, depth: 0);
            else if (requirePresent) throw new IOException("The Verify mirror is missing.");
            _deleted = true;
        }
        catch (Exception ex) when (WrapFileSystemFailure(ex))
        {
            throw new IOException("Cannot safely delete the private Verify mirror.", ex);
        }
    }

    private TurnNode? FindRoot()
    {
        // Missing is success for Delete only under the original temp parent, not via a replaced ancestor.
        RequireDirectory(_parent, _parentIdentity);
        if (TurnNode.Inspect(Root) == null) return null;
        var node = RequireDirectory(Root, _identity);
        if (OperatingSystem.IsWindows() ? ReadWindowsAcl(Root) != _windowsAcl : File.GetUnixFileMode(Root) != _OwnerOnly)
            throw new IOException("Verify mirror permissions changed.");
        return node;
    }

    private static TurnNode RequireDirectory(string path, string? expected = null)
    {
        if (TurnNode.Inspect(path) is not { Directory: true } node ||
            expected != null && node.Id != expected || ProjectTrust.Canonical(path) != path)
            throw new IOException("A Verify mirror directory is missing, replaced, or aliased.");
        return node;
    }

    private static void DeleteTree(string path, TurnNode directory, int depth)
    {
        if (depth > 64) throw new IOException("The Verify mirror is too deeply nested to clean up.");
        RequireDirectory(path, directory.Id);
        if (!OperatingSystem.IsWindows() && ((UnixFileMode)directory.Mode & _OwnerOnly) != _OwnerOnly)
            File.SetUnixFileMode(path, (UnixFileMode)directory.Mode | _OwnerOnly);

        foreach (var child in Directory.EnumerateFileSystemEntries(path))
        {
            var node = TurnNode.Inspect(child) ?? throw new IOException("A Verify mirror entry disappeared during cleanup.");
            if (node.Directory)
            {
                // Reject a directory on another device; a Windows mount point is a reparse point.
                if (!OperatingSystem.IsWindows() && UnixDevice(node.Id) != UnixDevice(directory.Id))
                    throw new IOException("Cannot clean up a mounted filesystem in the Verify mirror.");
                DeleteTree(child, node, depth + 1);
            }
            else DeleteLeaf(child, node);
        }
        RequireDirectory(path, directory.Id);
        Directory.Delete(path, recursive: false);
    }

    private static void DeleteLeaf(string path, TurnNode node)
    {
        // Unix unlink removes the entry without touching a link target. Windows directory links
        // must instead be removed with non-recursive directory deletion.
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(path);
            return;
        }
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.Directory))
        {
            if (new DirectoryInfo(path).LinkTarget == null) throw new IOException("Unrecognized Verify mirror directory reparse point.");
            Directory.Delete(path, recursive: false);
        }
        else if (attributes.HasFlag(FileAttributes.ReadOnly)) DeleteReadOnlyWindowsFile(path, node.Id);
        else File.Delete(path);
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteReadOnlyWindowsFile(string path, string expectedId)
    {
        const uint deleteAndReadAttributes = 0x10080, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
        using var handle = OpenWindowsFile(path, deleteAndReadAttributes, shareRead, 0, openExisting, openReparsePoint, 0);
        const FileAttributes flags = FileAttributes.ReadOnly | FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device;
        if (handle.IsInvalid || GetWindowsFileInfo(handle, out var file) == 0 || (file.Attributes & flags) != FileAttributes.ReadOnly ||
            file.Links != 1 || expectedId != $"{file.Volume}:{file.High}:{file.Low}")
            throw new IOException("Cannot verify the read-only mirror file is an unlinked, single-link file.");

        // FileDispositionInfoEx: delete via the verified handle without ever changing attributes,
        // which might otherwise affect a hard-link target or a path replacement.
        const int fileDispositionInfoEx = 21;
        uint disposition = 0x13; // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
        if (SetWindowsFileInfo(handle, fileDispositionInfoEx, in disposition, sizeof(uint)) == 0)
            throw new IOException($"Cannot safely delete a read-only mirror file (OS error {Marshal.GetLastPInvokeError()}).");
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
        [FieldOffset(0)] private uint _attributes;
        public readonly FileAttributes Attributes => (FileAttributes)_attributes;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenWindowsFile(
        string path,
        uint access,
        uint share,
        nint security,
        uint creation,
        uint flags,
        nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    private static partial int GetWindowsFileInfo(SafeFileHandle file, out WindowsFileInfo info);
    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    private static partial int SetWindowsFileInfo(SafeFileHandle file, int infoClass, in uint info, uint size);

    private static string UnixDevice(string id) => id[..id.LastIndexOf(':')];

    private static bool WrapFileSystemFailure(Exception ex) =>
        ex is not IOException && (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException);

    [SupportedOSPlatform("windows")]
    private static string RestrictWindowsAccess(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new IOException("Cannot identify the Verify mirror owner.");
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        return ReadWindowsAcl(path);
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowsAcl(string path)
    {
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        return new DirectoryInfo(path).GetAccessControl(sections).GetSecurityDescriptorSddlForm(sections);
    }
}
