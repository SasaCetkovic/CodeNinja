using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

internal sealed partial class HerdrPanelBridge
{
    // Shared with the installer. Permit a prospective home, but not a link in its ancestry.
    internal static string UnlinkedAppHome(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Contains("..") ||
            OperatingSystem.IsWindows() && Path.GetPathRoot(path)!.Length != 3)
            throw new IOException("Herdr App needs an absolute local path without traversal.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // macOS puts temporary homes under these two system aliases.
        if (OperatingSystem.IsMacOS() && (full.StartsWith("/var/", StringComparison.Ordinal) || full.StartsWith("/tmp/", StringComparison.Ordinal)))
            full = "/private" + full;
        if (ProjectTrust.Canonical(full) != full) throw new IOException("Herdr App storage must not use links.");
        return full;
    }

    // Reuse Verify's single-link, non-blocking open: a substituted FIFO cannot stall shutdown.
    // Both the installer and the panel check the size cap before calling this.
    internal static byte[] ReadFile(string directory, string name, TurnNode entry)
    {
        if (!entry.Regular || Path.GetFileName(name) != name) throw new IOException();
        using var handle = VerifyInputHandles.Open(directory, name, entry);
        using var stream = new FileStream(handle, FileAccess.Read);
        var data = new byte[checked((int)entry.Size)];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1 || TurnNode.Inspect(Path.Combine(directory, name)) != entry) throw new IOException();
        return data;
    }

    private sealed class ChannelFiles(
        string parent,
        string parentId,
        string channel,
        string directory,
        string directoryId)
    {
        private const UnixFileMode _Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        internal string Channel => channel;

        internal static ChannelFiles Create(string path)
        {
            var home = UnlinkedAppHome(path);
            var parent = Path.Combine(home, "codeninja-live");
            var parentId = CreatePrivate(parent);
            var channel = Guid.NewGuid().ToString("N");
            var directory = Path.Combine(parent, channel);
            if (TurnNode.Inspect(directory) is not null) throw new IOException();
            var id = CreatePrivate(directory);
            var files = new ChannelFiles(parent, parentId, channel, directory, id);
            files.Check();
            if (Directory.EnumerateFileSystemEntries(directory).Any()) throw new IOException();
            return files;
        }

        private static string CreatePrivate(string path)
        {
            if (TurnNode.Inspect(path) is null)
            {
                if (OperatingSystem.IsWindows()) CreateWindows(path);
                else Directory.CreateDirectory(path, _Private);
            }
            return PrivateDirectoryId(path);
        }

        [SupportedOSPlatform("windows")]
        private static void CreateWindows(string path)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new IOException();
            var acl = new DirectorySecurity();
            acl.SetOwner(owner);
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).Create(acl);
        }

        private static string PrivateDirectoryId(string path)
        {
            if (TurnNode.Inspect(path) is not { Directory: true } folder) throw new IOException();
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
                var owner = identity.User ?? throw new IOException();
                if (!acl.AreAccessRulesProtected || !owner.Equals(acl.GetOwner(typeof(SecurityIdentifier))) || rules.Count == 0) throw new IOException();
                foreach (FileSystemAccessRule rule in rules)
                    if (!owner.Equals(rule.IdentityReference)) throw new IOException();
            }
            else if ((UnixFileMode)folder.Mode != _Private) throw new IOException();
            return folder.Id;
        }

        internal void Check()
        {
            if (ProjectTrust.Canonical(directory) != directory || PrivateDirectoryId(parent) != parentId || PrivateDirectoryId(directory) != directoryId)
                throw new IOException("Panel storage changed.");
        }

        internal TurnNode? Inspect(string name) => TurnNode.Inspect(Path.Combine(directory, name));

        internal byte[] Read(string name, TurnNode entry) => ReadFile(directory, name, entry);

        internal void Consume(TurnNode entry)
        {
            Check();
            if (Inspect("request.json") != entry) throw new IOException();
            File.Delete(Path.Combine(directory, "request.json"));
        }

        internal TurnNode Publish(string name, JsonObject data, int maxBytes)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, CommonJsonContext.Relaxed.JsonObject);
            if (bytes.Length > maxBytes) throw new InvalidDataException();
            Check();
            if (Inspect(name) is { Regular: false }) throw new IOException();
            var path = Path.Combine(directory, name);
            var temp = AtomicFile.TempPathBeside(path);
            try
            {
                AtomicFile.WriteNew(temp, bytes, ownerOnly: true);
                Check();
                // Do not copy permissions from an old file or open it for writing.
                File.Move(temp, path, overwrite: true);
                return Inspect(name) is { Regular: true } published ? published : throw new IOException();
            }
            catch
            {
                Check();
                AtomicFile.TryDelete(temp);
                throw;
            }
        }

        internal void Delete()
        {
            try
            {
                Check();
                foreach (var name in new[] { "snapshot.json", "response.json", "request.json", "ping" })
                    AtomicFile.TryDelete(Path.Combine(directory, name));
                Directory.Delete(directory, recursive: false);
            }
            catch (Exception)
            {
                // Never traverse or recursively delete an unfamiliar, moved or replaced directory.
            }
        }
    }
}
