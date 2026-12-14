using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     <c>/add-dir</c> and <c>--add-dir</c>: session-scoped additional working directories. Adding a directory expands
///     edit-mode write access (for the root session and unrestricted sub-agents), announces the directories and any
///     newly added directory's <c>AGENTS.md</c>/<c>CLAUDE.md</c> to the model via <c>&lt;cn-context kind="dirs"&gt;</c>
///     (keeping the system prompt prefix byte-stable), forwards them to <c>claude</c> and <c>codex</c> external
///     sub-agents, and persists them in the session file as <c>dirs</c> events (restored on resume, carried on handoff,
///     dropped on <c>/clear</c>).
/// </summary>
public partial class Repl
{
    private const string _AddDirUsage = "Usage: /add-dir [<path>] | /add-dir remove <path>";

    // Active additional directories in insertion order, canonicalized and excluding _projectRoot.
    private readonly List<string> _additionalDirectories = [];

    // Directories whose AGENTS.md/CLAUDE.md have already been sent in this session's transcript.
    private readonly HashSet<string> _loadedInstructionDirs = new(ProjectPaths.Comparer);

    // Snapshot of _additionalDirectories last announced to this session's model.
    private string[] _announcedDirs = [];

    // Snapshot of _additionalDirectories last persisted to _store.
    private string[] _recordedDirs = [];

    // Populated by RestoreAdditionalDirectories and displayed right after the "Resumed session ..." line.
    private List<string> _restoredDirs = [];
    private List<string> _missingRestoredDirs = [];

    /// <summary>Seeds the startup additional directories before the gate is constructed.</summary>
    private IReadOnlyList<string> InitAdditionalDirectories(IReadOnlyList<string>? initial)
    {
        _additionalDirectories.Clear();
        if (initial is { Count: > 0 })
        {
            _additionalDirectories.AddRange(AdditionalDirectoryPaths.Deduplicate(initial, _projectRoot));
        }

        return _additionalDirectories;
    }

    /// <summary>Snapshot of the active additional directories for external runners, or null when there are none.</summary>
    private IReadOnlyList<string>? SnapshotAdditionalDirectories()
    {
        return _additionalDirectories.Count > 0 ? [.. _additionalDirectories] : null;
    }

    /// <summary>
    ///     <c>/add-dir</c>: lists additional directories with no argument, adds one with <c>/add-dir &lt;path&gt;</c>,
    ///     or removes one with <c>/add-dir remove &lt;path&gt;</c>.
    /// </summary>
    private Task<bool> AddDirCommand(CommandInput input)
    {
        var argument = input.Argument;
        if (argument.Length == 0)
        {
            ListAdditionalDirectories();

            return _continue;
        }

        if (input.Words.Length >= 2 && string.Equals(input.Words[1], "remove", StringComparison.OrdinalIgnoreCase))
        {
            var afterRemove = argument[input.Words[1].Length..].Trim();
            var target = UnquoteDirectoryPath(afterRemove);
            if (target.Length == 0)
            {
                _terminal.WriteLine(_AddDirUsage);

                return _continue;
            }

            RemoveAdditionalDirectory(target);

            return _continue;
        }

        var path = UnquoteDirectoryPath(argument);
        if (path.Length == 0)
        {
            _terminal.WriteLine(_AddDirUsage);

            return _continue;
        }

        AddAdditionalDirectory(path);

        return _continue;
    }

    private void ListAdditionalDirectories()
    {
        var normalizedRoot = AdditionalDirectoryPaths.Normalize(_projectRoot);
        if (_additionalDirectories.Count == 0)
        {
            _terminal.WriteLine($"No additional directories. Project root: {DisplayText.Safe(normalizedRoot)}");
            _terminal.WriteLine("Usage: /add-dir <path>, /add-dir remove <path>");

            return;
        }

        _terminal.WriteLine($"Project root: {DisplayText.Safe(normalizedRoot)}");
        _terminal.WriteLine("Additional directories:");
        foreach (var dir in _additionalDirectories)
        {
            _terminal.WriteLine($"  - {DisplayText.Safe(dir)}");
        }
    }

    private void AddAdditionalDirectory(string rawPath)
    {
        if (!AdditionalDirectoryPaths.TryResolveExisting(rawPath, _projectRoot, _userHomeOverride, out var fullPath, out var error))
        {
            _terminal.WriteError(error);

            return;
        }

        var normalizedRoot = AdditionalDirectoryPaths.Normalize(_projectRoot);
        if (ProjectPaths.Comparer.Equals(fullPath, normalizedRoot))
        {
            _terminal.WriteLine($"{DisplayText.Safe(fullPath)} is already the project root.");

            return;
        }

        if (_additionalDirectories.Any(d => ProjectPaths.Comparer.Equals(d, fullPath)))
        {
            _terminal.WriteLine($"Directory already added: {DisplayText.Safe(fullPath)}");

            return;
        }

        _additionalDirectories.Add(fullPath);
        Gate.SetAdditionalDirectories(_additionalDirectories);
        PersistDirsIfCreated();
        _terminal.WriteLine($"Added directory: {DisplayText.Safe(fullPath)}");
    }

    private void RemoveAdditionalDirectory(string rawPath)
    {
        if (!AdditionalDirectoryPaths.TryResolve(rawPath, _projectRoot, _userHomeOverride, out var fullPath, out var error))
        {
            _terminal.WriteError(error);

            return;
        }

        var normalizedRoot = AdditionalDirectoryPaths.Normalize(_projectRoot);
        if (ProjectPaths.Comparer.Equals(fullPath, normalizedRoot))
        {
            _terminal.WriteLine("Cannot remove the project root.");

            return;
        }

        var index = _additionalDirectories.FindIndex(d => ProjectPaths.Comparer.Equals(d, fullPath));
        if (index < 0)
        {
            _terminal.WriteLine($"Directory not in session: {DisplayText.Safe(fullPath)}");

            return;
        }

        var removed = _additionalDirectories[index];
        _additionalDirectories.RemoveAt(index);
        _loadedInstructionDirs.Remove(removed);
        Gate.SetAdditionalDirectories(_additionalDirectories);
        PersistDirsIfCreated();
        _terminal.WriteLine($"Removed directory: {DisplayText.Safe(removed)}");
    }

