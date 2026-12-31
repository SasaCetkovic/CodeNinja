using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace CodeNinja.Cli;

internal sealed partial class VerifyInputs
{
    private readonly bool _snapshot;
    private readonly Dictionary<string, string> _physicalPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _descriptorDigests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _snapshotDirectories = new(StringComparer.Ordinal);
    private bool _pendingGeneratedHardLinks;

    internal TurnNode SnapshotChild(string path, bool generatedArtifact = false)
    {
        Validate(path);
        var node = Inspect(path, generatedArtifact) ?? throw new IOException($"Verify path disappeared during observation: {path}.");
        if (node.GeneratedLinkCount > 1) _pendingGeneratedHardLinks = true;
        return node;
    }

    internal async Task CompleteGeneratedHardLinksAsync()
    {
        if (!_pendingGeneratedHardLinks) return;
        var aliases = _nodes.Where(pair => pair.Value.GeneratedLinkCount > 1).ToArray();
        // A bind mount can expose the same directory entry twice without increasing st_nlink.
        var mount = OperatingSystem.IsLinux() ? TurnNode.InspectLinuxMount(Root) : 0;
        foreach (var group in aliases.GroupBy(pair => pair.Value.Id, StringComparer.Ordinal))
        {
            Token.ThrowIfCancellationRequested();
            var first = group.First().Value;
            if (group.Count() != first.GeneratedLinkCount || first.LinuxMount != mount)
                throw new IOException("A hard-linked Verify artifact has aliases outside the observed generated outputs.");
        }
        // Check all observed names and counts before opening any shared inode for content.
        Recheck();
        _pendingGeneratedHardLinks = false;
        if (_outputs)
            foreach (var (path, node) in aliases)
                await SnapshotFileAsync(path, node, destination: null, fingerprint: true);
    }

    internal void IncludeSnapshotDirectory(string path) => _snapshotDirectories.Add(path);

    internal async Task SnapshotFileAsync(string path, TurnNode node, string? destination, bool fingerprint)
    {
        if (node.GeneratedLinkCount > 1 && _pendingGeneratedHardLinks) return;
        if (Path.GetFileName(path).Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase))
        {
            // Validate and copy the very same bounded bytes. A config edited between XML
            // validation and copying must not smuggle inline credentials into the mirror.
            if (node.Size is < 0 or > DescriptorLimit) throw new IOException("Oversized Verify NuGet.Config.");
            var bytes = await ReadBytesAsync(path, node);
            RejectNuGetCredentials(bytes);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            CheckDescriptorDigest(path, digest);
            if (destination != null)
            {
                await using var target = CreateSnapshotFile(destination);
                await target.WriteAsync(bytes.AsMemory(), Token);
            }
            if (fingerprint) _files.Add(path, digest);
        }
        else if (!fingerprint)
        {
            // Check size, type and openability even for mutable, non-keyed MSBuild metadata.
            ReserveFile(path, node);
            using var checkedFile = Open(path, node);
        }
        else
        {
            await using var target = destination == null ? null : CreateSnapshotFile(destination);
            await HashFileAsync(path, node, target);
        }
        if (destination != null) SetSnapshotMode(destination, node);
    }

    private static FileStream CreateSnapshotFile(string path)
    {
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    internal static void SetSnapshotMode(string path, TurnNode node)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)node.Mode);
        else if (!node.Directory) File.SetAttributes(path, FileAttributes.Archive | (FileAttributes)node.Mode);
    }

    private static void RejectNuGetCredentials(byte[] bytes)
    {
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = DescriptorLimit });
        XDocument document;
        try { document = XDocument.Load(reader); }
        catch (XmlException ex) { throw new IOException("Invalid Verify NuGet.Config.", ex); }
        if (document.Descendants().Any(e => e.HasElements && e.Name.LocalName.ToLowerInvariant() is ("packagesourcecredentials" or "apikeys")) ||
            document.Descendants().Attributes("value").Any(a => Uri.TryCreate(a.Value, UriKind.Absolute, out var uri) && uri.UserInfo.Length != 0))
            throw new IOException("Verify NuGet.Config contains inline credentials; keep credentials outside the checkout.");
    }

    private void RecordDescriptorDigest(string path, string digest)
    {
        CheckDescriptorDigest(path, digest);
        _descriptorDigests.TryAdd(path, digest);
    }

    private void CheckDescriptorDigest(string path, string digest)
    {
        if (_descriptorDigests.TryGetValue(path, out var expected) && expected != digest)
            throw new IOException($"Verify descriptor changed during observation: {path}.");
    }

    internal VerifyManifest SnapshotManifest()
    {
        if (_pendingGeneratedHardLinks) throw new IOException("Unverified hard-linked Verify artifacts.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_outputs ? "codeninja-verify-artifacts-v2\0"u8 : "codeninja-verify-snapshot-v2\0"u8);
        Span<byte> numeric = stackalloc byte[4];
        foreach (var path in _snapshotDirectories.Concat(_files.Keys).Order(StringComparer.Ordinal))
        {
            Token.ThrowIfCancellationRequested();
            var name = _strictUtf8.GetBytes(path);
            var node = _nodes[path];
            hash.AppendData(node.Directory ? "D"u8 : "F"u8);
            BinaryPrimitives.WriteInt32BigEndian(numeric, name.Length);
            hash.AppendData(numeric);
            hash.AppendData(name);
            BinaryPrimitives.WriteInt32BigEndian(numeric, node.Mode);
            hash.AppendData(numeric);
            if (!node.Directory) hash.AppendData(Convert.FromHexString(_files[path]));
        }
        return new VerifyManifest(Convert.ToHexStringLower(hash.GetHashAndReset()), new ReadOnlyDictionary<string, string>(_files));
    }
}
