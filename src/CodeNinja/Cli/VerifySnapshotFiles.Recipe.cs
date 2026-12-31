namespace CodeNinja.Cli;

internal sealed partial class VerifySnapshotFiles
{
    private sealed class Sources(VerifyInputs scan, VerifyRecipeSettings recipe, SensitiveFiles sensitive, Materialization? target)
    {
        private readonly HashSet<string> _missing = new(recipe.Inputs, StringComparer.Ordinal);
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private bool _hasFiles;

        internal async Task<HashSet<string>> CaptureAsync()
        {
            var filters = new Filters(new(recipe.Inputs), new(recipe.Exclude ?? []), new(recipe.Outputs));
            await WalkAsync(string.Empty, filters, selected: recipe.Inputs.Count == 0, literal: false);
            if (_missing.FirstOrDefault() is { } input) throw new IOException($"Missing required Verify input: {input}.");
            if (!_hasFiles) throw new IOException("No files selected for the Verify snapshot.");
            return _names;
        }

        private readonly record struct Filters(VerifyRecipeFiles Inputs, VerifyRecipeFiles Exclude, VerifyRecipeFiles Outputs)
        {
            internal Filters? Child(string name)
            {
                // Excluded paths are never observed, including for collisions with literal roots.
                var exclude = Exclude.Child(name, checkAliases: false);
                return exclude.Matched ? null : new Filters(Inputs.Child(name), exclude, Outputs.Child(name));
            }
        }

        private async Task WalkAsync(string directory, Filters filters, bool selected, bool literal)
        {
            foreach (var path in scan.Children(directory))
            {
                var name = Path.GetFileName(path);
                if (filters.Child(name) is not { } child || child.Outputs.Matched) continue;
                var include = selected || child.Inputs.Matched;
                if (!include && !child.Inputs.CanDescend) continue;
                var strict = literal || child.Inputs.Literal;
                if (Skip(path, child.Inputs.Named, strict)) continue;
                // Exclude generated directory entries, even if linked, without following them.
                // A regular file with the same name (e.g. tools/build) is still a source.
                if (!child.Inputs.Named && (name == "__pycache__" || !strict && GeneratedDirectory(name)) &&
                    TurnNode.Inspect(scan.Full(path)) is { Regular: false }) continue;
                var node = scan.SnapshotChild(path);
                if (include)
                {
                    child.Inputs.NoteMatches(_missing);
                    if (node.Directory) IncludeDirectory(path);
                    else await IncludeFileAsync(path, node);
                }
                if (!node.Directory) continue;
                await WalkAsync(path, child, include, strict);
                if (target != null && _names.Contains(path)) VerifyInputs.SetSnapshotMode(target.Full(path), node);
            }
        }

        private bool Skip(string path, bool named, bool strict)
        {
            if (Path.GetFileName(path) == ".DS_Store" && !named) return true;
            if (Restricted(path, sensitive))
            {
                if (strict) throw new IOException("A Verify input is sensitive or reserved for metadata or runner state.");
                return true;
            }
            if (named || strict) return false;
            if (path is "AGENTS.md" or "CLAUDE.md") return true;
            return Path.GetExtension(path).ToLowerInvariant() is ".log" or ".trx" or ".binlog" or ".pyc" or ".pyo" ||
                path.EndsWith(".DotSettings.user", StringComparison.OrdinalIgnoreCase);
        }

        // Directory defaults are not filename defaults: tools/build may be the build script.
        private static bool GeneratedDirectory(string name) => name.ToLowerInvariant() is
            "node_modules" or ".venv" or "venv" or "target" or "dist" or "build" or "out" or "coverage" or
            "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache" or ".tox" or ".nox" or ".cache" or
            ".gradle" or ".next" or ".turbo" or ".parcel-cache" or "testresults" or "e2e-out" or "artifacts";

        // Only create a glob's ancestors once a descendant actually matches. Empty selected
        // directories are inputs too; both groups must survive in the frozen name set.
        private void IncludeDirectory(string path)
        {
            if (path.Length == 0 || !_names.Add(path)) return;
            IncludeDirectory(VerifyInputs.Parent(path));
            scan.IncludeSnapshotDirectory(path);
            target?.CreateDirectory(path);
        }

        private async Task IncludeFileAsync(string path, TurnNode node)
        {
            IncludeDirectory(VerifyInputs.Parent(path));
            _names.Add(path);
            _hasFiles = true;
            await scan.SnapshotFileAsync(path, node, target?.Full(path), fingerprint: true);
        }
    }

    // Never re-run input discovery against a built tree. A new file below a source
    // directory is a write, not a source, even if it matches an input glob.
    private sealed class PrivateTree(
        VerifyInputs scan,
        VerifyRecipeSettings recipe,
        SensitiveFiles sensitive,
        HashSet<string> copied,
        Pass pass)
    {
        private readonly HashSet<string> _missing = new(recipe.Outputs, StringComparer.Ordinal);

        private enum Generated { None, Empty, Nonempty }

        internal async Task<bool> InspectAsync()
        {
            var result = await WalkAsync(string.Empty, new(recipe.Outputs), output: !recipe.TestOnly && recipe.Outputs.Count == 0);
            await scan.CompleteGeneratedHardLinksAsync();
            if (pass == Pass.Artifacts && _missing.FirstOrDefault() is { } output)
                throw new IOException($"Missing or empty required Verify output: {output}.");
            return result == Generated.Nonempty;
        }

        private async Task<Generated> WalkAsync(string directory, VerifyRecipeFiles outputs, bool output)
        {
            var result = Generated.None;
            foreach (var path in scan.Children(directory))
            {
                var child = outputs.Child(Path.GetFileName(path));
                var generated = await InspectChildAsync(path, child, output || child.Matched);
                if (generated == Generated.Nonempty) child.NoteMatches(_missing);
                if (generated > result) result = generated;
            }
            return result;
        }

        private async Task<Generated> InspectChildAsync(string path, VerifyRecipeFiles outputs, bool selected)
        {
            if (Restricted(path, sensitive)) throw new IOException("A Verify path is sensitive or reserved for metadata or runner state.");
            var source = copied.Contains(path);
            var node = scan.SnapshotChild(path, generatedArtifact: selected && !source && !recipe.TestOnly && recipe.Outputs.Count == 0);
            var fingerprint = source == (pass == Pass.Inputs);
            if (node.Directory)
            {
                if (fingerprint) scan.IncludeSnapshotDirectory(path);
                var children = await WalkAsync(path, outputs, selected);
                // A new directory may be just the parent of a matched output glob.
                if (source || children != Generated.None) return children;
                if (selected) return Generated.Empty;
            }
            else if (source || selected)
            {
                if (fingerprint) await scan.SnapshotFileAsync(path, node, destination: null, fingerprint: true);
                if (source) return Generated.None;
                return node.Size > 0 ? Generated.Nonempty : Generated.Empty;
            }
            throw new IOException("An undeclared path was written in the Verify mirror.");
        }
    }
}
