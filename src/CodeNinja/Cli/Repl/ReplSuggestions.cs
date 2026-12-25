using System.Globalization;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Skills;

namespace CodeNinja.Cli;

/// <summary>
///     The REPL's suggestions for the <see cref="LineEditor" />: built-in commands then skills for a <c>/word</c> at the
///     start of the line; the argument of <c>/profile</c>, <c>/reasoning</c>, <c>/resume</c>, <c>/config</c>
///     (or <c>/settings</c>), whose keys show their effective values, and <c>/mcp</c> (its subcommands); and project
///     files for a word starting with <c>@</c>. Items match case-insensitively by prefix, an exact match first and the rest
///     in their own order; files by substring of the relative path, ordered by a match at a path-segment start, then
///     length, then ordinal. Every match is returned (files up to 200, sessions the 8 most recent); the editor shows them
///     8 rows at a time.
/// </summary>
/// <remarks>
///     Profiles are resolved and sessions listed at most once per prompt, when their list first opens. Files are listed
///     once per prompt in the background, starting when the prompt begins (<see cref="BeginPrompt" />): a key never waits
///     for the listing, and an <c>@</c> typed before it is ready shows no file suggestions until a later key finds it
///     ready. A failure to list sessions or files, or a file listing that takes over 2 seconds (it is then canceled and
///     not retried within that prompt), shows no suggestions and no error.
/// </remarks>
public sealed class ReplSuggestions : ISuggestionSource
{
    private const string _SignInNeed = "codeninja login chatgpt";

    // The most file matches offered, which bounds sorting and rendering in a large repository.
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

    // How long a prompt's file listing may run before it is canceled and the prompt shows no file suggestions.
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

    // The current prompt's file listing: the relative paths once it succeeded, null after a failure, a cancellation or
    // the timeout; it never faults. Its token source is canceled when the next prompt begins.
    private Task<IReadOnlyList<string>?> _listing = _noListing;
    private CancellationTokenSource? _listingCts;

    private IReadOnlyList<Suggestion>? _profiles;
    private IReadOnlyList<Suggestion>? _sessions;
    private IReadOnlyList<Suggestion>? _settingKeys;

    /// <param name="projectRoot">The project root that file suggestions are relative to.</param>
    /// <param name="settings">The merged settings whose profiles <c>/profile</c> offers.</param>
    /// <param name="skills">The session's current skill catalog.</param>
    /// <param name="hasSignIn">Whether a resolved profile's ChatGPT sign-in is usable; true for one that needs none.</param>
    /// <param name="sessionFolder">This project's session folder.</param>
    /// <param name="currentSessionId">The open session's id, which <c>/resume</c> does not offer.</param>
    /// <param name="sensitiveFiles">The denylist file suggestions leave out.</param>
    /// <param name="discoverFiles">
    ///     Lists the project's files as absolute paths; <see cref="RepositoryFiles.DiscoverAsync" />
    ///     over the whole project with <c>respectIgnore: false</c> (including gitignored files, excluding <c>.git</c>)
    ///     when null.
    /// </param>
    /// <param name="effectiveSettings">
    ///     The merged settings whose values the <c>/config</c> keys show; <paramref name="settings" />
    ///     when null.
    /// </param>
    /// <param name="lifetime">
    ///     The session's lifetime: every file listing is canceled when it is. A token that cannot be canceled
    ///     (the default) leaves only the per-prompt timeout.
    /// </param>
    /// <param name="currentProfile">The live profile whose effort levels are offered after <c>/effort</c>.</param>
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

    /// <summary>The built-in commands offered after <c>/</c>, in <c>/help</c> order (<see cref="Repl.SlashCommands" />).</summary>
    private static IReadOnlyList<Suggestion> Commands { get; } =
        Repl.SlashCommands.Select(command => new Suggestion(command.Name, command.Description)).ToArray();

    /// <summary>
    ///     Test seam: the current prompt's file listing, which completes (it never faults) once the files are listed, the
    ///     listing failed or it timed out.
    /// </summary>
    internal Task FileListing => _listing;

