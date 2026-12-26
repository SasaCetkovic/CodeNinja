using CodeNinja.Session;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _AddDirUsage = "Usage: /add-dir [<path>] | /add-dir remove <path>";

    private readonly Func<string, bool> _additionalDirectoryTrusted;
    private readonly List<string> _additionalDirectories = [];
    private readonly HashSet<string> _loadedInstructionDirs = new(ProjectPaths.Comparer);

    // A directory change can reach the session file before the model sees it on the next turn.
    private bool _resetCopiedDirs;
    private string[] _announcedDirs = [];
    private string[] _recordedDirs = [];

    private List<string> _restoredDirs = [];
    private List<string> _missingRestoredDirs = [];

    private IReadOnlyList<string> InitAdditionalDirectories(IReadOnlyList<string>? initial)
    {
        _additionalDirectories.Clear();
        if (initial is { Count: > 0 })
        {
            _additionalDirectories.AddRange(AdditionalDirectoryPaths.Deduplicate(initial, _projectRoot).Where(_additionalDirectoryTrusted));
        }

        return _additionalDirectories;
    }

    private IReadOnlyList<string>? SnapshotAdditionalDirectories()
    {
        return _additionalDirectories.Count > 0 ? [.. _additionalDirectories] : null;
    }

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

        if (!_additionalDirectoryTrusted(fullPath))
        {
            _terminal.WriteError("/add-dir requires a trusted project and separate trust for that directory (trust grant).");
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

    // Defer the first write until a prompt so exiting with no messages leaves no empty file.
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

    // Send directory changes with the next user message to keep the system prompt prefix byte-stable.
    private string? TakePendingDirsContextBlock()
    {
        if (!_resetCopiedDirs && AdditionalDirectoryPaths.SequenceEqual(_announcedDirs, _additionalDirectories))
        {
            return null;
        }

        if (!AdditionalDirectoryPaths.SequenceEqual(_recordedDirs, _additionalDirectories))
        {
            RecordDirsEvent();
        }

        var newlyLoaded = _additionalDirectories.Where(d => !_loadedInstructionDirs.Contains(d)).ToList();
        var block = AdditionalDirectoryContext.BuildBlock(_additionalDirectories, newlyLoaded, toolHints: _harness.ToolNames is null);
        foreach (var dir in newlyLoaded)
        {
            _loadedInstructionDirs.Add(dir);
        }

        _announcedDirs = [.. _additionalDirectories];
        _resetCopiedDirs = false;

        return block;
    }

    private void AppendCarriedDirs(SessionStore store)
    {
        if (_additionalDirectories.Count > 0)
        {
            store.AppendDirsEvent(_additionalDirectories);
        }
    }

    // Even when a handoff keeps the directories, the new transcript still needs their instructions.
    private void ResetDirsForFreshSession(bool carry)
    {
        _resetCopiedDirs = false;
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

        var merged = AdditionalDirectoryPaths.Deduplicate(restored.Concat((extraDirectories ?? []).Where(_additionalDirectoryTrusted)), _projectRoot);
        _additionalDirectories.Clear();
        _additionalDirectories.AddRange(merged);
        Gate.SetAdditionalDirectories(_additionalDirectories);

        _recordedDirs = [.. saved];
        _resetCopiedDirs = false;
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

    // Paths with spaces are valid with or without quotes.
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
