using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace CodeNinja.Cli;

internal sealed record VerifyManifest(string Id, IReadOnlyDictionary<string, string> Files)
{
    internal static Task<VerifyManifest> CaptureAsync(string root, SensitiveFiles sensitive, CancellationToken cancellationToken) =>
        CaptureCoreAsync(root, null, sensitive, cancellationToken);

    internal static Task<VerifyManifest> CaptureAsync(string root, string solution, SensitiveFiles sensitive, CancellationToken cancellationToken) =>
        CaptureCoreAsync(root, solution, sensitive, cancellationToken);

    private static Task<VerifyManifest> CaptureCoreAsync(string root, string? solution, SensitiveFiles sensitive, CancellationToken cancellationToken) =>
        VerifyInputs.ObserveAsync(root, sensitive, outputs: false, cancellationToken, async scan =>
        {
            var projects = await VerifyLayout.ReadAsync(scan, solution);
            await scan.WalkAsync(string.Empty);
            scan.CheckOutputTrees(projects);
            return scan.Manifest();
        });

    internal static Task<string> ArtifactsAsync(string root, CancellationToken cancellationToken) => ArtifactsCoreAsync(root, null, cancellationToken);

    internal static Task<string> ArtifactsAsync(string root, string solution, CancellationToken cancellationToken) => ArtifactsCoreAsync(root, solution, cancellationToken);

    private static Task<string> ArtifactsCoreAsync(string root, string? solution, CancellationToken cancellationToken) =>
        VerifyInputs.ObserveAsync(root, new SensitiveFiles(root), outputs: true, cancellationToken, async scan =>
        {
            var projects = await VerifyLayout.ReadAsync(scan, solution);
            var observed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var project in projects)
            {
                var output = project.DebugOutput;
                if (observed.Add(output)) await scan.WalkAsync(output, artifactRoot: true);
                if (!scan.HasNonemptyFile(project.DebugAssembly))
                    throw new IOException($"Missing expected Debug assembly for {project.Path}.");
            }
            return scan.Manifest().Id;
        });

    internal static Task<IReadOnlyList<string>> ProjectsAsync(string root, string solution, CancellationToken cancellationToken, Func<VerifyProject, XElement, string?>? selectPath = null) =>
        VerifyInputs.ObserveAsync<IReadOnlyList<string>>(root, new SensitiveFiles(root), outputs: false, cancellationToken, async scan =>
        {
            var layout = new VerifyLayout(scan);
            var projects = await layout.ReadAsync(solution);
            scan.CheckOutputTrees(projects);
            // Select test outputs from the same project XML that established the build layout.
            return projects.Select(p => selectPath == null ? p.Path : selectPath(p, layout.Definition(p))).OfType<string>().Select(scan.Full).ToArray();
        });
}