    /// <summary>
    ///     Persists the current directory list when the session file already exists; before the first prompt, the event is
    ///     written in <see cref="TakePendingDirsContextBlock" /> so exiting with no messages leaves no empty file.
    /// </summary>
    private void PersistDirsIfCreated()
    {
        if (!_store.IsCreated)
        {
            return;
        }

        RecordDirsEvent();
    }

    private void RecordDirsEvent()
    {
        try
        {
            _store.AppendDirsEvent(_additionalDirectories);
            _recordedDirs = [.. _additionalDirectories];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record directories in {_store.FilePath}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Called from <see cref="BeginTurn" />: when the session's active additional directories differ from the ones last
    ///     announced to the model, persists the <c>dirs</c> event if not already recorded and returns the
    ///     <c>&lt;cn-context kind="dirs"&gt;</c> block (loading <c>AGENTS.md</c>/<c>CLAUDE.md</c> only for directories whose
    ///     instructions have not yet been sent in this session). Returns null when nothing changed.
    /// </summary>
    private string? TakePendingDirsContextBlock()
    {
        if (AdditionalDirectoryPaths.SequenceEqual(_announcedDirs, _additionalDirectories))
        {
            return null;
        }

        if (!AdditionalDirectoryPaths.SequenceEqual(_recordedDirs, _additionalDirectories))
        {
            RecordDirsEvent();
        }

        var newlyLoaded = _additionalDirectories.Where(d => !_loadedInstructionDirs.Contains(d)).ToList();
        var block = AdditionalDirectoryContext.BuildBlock(_additionalDirectories, newlyLoaded);
        foreach (var dir in newlyLoaded)
        {
            _loadedInstructionDirs.Add(dir);
        }

        _announcedDirs = [.. _additionalDirectories];

        return block;
    }

    /// <summary>A fresh session started by a handoff carries the active additional directories in its file.</summary>
    private void AppendCarriedDirs(SessionStore store)
    {
        if (_additionalDirectories.Count > 0)
        {
            store.AppendDirsEvent(_additionalDirectories);
        }
    }

    /// <summary>
    ///     Updates directory tracking when switching to a fresh session: handoff carries active directories (resetting
    ///     announcement state so the fresh session's first user message receives them and their instructions), while
    ///     <c>/clear</c> drops them.
    /// </summary>
    private void ResetDirsForFreshSession(bool carry)
    {
        _loadedInstructionDirs.Clear();
        _announcedDirs = [];
        if (carry)
        {
            _recordedDirs = [.. _additionalDirectories];
        }
        else
        {
            _additionalDirectories.Clear();
            Gate.SetAdditionalDirectories([]);
            _recordedDirs = [];
        }
    }

    /// <summary>
    ///     Restores additional directories on resume: keeps saved directories that still exist on disk (collecting missing
    ///     ones to warn about), merges any <paramref name="extraDirectories" /> passed via <c>--resume --add-dir</c>, and
    ///     sets the announcement state from <see cref="LoadedSession.DirsAnnounced" />.
    /// </summary>
    private void RestoreAdditionalDirectories(LoadedSession loaded, IReadOnlyList<string>? extraDirectories)
    {
        var saved = loaded.AdditionalDirectories is { Count: > 0 }
            ? AdditionalDirectoryPaths.Deduplicate(loaded.AdditionalDirectories, _projectRoot)
            : [];

        var restored = new List<string>();
        var missing = new List<string>();
        foreach (var dir in saved)
        {
            if (Directory.Exists(dir))
            {
                restored.Add(dir);
            }
            else
            {
                missing.Add(dir);
            }
        }

        var merged = AdditionalDirectoryPaths.Deduplicate(restored.Concat(extraDirectories ?? []), _projectRoot);
        _additionalDirectories.Clear();
        _additionalDirectories.AddRange(merged);
        Gate.SetAdditionalDirectories(_additionalDirectories);

        _recordedDirs = [.. saved];
        _loadedInstructionDirs.Clear();
        if (loaded.DirsAnnounced)
        {
            _announcedDirs = [.. saved];
            foreach (var dir in saved)
            {
                _loadedInstructionDirs.Add(dir);
            }
        }
        else
        {
            _announcedDirs = [];
        }

        _restoredDirs = restored;
        _missingRestoredDirs = missing;
    }

    /// <summary>After <c>Resumed session …</c>: reports skipped missing directories and each restored directory.</summary>
    private void ShowRestoredDirs()
    {
        foreach (var missing in _missingRestoredDirs)
        {
            _terminal.WriteError($"warning: saved additional directory no longer exists and was skipped: {DisplayText.Safe(missing)}");
        }

        foreach (var restored in _restoredDirs)
        {
            _terminal.WriteLine($"Additional directory restored: {DisplayText.Safe(restored)}");
        }

        _restoredDirs = [];
        _missingRestoredDirs = [];
    }

    /// <summary>
    ///     Strips one matching pair of surrounding single or double quotes from <paramref name="text" />, trimmed, so
    ///     <c>/add-dir "/path/with spaces"</c> works alongside unquoted paths with spaces.
    /// </summary>
    private static string UnquoteDirectoryPath(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return trimmed[1..^1].Trim();
        }

        return trimmed;
    }
}
