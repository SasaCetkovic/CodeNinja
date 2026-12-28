using System.Globalization;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Skills;

namespace CodeNinja.Cli;

public sealed class ReplSuggestions : ISuggestionSource
{
    private const string _SignInNeed = "codeninja login chatgpt";

    private const int _MaxFileSuggestions = 200;

    private static readonly IReadOnlyList<Suggestion> _reasoningValues = [new("on", "show reasoning"), new("off", "hide reasoning")];

    private static readonly IReadOnlyList<Suggestion> _mcpSubcommands =
    [
        new("list", "List the MCP servers"),
        new("add", "Add an MCP server"),
        new("remove", "Remove an MCP server")
    ];

    private static readonly IReadOnlyList<Suggestion> _addDirSubcommands =
    [
        new("remove", "Remove an additional directory from this session")
    ];

    private static readonly TimeSpan _fileDiscoveryTimeout = TimeSpan.FromSeconds(2);

    private static readonly Task<IReadOnlyList<string>?> _noListing = Task.FromResult<IReadOnlyList<string>?>(null);
    private readonly Func<string?> _currentSessionId;
    private readonly Func<CancellationToken, Task<List<string>>> _discoverFiles;
    private readonly Func<Settings> _effectiveSettings;
    private readonly Func<Profile>? _currentProfile;
    private readonly Func<Profile, bool> _hasSignIn;
    private readonly CancellationToken _lifetime;

    private readonly string _projectRoot;
    private readonly SensitiveFiles _sensitiveFiles;
    private readonly string _sessionFolder;
    private readonly Settings _settings;
    private readonly Func<SkillCatalog> _skills;

    private readonly Lock _listingLock = new();
    private readonly List<Task> _pendingListings = [];
    private Task<IReadOnlyList<string>?> _listing = _noListing;
    private CancellationTokenSource? _listingCts;

    private IReadOnlyList<Suggestion>? _profiles;
    private IReadOnlyList<Suggestion>? _sessions;
    private IReadOnlyList<Suggestion>? _settingKeys;

    public ReplSuggestions(
        string projectRoot,
        Settings settings,
        Func<SkillCatalog> skills,
        Func<Profile, bool> hasSignIn,
        string sessionFolder,
        Func<string?> currentSessionId,
        SensitiveFiles sensitiveFiles,
        Func<CancellationToken, Task<List<string>>>? discoverFiles = null,
        Func<Settings>? effectiveSettings = null,
        CancellationToken lifetime = default,
        Func<Profile>? currentProfile = null)
    {
        _currentProfile = currentProfile;
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _skills = skills ?? throw new ArgumentNullException(nameof(skills));
        _hasSignIn = hasSignIn ?? throw new ArgumentNullException(nameof(hasSignIn));
        _sessionFolder = sessionFolder ?? throw new ArgumentNullException(nameof(sessionFolder));
        _currentSessionId = currentSessionId ?? throw new ArgumentNullException(nameof(currentSessionId));
        _sensitiveFiles = sensitiveFiles ?? throw new ArgumentNullException(nameof(sensitiveFiles));
        _discoverFiles = discoverFiles ?? (ct => RepositoryFiles.DiscoverAsync(_projectRoot, null, ct, respectIgnore: false));
        _effectiveSettings = effectiveSettings ?? (() => _settings);
        _lifetime = lifetime;
    }

    private static IReadOnlyList<Suggestion> Commands { get; } =
        Repl.SlashCommands.Select(command => new Suggestion(command.Name, command.Description)).ToArray();

    // Only tests wait for discovery; the editor must stay responsive.
    internal Task FileListing => _listing;

    public void BeginPrompt()
    {
        _profiles = null;
        _sessions = null;
        _settingKeys = null;

        lock (_listingLock)
        {
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            _listingCts?.Cancel();
            _listingCts?.Dispose();
            _listingCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            var token = _listingCts.Token;
            _listing = Task.Run(() => ListFilesAsync(token, TimeProvider.System, _sensitiveFiles.IsSensitive));
            _pendingListings.RemoveAll(static task => task.IsCompleted);
            _pendingListings.Add(_listing);
        }
    }

    // Called after lifetime cancellation. A superseded listing may still be releasing its
    // process and the project directory; wait for it at shutdown, never while typing.
    internal async Task DrainListingsAsync()
    {
        Task pending;
        lock (_listingLock)
        {
            _listingCts?.Dispose();
            _listingCts = null;
            pending = Task.WhenAll(_pendingListings);
        }

        try
        {
            await pending.WaitAsync(_fileDiscoveryTimeout);
        }
        catch (TimeoutException)
        {
            // A synchronous probe on a stalled filesystem must not hold session locks open.
            // ListFilesAsync observes late faults and discards results after cancellation.
        }
    }

    public SuggestionList? Suggest(string line, int cursor)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (cursor < 0 || cursor > line.Length)
        {
            return null;
        }

