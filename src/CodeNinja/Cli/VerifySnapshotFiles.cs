namespace CodeNinja.Cli;

// One owned mirror at a time. Live-only observations can run concurrently and never
// replace the set of names copied into this mirror.
internal sealed partial class VerifySnapshotFiles(string root, VerifyToolSettings settings, SensitiveFiles sensitive)
{
    private const UnixFileMode _OwnerDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private HashSet<string>? _copied;
    private string? _emptyArtifacts;

    internal Task<VerifyManifest> CaptureAsync(string? destination, CancellationToken cancellationToken) =>
        ScanAsync(root, destination, Pass.Live, cancellationToken);

    internal Task<VerifyManifest> InspectAsync(string mirror, CancellationToken cancellationToken) =>
        ScanAsync(mirror, null, Pass.Inputs, cancellationToken);

    internal async Task<string> ArtifactsAsync(string mirror, CancellationToken cancellationToken) =>
        (await ScanAsync(mirror, null, Pass.Artifacts, cancellationToken)).Id;

    private async Task<VerifyManifest> ScanAsync(string location, string? destination, Pass pass, CancellationToken cancellationToken)
    {
        HashSet<string>? captured = null;
        var emptyArtifacts = false;
        var manifest = await VerifyInputs.ObserveAsync(location, sensitive, pass == Pass.Artifacts, cancellationToken, async scan =>
        {
            if (pass != Pass.Live)
            {
                CheckMirror(scan.Root);
                if (ProjectPaths.TryRelative(Path.GetFullPath(root), scan.Root) != null)
                    throw new IOException("Verify mirror must be outside the checkout.");
            }
            var target = destination == null ? null : Materialization.Open(scan.Root, destination);
            if (settings.Recipe is { } recipe)
            {
                if (pass == Pass.Live) captured = await new Sources(scan, recipe, sensitive, target).CaptureAsync();
                else
                {
                    var tree = new PrivateTree(scan, recipe, sensitive, _copied ?? throw new IOException("Missing Verify snapshot."), pass);
                    var nonempty = await tree.InspectAsync();
                    emptyArtifacts = pass == Pass.Artifacts && !recipe.TestOnly && !nonempty;
                }
            }
            else if (settings.Solution is { } solution)
            {
                var projects = await VerifyLayout.ReadAsync(scan, solution);
                await new DotnetTree(scan, target, pass, sensitive).ScanAsync(projects);
            }
            else throw new IOException("Verify snapshot needs a recipe or a solution.");
            target?.CheckIdentity();
            if (pass != Pass.Live) CheckMirror(scan.Root);
            return scan.SnapshotManifest();
        }, snapshot: true);
        if (destination != null)
        {
            _copied = captured;
            _emptyArtifacts = null;
        }
        if (!emptyArtifacts) return manifest;
        // Empty trees are not reusable. Still check their names and modes across test runs.
        _emptyArtifacts ??= manifest.Id;
        if (_emptyArtifacts != manifest.Id) throw new IOException("Private build artifacts changed.");
        return manifest with { Id = string.Empty };
    }

    private static bool Restricted(string path, SensitiveFiles sensitive) =>
        VerifyRecipeSettings.IsExcludedState(path) || VerifyRecipeSettings.IsRestrictedPath(path, sensitive) ||
        WorkingTreeSnapshots.SensitivePath(sensitive, path);

    private static TurnNode CheckMirror(string path)
    {
        if (path != ProjectTrust.Canonical(path) || TurnNode.Inspect(path) is not { Directory: true } node ||
            !OperatingSystem.IsWindows() && node.Mode != (int)_OwnerDirectory)
            throw new IOException("Verify requires a canonical owner-private mirror directory.");
        return node;
    }

    private enum Pass { Live, Inputs, Artifacts }
    private enum Entry { None, Input, Output, Intermediate }

    private sealed class DotnetTree(VerifyInputs scan, Materialization? target, Pass pass, SensitiveFiles sensitive)
    {
        private readonly Dictionary<string, (string Path, Entry Kind)> _outputs = new(StringComparer.OrdinalIgnoreCase);

