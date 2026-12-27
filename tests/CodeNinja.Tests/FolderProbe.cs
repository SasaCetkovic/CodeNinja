using System.Security.AccessControl;
using System.Security.Principal;

namespace CodeNinja.Tests;

/// <summary>Temporarily prevent new files in a fixture directory without blocking existing open writers.</summary>
internal sealed class FolderProbe(string folder) : IDisposable
{
    private byte[]? _acl;
    private UnixFileMode? _mode;

    public void BlockCreation()
    {
        Assert.Null(_acl);
        Assert.Null(_mode);
        if (OperatingSystem.IsWindows())
        {
            // Directory read-only attributes do not prevent NTFS writes. Deny only this user's right
            // to create files, on this directory only (no inheritance to the session files).
            var directory = new DirectoryInfo(folder);
            var access = directory.GetAccessControl(AccessControlSections.Access);
            _acl = access.GetSecurityDescriptorBinaryForm();
            using var identity = WindowsIdentity.GetCurrent();
            access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
            directory.SetAccessControl(access);
        }
        else
        {
            _mode = File.GetUnixFileMode(folder);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(folder, ".probe"), ""));
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            if (_acl is not null)
            {
                var original = new DirectorySecurity();
                original.SetSecurityDescriptorBinaryForm(_acl, AccessControlSections.Access);
                new DirectoryInfo(folder).SetAccessControl(original);
                _acl = null;
            }
        }
        else if (_mode is { } mode)
        {
            File.SetUnixFileMode(folder, mode);
            _mode = null;
        }
    }
}