        var firstStart = SkipWhiteSpace(line, 0);
        var firstEnd = SkipToWhiteSpace(line, firstStart);
        var first = line[firstStart..firstEnd];

        if (cursor >= firstStart && cursor <= firstEnd && first.StartsWith('/'))
        {
            return List(firstStart, firstEnd, Filter(CommandItems(), first), appendSpace: true);
        }

        var start = SpaceWordStart(line, cursor);
        var end = SpaceWordEnd(line, cursor);

        if (line[start..end].StartsWith('@'))
        {
            return List(start, end, MatchFiles(line[(start + 1)..end]), appendSpace: false);
        }

        if (cursor > firstEnd && ArgumentItems(first.ToLowerInvariant()) is { } arguments)
        {
            return SuggestArgument(line, firstEnd, arguments);
        }

        return null;
    }

    // Profile names can contain spaces. Match the whole trimmed argument so Enter submits an accepted item.
    private static SuggestionList? SuggestArgument(string line, int commandEnd, Func<IReadOnlyList<Suggestion>> arguments)
    {
        var argumentStart = SkipWhiteSpace(line, commandEnd);
        var argumentEnd = line.Length;
        while (argumentEnd > argumentStart && char.IsWhiteSpace(line[argumentEnd - 1]))
        {
            argumentEnd--;
        }

        return List(argumentStart, argumentEnd, Filter(arguments(), line[argumentStart..argumentEnd]), argumentEnd == line.Length);
    }

    private static int SkipWhiteSpace(string line, int index)
    {
        while (index < line.Length && char.IsWhiteSpace(line[index]))
        {
            index++;
        }

        return index;
    }

    private static int SkipToWhiteSpace(string line, int index)
    {
        while (index < line.Length && !char.IsWhiteSpace(line[index]))
        {
            index++;
        }

        return index;
    }

    private static int SpaceWordStart(string line, int cursor)
    {
        while (cursor > 0 && line[cursor - 1] != ' ')
        {
            cursor--;
        }

        return cursor;
    }

    private static int SpaceWordEnd(string line, int cursor)
    {
        while (cursor < line.Length && line[cursor] != ' ')
        {
            cursor++;
        }

        return cursor;
    }

    private static bool IsBuiltInCommand(string word)
    {
        return Repl.IsBuiltInSlashCommand(word);
    }

    private static SuggestionList? List(int start, int end, IReadOnlyList<Suggestion> items, bool appendSpace)
    {
        return items.Count == 0 ? null : new SuggestionList(start, end, items, appendSpace);
    }

    // Put exact matches first so Enter submits them rather than accepting a longer item.
    private static IReadOnlyList<Suggestion> Filter(IEnumerable<Suggestion> items, string prefix)
    {
        return items.Where(s => s.Item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => !string.Equals(s.Item, prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private IEnumerable<Suggestion> CommandItems()
    {
        return Commands.Concat(_skills().Entries
            .Where(skill => !IsBuiltInCommand("/" + skill.Name))
            .Select(skill => new Suggestion("/" + skill.Name, skill.Description)));
    }

    private Func<IReadOnlyList<Suggestion>>? ArgumentItems(string command)
    {
        return Repl.FindSlashCommand(command)?.Arguments switch
        {
            SlashArguments.Profiles => () => _profiles ??= ProfileItems(),
            SlashArguments.EffortLevels => EffortItems,
            SlashArguments.ReasoningValues => () => _reasoningValues,
            SlashArguments.Sessions => () => _sessions ??= SessionItems(),
            SlashArguments.SettingKeys => () => _settingKeys ??= SettingItems(),
            SlashArguments.McpSubcommands => () => _mcpSubcommands,
            SlashArguments.AddDirSubcommands => () => _addDirSubcommands,
            _ => null
        };
    }

    private IReadOnlyList<Suggestion> EffortItems()
    {
        var profile = _currentProfile?.Invoke();
        var levels = profile?.EffortOptions ?? Profile.DefaultEffortOptions;
        return [.. levels.Select(level => new Suggestion(level, level == profile?.EffectiveEffort ? "current" : "reasoning effort")),
            new("default", "reset to the profile default")];
    }

    private IReadOnlyList<Suggestion> ProfileItems()
    {
        var items = new List<Suggestion>();
        foreach (var name in (_settings.Profiles ?? []).Where(p => !p.IsSub).Select(p => p.Name))
        {
            string description;
            try
            {
                var profile = ProfileResolver.ResolveProfile(_settings, name);
                description = _hasSignIn(profile) ? profile.Model ?? string.Empty : "needs " + _SignInNeed;
            }
            catch (UnsetEnvironmentVariableException ex)
            {
                description = "needs " + ex.VariableName;
            }
            catch (Exception ex)
            {
                description = ex.Message;
            }

            items.Add(new Suggestion(name, description));
        }

        return items;
    }

    private IReadOnlyList<Suggestion> SettingItems()
    {
        return SettingsEditor.Values(_effectiveSettings()).Select(v => new Suggestion(v.Key.Name, v.Value)).ToArray();
    }

    private IReadOnlyList<Suggestion> SessionItems()
    {
        try
        {
            return SessionStore.ListRecent(_sessionFolder, _currentSessionId(), LineEditor.MaxRows)
                .Select(s => new Suggestion(s.SessionId, s.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private IReadOnlyList<Suggestion> MatchFiles(string query)
    {
        // The editor calls this on every keystroke, so it must never wait for discovery.
        if (_listing is not { IsCompletedSuccessfully: true, Result: { } files })
        {
            return [];
        }

        if (query.StartsWith("./", StringComparison.Ordinal))
        {
            query = query[2..];
        }

        return BestFileMatches(files, query).Select(m => new Suggestion(m.Path.Contains(' ') ? "\"" + m.Path + "\"" : m.Path)).ToArray();
    }

    // A bounded worst-first heap avoids sorting every match on each keystroke in large repositories.
    private static FileMatch[] BestFileMatches(IReadOnlyList<string> files, string query)
    {
        var pieces = query.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var best = new PriorityQueue<FileMatch, FileMatch>(_MaxFileSuggestions + 1, FileMatchWorstFirst.Instance);
        foreach (var path in files)
        {
            if (Match(path, query, pieces) is not { } segmentStart)
            {
                continue;
            }

            var match = new FileMatch(path, segmentStart);
            if (best.Count < _MaxFileSuggestions)
            {
                best.Enqueue(match, match);
            }
            else if (FileMatchWorstFirst.Instance.Compare(match, best.Peek()) > 0)
            {
                best.DequeueEnqueue(match, match);
            }
        }

        var kept = new FileMatch[best.Count];
        for (var i = kept.Length - 1; i >= 0; i--)
        {
            kept[i] = best.Dequeue();
        }

        return kept;
    }

    private readonly record struct FileMatch(string Path, bool SegmentStart);

    private sealed class FileMatchWorstFirst : IComparer<FileMatch>
    {
        public static readonly FileMatchWorstFirst Instance = new();

        public int Compare(FileMatch x, FileMatch y)
        {
            if (x.SegmentStart != y.SegmentStart)
            {
                return x.SegmentStart ? 1 : -1;
            }

            if (x.Path.Length != y.Path.Length)
            {
                return y.Path.Length.CompareTo(x.Path.Length);
            }

            return string.CompareOrdinal(y.Path, x.Path);
        }
    }

    // False is still a match, ranked below segment starts. Only null excludes the file.
    private static bool? Match(string path, string query, string[] pieces)
    {
        if (MatchSubstring(path, query) is { } segmentStart)
        {
            return segmentStart;
        }

        if (pieces.Length < 2 || !query.Contains('/'))
        {
            return null;
        }

        return MatchPieces(path, pieces) ? true : null;
    }

    private static bool? MatchSubstring(string path, string query)
    {
        var found = false;
        for (var at = path.IndexOf(query, StringComparison.OrdinalIgnoreCase);
             at >= 0;
             at = at + 1 <= path.Length ? path.IndexOf(query, at + 1, StringComparison.OrdinalIgnoreCase) : -1)
        {
            if (IsSegmentStart(path, at))
            {
                return true;
            }

            found = true;

            if (query.Length == 0)
            {
                break;
            }
        }

        return found ? false : null;
    }

    private static bool MatchPieces(string path, string[] pieces)
    {
        var from = 0;
        foreach (var piece in pieces)
        {
            var at = path.IndexOf(piece, from, StringComparison.OrdinalIgnoreCase);
            while (at >= 0 && !IsSegmentStart(path, at))
            {
                at = path.IndexOf(piece, at + 1, StringComparison.OrdinalIgnoreCase);
            }

            if (at < 0)
            {
                return false;
            }

            from = at + piece.Length;
        }

        return true;
    }

    private static bool IsSegmentStart(string path, int index)
    {
        return index == 0 || path[index - 1] == '/';
    }

    internal async Task<IReadOnlyList<string>?> ListFilesAsync(CancellationToken cancellationToken,
        TimeProvider clock, Func<string, bool> isSensitive)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Bound discovery, not filtering a large completed listing. Both phases still
            // stop on a new prompt or shutdown. Await rg itself so it can release the cwd.
            List<string> files;
            using (var deadline = new CancellationTokenSource(_fileDiscoveryTimeout, clock))
            using (var discovery = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token))
            {
                files = await _discoverFiles(discovery.Token);
                discovery.Token.ThrowIfCancellationRequested();
            }

            var suggestions = new List<string>();
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isSensitive(file)) continue;
                var path = Path.GetRelativePath(_projectRoot, file).Replace(Path.DirectorySeparatorChar, '/');
                if (!path.StartsWith("../", StringComparison.Ordinal) && path != ".." && !Path.IsPathRooted(path))
                {
                    suggestions.Add(path);
                }
            }
            return suggestions;
        }
        catch (Exception)
        {
            // The editor never awaits this background task, so a fault would go unobserved.
            return null;
        }
    }
}