    /// <summary>
    ///     Drops what the previous prompt listed, cancels its file listing if it still runs and starts this prompt's on the
    ///     thread pool, under a token linked to the session's lifetime that times out after 2 seconds. Nothing of the
    ///     discovery runs on the caller's thread, and it never waits for the listing.
    /// </summary>
    public void BeginPrompt()
    {
        _profiles = null;
        _sessions = null;
        _settingKeys = null;

        if (_listingCts is { } previous)
        {
            // A listing still running sees its token canceled, which stays observable after the dispose.
            _listingCts = null;
            previous.Cancel();
            previous.Dispose();
        }

        _listingCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _listingCts.CancelAfter(_fileDiscoveryTimeout);
        var token = _listingCts.Token;
        _listing = Task.Run(() => ListFilesAsync(token));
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

    /// <summary>
    ///     The argument suggestions for the rest of the line after the command word that ends at
    ///     <paramref name="commandEnd" />. The argument is that rest with surrounding whitespace trimmed, as the command reads
    ///     it, so a profile name may contain spaces. The span is exactly that argument, so an accepted item equals it (Enter
    ///     then submits) and a space is appended only when none follows it already.
    /// </summary>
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

    /// <summary>The first index from <paramref name="index" /> on that is not whitespace, or the line's length.</summary>
    private static int SkipWhiteSpace(string line, int index)
    {
        while (index < line.Length && char.IsWhiteSpace(line[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>The first index from <paramref name="index" /> on that is whitespace, or the line's length.</summary>
    private static int SkipToWhiteSpace(string line, int index)
    {
        while (index < line.Length && !char.IsWhiteSpace(line[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>The start of the space-separated word the <paramref name="cursor" /> is in or at the end of.</summary>
    private static int SpaceWordStart(string line, int cursor)
    {
        while (cursor > 0 && line[cursor - 1] != ' ')
        {
            cursor--;
        }

        return cursor;
    }

    /// <summary>The end of the space-separated word the <paramref name="cursor" /> is in or at the start of.</summary>
    private static int SpaceWordEnd(string line, int cursor)
    {
        while (cursor < line.Length && line[cursor] != ' ')
        {
            cursor++;
        }

        return cursor;
    }

    /// <summary>
    ///     Whether <paramref name="word" /> names a built-in command (including <c>/quit</c> and <c>/settings</c>),
    ///     ignoring case.
    /// </summary>
    private static bool IsBuiltInCommand(string word)
    {
        return Repl.IsBuiltInSlashCommand(word);
    }

    private static SuggestionList? List(int start, int end, IReadOnlyList<Suggestion> items, bool appendSpace)
    {
        return items.Count == 0 ? null : new SuggestionList(start, end, items, appendSpace);
    }

    // An exact match comes first, so the editor's Enter submits it rather than accepting a longer item; the rest keep
    // their order (OrderBy is stable).
    private static IReadOnlyList<Suggestion> Filter(IEnumerable<Suggestion> items, string prefix)
    {
        return items.Where(s => s.Item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => !string.Equals(s.Item, prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>The built-in commands, then a <c>/&lt;name&gt;</c> for each skill no built-in shadows.</summary>
    private IEnumerable<Suggestion> CommandItems()
    {
        return Commands.Concat(_skills().Entries
            .Where(skill => !IsBuiltInCommand("/" + skill.Name))
            .Select(skill => new Suggestion("/" + skill.Name, skill.Description)));
    }

    /// <summary>The argument list of the command word <paramref name="command" /> (in lower case); null when it takes none.</summary>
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

    /// <summary>Every <c>main</c> profile in settings order: its model id, or what it needs to be usable.</summary>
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

    /// <summary>Every <c>/config</c> key in catalog order, with its effective value.</summary>
    private IReadOnlyList<Suggestion> SettingItems()
    {
        return SettingsEditor.Values(_effectiveSettings()).Select(v => new Suggestion(v.Key.Name, v.Value)).ToArray();
    }

    /// <summary>This project's most recent sessions except the open one, newest first, with their last-write time.</summary>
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

    /// <summary>
    ///     The project files whose relative path contains <paramref name="query" /> (ignoring case; one leading <c>./</c> is
    ///     dropped), best first. A query with <c>/</c> that is not a substring also matches a path with path segments
    ///     starting with its pieces, in order (<c>src/Repl</c> matches <c>src/CodeNinja/Cli/Repl.cs</c>); such a match counts
    ///     as a segment-start match. A path with a space is inserted in double quotes.
    /// </summary>
    private IReadOnlyList<Suggestion> MatchFiles(string query)
    {
        // Never waits: a listing still running, failed, canceled or timed out offers no files.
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

    /// <summary>
    ///     The best <see cref="_MaxFileSuggestions" /> matches of <paramref name="query" /> among <paramref name="files" />,
    ///     best first. They are kept in a heap whose root is the worst kept one, so a keystroke over a large repository
    ///     never sorts every match.
    /// </summary>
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

    /// <summary>
    ///     The suggestion order reversed: a segment-start match before any other, then the shorter path, then ordinal
    ///     order. A larger value is a better match, so the heap's root is the worst one kept.
    /// </summary>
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

    /// <summary>Null when <paramref name="path" /> does not match; otherwise whether a match starts a path segment.</summary>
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

    /// <summary>
    ///     Null when <paramref name="query" /> is not in <paramref name="path" /> (ignoring case); otherwise whether an
    ///     occurrence starts a path segment.
    /// </summary>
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

    /// <summary>Whether path segments of <paramref name="path" /> start with each of <paramref name="pieces" />, in order.</summary>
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

    /// <summary>
    ///     The project's files relative to the root with <c>/</c> separators, without sensitive ones; null on failure,
    ///     cancellation or timeout. It never faults.
    /// </summary>
    private async Task<IReadOnlyList<string>?> ListFilesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var files = await _discoverFiles(cancellationToken).WaitAsync(cancellationToken);

            return files
                .Where(path => !_sensitiveFiles.IsSensitive(path))
                .Select(path => Path.GetRelativePath(_projectRoot, path).Replace(Path.DirectorySeparatorChar, '/'))
                .Where(path => !path.StartsWith("../", StringComparison.Ordinal) && path != ".." && !Path.IsPathRooted(path))
                .ToArray();
        }
        catch (Exception)
        {
            // A failure, a cancellation or the timeout shows no file suggestions and no error.
            return null;
        }
    }
}