        internal async Task ScanAsync(IReadOnlyList<VerifyProject> projects)
        {
            if (pass != Pass.Live)
            {
                foreach (var parent in projects.Select(p => VerifyInputs.Parent(p.Path)).Distinct(StringComparer.Ordinal))
                {
                    AddRoot(VerifyInputs.Join(parent, "bin"), Entry.Output);
                    AddRoot(VerifyInputs.Join(parent, "obj"), Entry.Intermediate);
                }
            }
            await WalkAsync(string.Empty, Entry.None);
            if (pass != Pass.Artifacts) return;
            foreach (var project in projects)
            {
                var assembly = VerifyInputs.Join(VerifyInputs.Parent(project.Path), $"bin/Debug/{project.Framework}/{project.Assembly}.dll");
                if (!scan.HasNonemptyFile(assembly)) throw new IOException($"Missing expected Debug assembly for {project.Path}.");
            }
        }

        private void AddRoot(string path, Entry kind)
        {
            if (!_outputs.TryAdd(CheckpointNames.Alias(path), (path, kind)))
                throw new IOException("Verify output roots overlap or alias one another.");
        }

        private Entry Classify(string path, Entry parent)
        {
            if (parent is Entry.Output or Entry.Intermediate) return parent;
            if (!_outputs.TryGetValue(CheckpointNames.Alias(path), out var rule)) return scan.IsInput(path) ? Entry.Input : Entry.None;
            if (path != rule.Path) throw new IOException("Verify encountered an alias of a declared path.");
            return rule.Kind;
        }

        private bool IsDependencyFile(string path) =>
            _outputs.TryGetValue(CheckpointNames.Alias(VerifyInputs.Parent(path)), out var parent) && parent.Kind == Entry.Intermediate &&
            Path.GetFileName(path).ToLowerInvariant() is var name &&
            (name == "project.assets.json" || name.EndsWith(".nuget.g.props", StringComparison.Ordinal) || name.EndsWith(".nuget.g.targets", StringComparison.Ordinal));

        private async Task WalkAsync(string path, Entry parent)
        {
            foreach (var child in scan.Children(path)) await WalkChildAsync(child, Classify(child, parent));
        }

        private async Task WalkChildAsync(string path, Entry kind)
        {
            if (kind == Entry.None)
            {
                if (pass != Pass.Live) throw new IOException("An undeclared path was written in the Verify mirror.");
                return;
            }
            if (Restricted(path, sensitive)) throw new IOException("A Verify path is sensitive or reserved for metadata or runner state.");
            var node = scan.SnapshotChild(path);
            if (!node.Directory && _outputs.ContainsKey(CheckpointNames.Alias(path))) throw new IOException($"Expected a Verify directory: {path}.");
            if (node.Directory && kind == Entry.Intermediate && IsDependencyFile(path)) throw new IOException($"Expected a Verify dependency file: {path}.");
            if (node.Directory)
            {
                if (pass == Pass.Inputs && kind != Entry.Input) return;
                if (kind == Entry.Input && pass != Pass.Artifacts || kind == Entry.Output && pass == Pass.Artifacts)
                    scan.IncludeSnapshotDirectory(path);
                var targetPath = target?.CreateDirectory(path);
                await WalkAsync(path, kind);
                if (targetPath != null) VerifyInputs.SetSnapshotMode(targetPath, node);
            }
            else if (kind == Entry.Input && pass != Pass.Artifacts)
                await scan.SnapshotFileAsync(path, node, target?.Full(path), fingerprint: true);
            else if (pass == Pass.Artifacts && kind is (Entry.Output or Entry.Intermediate))
                await scan.SnapshotFileAsync(path, node, destination: null, fingerprint: kind == Entry.Output || IsDependencyFile(path));
        }
    }

    private sealed class Materialization(string root, string identity)
    {
        internal static Materialization Open(string checkout, string destination)
        {
            var mirror = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            var node = CheckMirror(mirror);
            if (ProjectPaths.TryRelative(checkout, mirror) != null || Directory.EnumerateFileSystemEntries(mirror).Any())
                throw new IOException("Verify needs an empty mirror outside the checkout.");
            return new Materialization(mirror, node.Id);
        }

        internal string Full(string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

        internal string CreateDirectory(string path)
        {
            var full = Full(path);
            if (TurnNode.Inspect(full) != null) throw new IOException("Verify encountered an aliased mirror path.");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(full);
            else Directory.CreateDirectory(full, _OwnerDirectory);
            return full;
        }

        internal void CheckIdentity()
        {
            if (CheckMirror(root).Id != identity) throw new IOException("Verify mirror changed during materialization.");
        }
    }
}