// A bounded live observation, not an atomic snapshot. As with other real filesystem reads, a
// stuck kernel/filesystem call is not a cancelable operation. No Git command or index is used.
internal sealed partial class VerifyInputs
{
    internal const int DescriptorLimit = 1024 * 1024;
    private const int _MaxEntries = 50_000;
    private const int _MaxDepth = 48;
    private const int _SourceFileBytes = 16 * 1024 * 1024;
    private const int _OutputFileBytes = 128 * 1024 * 1024;
    private const long _SourceBytes = 256L * 1024 * 1024;
    private const long _OutputBytes = 512L * 1024 * 1024;
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);

    private readonly SensitiveFiles _sensitive;
    private readonly bool _outputs;
    private readonly Dictionary<string, TurnNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly CancellationToken _token;
    private long _totalBytes;
    private int _entries;

    internal string Root { get; }
    internal CancellationToken Token => _token;

    private VerifyInputs(
        string root,
        SensitiveFiles sensitive,
        bool outputs,
        CancellationToken cancellationToken,
        bool snapshot)
    {
        _snapshot = snapshot;
        _token = cancellationToken;
        _token.ThrowIfCancellationRequested();
        _sensitive = sensitive;
        _outputs = outputs;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Root != ProjectTrust.Canonical(Root) || TurnNode.Inspect(Root) is not { Directory: true } directory)
            throw new IOException("Verify requires a safe, canonical checkout root without links.");
        _nodes.Add(string.Empty, directory);
        if (_snapshot) _physicalPaths.Add(directory.Id, string.Empty);
    }

    internal static async Task<T> ObserveAsync<T>(
        string root,
        SensitiveFiles sensitive,
        bool outputs,
        CancellationToken cancellationToken,
        Func<VerifyInputs, Task<T>> observe,
        bool snapshot = false)
    {
        try
        {
            var scan = new VerifyInputs(root, sensitive, outputs, cancellationToken, snapshot);
            var result = await observe(scan);
            scan.Recheck();
            return result;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or
                                       ArgumentException or EntryPointNotFoundException or DllNotFoundException)
        {
            throw new IOException("Cannot verify checkout files on this path or filesystem.", ex);
        }
    }

    internal string Full(string path) => path.Length == 0 ? Root : Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
    internal static string Parent(string path) => path.LastIndexOf('/') is var i && i >= 0 ? path[..i] : string.Empty;
    internal static string Join(string parent, string leaf) => parent.Length == 0 ? leaf : parent + "/" + leaf;
    internal bool HasNonemptyFile(string path) => _files.ContainsKey(path) && _nodes[path].Size > 0;

    // Explicit, versioned non-inputs. Everything else in the checkout (including ignored files)
    // is eligible, so a dirty fixture, untracked source or ignored MSBuild configuration drifts.
    internal bool IsInput(string path)
    {
        if (_snapshot && VerifyRecipeSettings.IsExcludedState(path)) return false;
        // Agent instruction files at the checkout root are not build inputs and may be hardlinked.
        // Keep checking nested files with these names, and don't hide a subtree with either name.
        if ((path is "AGENTS.md" or "CLAUDE.md") && TurnNode.Inspect(Full(path)) is not { Directory: true }) return false;
        foreach (var part in path.Split('/'))
        {
            if (part.ToLowerInvariant() is ".git" or "git~1" or "bin" or "obj" or "testresults" or "e2e-out" or "artifacts" or
                ".codeninja" or ".claude" or ".gemini" or ".idea" or ".vs" or ".venv" or ".dotnet" or ".ssh" or ".aws" or ".gnupg" or
                "node_modules" or "__pycache__" or ".ds_store") return false;
        }
        if (path.Equals("tests/evals/out", StringComparison.OrdinalIgnoreCase) || path.StartsWith("tests/evals/out/", StringComparison.OrdinalIgnoreCase)) return false;
        if (Path.GetExtension(path).ToLowerInvariant() is ".log" or ".trx" or ".binlog" or ".snk" or ".jks" or ".keystore" ||
            path.EndsWith(".DotSettings.user", StringComparison.OrdinalIgnoreCase)) return false;
        return !WorkingTreeSnapshots.SensitivePath(_sensitive, path);
    }

    internal IEnumerable<string> Children(string path)
    {
        RequireDirectory(path);
        foreach (var full in Directory.EnumerateFileSystemEntries(Full(path)))
        {
            _token.ThrowIfCancellationRequested();
            if (++_entries > _MaxEntries) throw new IOException("Verify checkout entry limit exceeded.");
            yield return Join(path, Path.GetFileName(full));
        }
    }

    private void RequireDirectory(string path)
    {
        if (Probe(path) is not { Directory: true }) throw new IOException(path.Length == 0 ? "Verify checkout directory changed." : $"Missing or unsafe Verify directory: {path}.");
    }

    // Inspect parents first. If an excluded or unsafe node is required by the recipe, fail closed.
    internal TurnNode? Probe(string path)
    {
        _token.ThrowIfCancellationRequested();
        if (path.Length == 0)
        {
            if (TurnNode.Inspect(Root) is not { Directory: true } root || _nodes[string.Empty] != root)
                throw new IOException("Verify checkout directory changed during observation.");
            return root;
        }
        Validate(path);
        RequireDirectory(Parent(path));
        return Inspect(path);
    }

    private TurnNode? Inspect(string path, bool generatedArtifact = false)
    {
        var node = InspectPath(path, generatedArtifact);
        if (_nodes.TryGetValue(path, out var previous) && previous != node)
            throw new IOException($"Verify path changed during observation: {path}.");
        if (node is not { } entry) return null;
        if (!entry.Directory && !entry.Regular) throw new IOException($"Unsupported Verify path type or link: {path}.");
        if (_snapshot && !_physicalPaths.TryAdd(entry.Id, path))
        {
            var first = _physicalPaths[entry.Id];
            if (first != path && (entry.GeneratedLinkCount == 0 || _nodes[first] != entry))
                throw new IOException("Verify encountered multiple paths for one filesystem entry.");
        }
        _nodes.TryAdd(path, entry);
        return entry;
    }

    private TurnNode? InspectPath(string path, bool generatedArtifact) => generatedArtifact
        ? TurnNode.InspectGeneratedArtifact(Full(path))
        : TurnNode.Inspect(Full(path));

    private void Validate(string path)
    {
        if (!WorkingTreeSnapshots.SafeRelative(path) || path.AsSpan().Count('/') >= _MaxDepth)
            throw new IOException("Verify encountered an unsafe or excessively deep path.");
        var alias = CheckpointNames.Alias(path);
        if (_aliases.TryGetValue(alias, out var previous) && previous != path)
            throw new IOException("Verify encountered aliased checkout paths.");
        _aliases.TryAdd(alias, path);
    }

    internal async Task<byte[]> ReadDescriptorAsync(string path)
    {
        if (!IsInput(path)) throw new IOException("A required Verify input is excluded or sensitive.");
        if (Probe(path) is not { Regular: true, Size: >= 0 and <= DescriptorLimit } node)
            throw new IOException($"Missing, unsafe or oversized Verify descriptor: {path}.");
        var data = await ReadBytesAsync(path, node);
        if (_snapshot)
        {
            var digest = Convert.ToHexStringLower(SHA256.HashData(data));
            RecordDescriptorDigest(path, digest);
        }
        return data;
    }

    private async Task<byte[]> ReadBytesAsync(string path, TurnNode node)
    {
        Reserve(node.Size);
        var data = new byte[(int)node.Size];
        using var stream = Open(path, node);
        await stream.ReadExactlyAsync(data, _token);
        await VerifyEndAsync(stream, path, node);
        return data;
    }

    internal async Task WalkAsync(string path, bool artifactRoot = false)
    {
        foreach (var child in Children(path))
        {
            if (_outputs)
            {
                // Separate publish runs are not part of ordinary Debug test output.
                if (artifactRoot && Path.GetFileName(child).ToLowerInvariant() is ("publish" or "app.publish")) continue;
                if (WorkingTreeSnapshots.SensitivePath(_sensitive, child)) throw new IOException("An output path is sensitive; Debug artifacts cannot be verified.");
            }
            else if (!IsInput(child)) continue;

            Validate(child);
            var node = Inspect(child) ?? throw new IOException($"Verify path disappeared during observation: {child}.");
            if (node.Directory) await WalkAsync(child);
            else
            {
                if (!_outputs && Path.GetFileName(child).Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase))
                    await VerifyLayout.CheckNuGetAsync(this, child);
                await HashFileAsync(child, node);
            }
        }
    }

    // Outputs are not source inputs, but dotnet must not build or clean through links. Check
    // only the selected projects' default output trees (including their ancestors), without reading bytes.
    internal void CheckOutputTrees(IEnumerable<VerifyProject> projects)
    {
        foreach (var directory in projects.Select(p => Parent(p.Path)).Distinct(StringComparer.Ordinal))
        {
            CheckOutputTree(Join(directory, "bin"));
            CheckOutputTree(Join(directory, "obj"));
        }
    }

    private void CheckOutputTree(string path)
    {
        if (Probe(path) is not { } node) return;
        if (!node.Directory) throw new IOException($"Expected a Verify output directory: {path}.");
        CheckOutputEntries(path);
    }

    private void CheckOutputEntries(string path)
    {
        foreach (var child in Children(path))
        {
            Validate(child);
            var entry = Inspect(child) ?? throw new IOException($"Verify output disappeared during observation: {child}.");
            if (entry.Directory) CheckOutputEntries(child);
        }
    }

    private async Task HashFileAsync(string path, TurnNode node, Stream? copy = null)
    {
        if (_files.ContainsKey(path)) return;
        ReserveFile(path, node);
        using var stream = Open(path, node);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            for (var remaining = node.Size; remaining > 0;)
            {
                var length = (int)Math.Min(remaining, buffer.Length);
                var count = await stream.ReadAsync(buffer.AsMemory(0, length), _token);
                if (count == 0) throw new IOException($"Verify file became shorter during observation: {path}.");
                hash.AppendData(buffer.AsSpan(0, count));
                if (copy != null) await copy.WriteAsync(buffer.AsMemory(0, count), _token);
                remaining -= count;
            }
            await VerifyEndAsync(stream, path, node);
            var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (_snapshot) CheckDescriptorDigest(path, digest);
            _files.Add(path, digest);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void ReserveFile(string path, TurnNode node)
    {
        var limit = _outputs ? _OutputFileBytes : _SourceFileBytes;
        if (node.Size < 0 || node.Size > limit)
            throw new IOException($"Verify file exceeds the {limit / (1024 * 1024)} MiB observation limit: {path}.");
        Reserve(node.Size);
    }

    private void Reserve(long size)
    {
        _totalBytes += size;
        if (_totalBytes > (_outputs ? _OutputBytes : _SourceBytes)) throw new IOException("Verify observation byte limit exceeded.");
    }

    private FileStream Open(string path, TurnNode expected)
    {
        var handle = VerifyInputHandles.Open(Root, path, expected, allowHardLinks: expected.GeneratedLinkCount > 1);
        try { return new FileStream(handle, FileAccess.Read, bufferSize: 1); }
        catch { handle.Dispose(); throw; }
    }

    private async Task VerifyEndAsync(FileStream stream, string path, TurnNode expected)
    {
        var trailing = new byte[1];
        if (await stream.ReadAsync(trailing.AsMemory(), _token) != 0 || InspectPath(path, expected.GeneratedLinkCount > 1) != expected)
            throw new IOException($"Verify file changed during observation: {path}.");
    }

    internal VerifyManifest Manifest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_outputs ? "codeninja-verify-artifacts-v1\0"u8 : "codeninja-verify-live-v1\0"u8);
        Span<byte> numeric = stackalloc byte[4];
        foreach (var (path, digest) in _files.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            _token.ThrowIfCancellationRequested();
            var encoded = _strictUtf8.GetBytes(path);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(numeric, encoded.Length);
            hash.AppendData(numeric);
            hash.AppendData(encoded);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(numeric, _nodes[path].Mode);
            hash.AppendData(numeric);
            hash.AppendData(Convert.FromHexString(digest));
        }
        return new VerifyManifest(Convert.ToHexStringLower(hash.GetHashAndReset()), new ReadOnlyDictionary<string, string>(_files));
    }

    private void Recheck()
    {
        if (ProjectTrust.Canonical(Root) != Root) throw new IOException("Verify checkout directory changed during observation.");
        // Parent-before-child check detects swaps and additions/deletions via directory revisions.
        foreach (var (path, expected) in _nodes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            _token.ThrowIfCancellationRequested();
            if (InspectPath(path, expected.GeneratedLinkCount > 1) != expected)
                throw new IOException(path.Length == 0 ? "Verify checkout directory changed during observation." : $"Verify path changed during observation: {path}.");
        }
    }
}
