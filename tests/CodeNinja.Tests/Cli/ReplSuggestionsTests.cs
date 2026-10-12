using System.Globalization;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Skills;

namespace CodeNinja.Tests.Cli;

public sealed class ReplSuggestionsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-suggestions-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplSuggestionsTests() => Directory.CreateDirectory(Project);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private SkillCatalog Skills(params string[] names)
    {
        foreach (string name in names)
        {
            string folder = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: About {name}\n---\nbody");
        }
        return SkillCatalog.Discover(Project, userHomeOverride: Path.Combine(_root, "home"),
            xdgConfigHomeOverride: Path.Combine(_root, "config"));
    }

    /// <summary>
    /// A source whose first prompt has begun: its file listing runs on the thread pool, so a test that needs the files
    /// awaits <see cref="ReplSuggestions.FileListing"/> first.
    /// </summary>
    private ReplSuggestions Create(SkillCatalog? skills = null, Settings? settings = null, Func<Profile, bool>? hasSignIn = null,
        string? currentSession = null, Func<CancellationToken, Task<List<string>>>? files = null, SensitiveFiles? sensitive = null,
        CancellationToken lifetime = default)
    {
        var catalog = skills ?? SkillCatalog.Empty;
        var source = new ReplSuggestions(Project, settings ?? new Settings(), () => catalog, hasSignIn ?? (_ => true), Sessions,
            () => currentSession, sensitive ?? new SensitiveFiles(Project), files ?? (_ => Task.FromResult(new List<string>())),
            lifetime: lifetime);
        source.BeginPrompt();
        return source;
    }

    private static string[] Items(SuggestionList? list) => list?.Items.Select(i => i.Item).ToArray() ?? [];

    private static SuggestionList? At(ReplSuggestions source, string line) => source.Suggest(line, line.Length);

    [Fact]
    public void ASlashWordAtTheStartListsBuiltInsThenSkillsByPrefixIgnoringCase()
    {
        var source = Create(Skills("help", "review-guide", "deploy"));
        var all = At(source, "/");
        Assert.Equal(ReplSuggestions.Commands.Select(c => c.Item).Concat(["/deploy", "/review-guide"]), Items(all));
        Assert.Equal((0, 1, true), (all!.Start, all.End, all.AppendSpace));

        // A skill named like a built-in is not offered, as the built-in wins.
        Assert.Equal(["/diff", "/deploy"], Items(At(source, "/D")));
        Assert.Equal("About deploy", At(source, "/de")!.Items.Single().Description);
        Assert.Equal(["/help"], Items(At(source, "/help")));
        Assert.Null(At(source, "/zzz"));

        // Only the first word of the line, and the token is the whole word around the cursor.
        Assert.Null(At(source, "say /help"));
        var middle = source.Suggest("  /pro rest", 4);
        Assert.Equal((2, 6), (middle!.Start, middle.End));
        Assert.Equal(["/profile"], Items(middle));
    }

    [Fact]
    public void TheCommandWordAndItsArgumentEndAtAnyWhitespaceAsTheCommandReadsThem()
    {
        var source = Create(settings: new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["ds"] = new(ModelId: "ds-model"),
            ["other"] = new(ModelId: "other-model")
        }));

        var lineBreak = source.Suggest("/pro\nrest", 2);
        Assert.Equal(["/profile"], Items(lineBreak));
        Assert.Equal((0, 4), (lineBreak!.Start, lineBreak.End));

        var tab = source.Suggest("/pro\trest", 4);
        Assert.Equal(["/profile"], Items(tab));
        Assert.Equal((0, 4), (tab!.Start, tab.End));

        var leading = source.Suggest("\n/pro", 5);
        Assert.Equal(["/profile"], Items(leading));
        Assert.Equal((1, 5), (leading!.Start, leading.End));

        var argument = source.Suggest("/profile\nd", 10);
        Assert.Equal(["ds"], Items(argument));
        Assert.Equal((9, 10), (argument!.Start, argument.End));
    }

    [Fact]
    public void TheArgumentIsTheTrimmedRestOfTheLineWhereverTheCursorIsPastTheCommandWord()
    {
        var source = Create(settings: new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["ds"] = new(ModelId: "ds-model"),
            ["ds-2"] = new(ModelId: "ds-2-model"),
            ["other"] = new(ModelId: "other-model"),
            ["Kimi K3"] = new(ModelId: "kimi-model")
        }));
        // The items joined with '|', the span and whether accepting appends a space.
        static (string, int, int, bool) Shape(SuggestionList? list) =>
            (string.Join('|', Items(list)), list!.Start, list.End, list.AppendSpace);

        // DW-234: trailing whitespace is not part of the argument, and accepting adds no second space.
        Assert.Equal(("ds|ds-2", 9, 11, false), Shape(source.Suggest("/profile ds ", 12)));
        Assert.Equal(("ds|ds-2", 9, 11, false), Shape(source.Suggest("/profile ds\t", 12)));
        Assert.Equal(("ds|ds-2", 9, 11, false), Shape(source.Suggest("/profile ds \t", 13)));

        // DW-235: the cursor inside the whitespace run before the argument reads the same argument.
        Assert.Equal(("ds|ds-2", 10, 12, true), Shape(source.Suggest("/profile\t\tds", 9)));
        Assert.Equal(("ds|ds-2", 10, 12, true), Shape(source.Suggest("/profile  ds", 9)));
        Assert.Equal(("ds|ds-2", 10, 12, false), Shape(source.Suggest("/profile\t\tds\t", 9)));

        // A whitespace-only argument lists every item with an empty span at the line end.
        const string all = "ds|ds-2|other|Kimi K3";
        Assert.Equal((all, 11, 11, true), Shape(source.Suggest("/profile \t ", 9)));
        Assert.Equal((all, 11, 11, true), Shape(source.Suggest("/profile \t ", 11)));
        Assert.Equal((all, 10, 10, true), Shape(source.Suggest("/profile\t\t", 10)));

        // A name with a space keeps matching up to the last non-whitespace character.
        Assert.Equal(("Kimi K3", 9, 16, false), Shape(At(source, "/profile Kimi K3 ")));
        Assert.Equal(("Kimi K3", 9, 16, false), Shape(At(source, "/profile Kimi K3\t")));
        Assert.Equal(("Kimi K3", 10, 17, true), Shape(source.Suggest("/profile\t\tKimi K3", 9)));

        // An exact value followed by whitespace is still offered, so the editor's Enter submits it.
        Assert.Equal(("off", 11, 14, false), Shape(At(source, "/reasoning off ")));
        Assert.Equal(("off", 11, 14, false), Shape(At(source, "/reasoning\toff\t")));
        Assert.Equal(("off", 12, 14, true), Shape(source.Suggest("/reasoning\t\tof", 11)));

        // An exact match comes first, ahead of a longer name listed before it, so the editor's Enter submits it.
        var prefixFirst = Create(settings: new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["ds-2"] = new(ModelId: "ds-2-model"),
            ["other"] = new(ModelId: "other-model"),
            ["ds"] = new(ModelId: "ds-model")
        }));
        Assert.Equal(("ds|ds-2", 9, 11, false), Shape(At(prefixFirst, "/profile ds ")));
        Assert.Equal(("ds|ds-2", 9, 11, true), Shape(At(prefixFirst, "/profile DS")));
        Assert.Equal(("ds-2|ds", 9, 10, true), Shape(At(prefixFirst, "/profile d")));
    }

    [Fact]
    public void ASlashWordListsSkillsAsSoonAsTheCatalogGetterReturnsThem()
    {
        // A background start's REPL gives the suggestions a getter over its catalog field: built-ins only while the
        // placeholder is in place, the skills too once the load adopts the discovered catalog, same instance.
        var catalog = SkillCatalog.Empty;
        var source = new ReplSuggestions(Project, new Settings(), () => catalog, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ => Task.FromResult(new List<string>()));
        source.BeginPrompt();
        Assert.Equal(ReplSuggestions.Commands.Select(c => c.Item), Items(At(source, "/")));
        Assert.Null(At(source, "/dep"));

        catalog = Skills("deploy");
        Assert.Equal(ReplSuggestions.Commands.Select(c => c.Item).Append("/deploy"), Items(At(source, "/")));
        Assert.Equal("About deploy", At(source, "/dep")!.Items.Single().Description);
    }

    [Fact]
    public void ProfileArgumentsComeInSettingsOrderWithTheModelIdOrWhatTheyNeed()
    {
        string variable = "CN_SUGGESTIONS_UNSET_" + Guid.NewGuid().ToString("N");
        var settings = new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["zeta"] = new(ModelId: "zeta-model"),
            ["GLM-5.3"] = new(ModelId: "glm", Provider: new("https://example.com", "${" + variable + "}")),
            ["Kimi K3"] = new(ModelId: "kimi-model"),
            ["chat"] = new(ModelId: "gpt", Provider: new("https://example.com", Auth: "chatgpt"))
        });
        int checks = 0;
        var source = Create(settings: settings, hasSignIn: p => { checks++; return p.ModelId != "gpt"; });

        var list = At(source, "/profile ");
        Assert.Equal((9, 9, true), (list!.Start, list.End, list.AppendSpace));
        Assert.Equal(
            [("zeta", "zeta-model"), ("GLM-5.3", "needs " + variable), ("Kimi K3", "kimi-model"), ("chat", "needs codeninja login chatgpt")],
            list.Items.Select(i => (i.Item, i.Description)));

        // The argument is the trimmed rest of the line, so a name with a space keeps matching, and trailing whitespace
        // is not part of it.
        Assert.Equal(["Kimi K3"], Items(At(source, "/PROFILE   kimi ")));
        var kimi = At(source, "/profile   kimi ");
        Assert.Equal((11, 15, false), (kimi!.Start, kimi.End, kimi.AppendSpace));
        var exact = At(source, "/profile Kimi K3 ");
        Assert.Equal(["Kimi K3"], Items(exact));
        Assert.Equal((9, 16, false), (exact!.Start, exact.End, exact.AppendSpace));
        Assert.Null(At(source, "/profilx "));

        // Computed once when the list opens, and again for the next prompt.
        int afterFirst = checks;
        At(source, "/profile z");
        Assert.Equal(afterFirst, checks);
        source.BeginPrompt();
        At(source, "/profile ");
        Assert.Equal(afterFirst * 2, checks);
    }

    [Fact]
    public void ReasoningArgumentsFilterByPrefix_ModeCommandsTakeNone()
    {
        var source = Create();
        Assert.Equal(["on", "off"], Items(At(source, "/reasoning ")));
        Assert.Equal(["off"], Items(At(source, "/reasoning of")));
        var exact = At(source, "/reasoning on ");
        Assert.Equal(["on"], Items(exact));
        Assert.Equal((11, 13, false), (exact!.Start, exact.End, exact.AppendSpace));
        Assert.Null(At(source, "/reasoning onx "));
        Assert.Null(At(source, "/ask "));
        Assert.Null(At(source, "/plan "));
        Assert.Null(At(source, "/edit "));
        Assert.Null(At(source, "/mode "));
        Assert.Null(At(source, "/diff "));
        Assert.Null(At(source, "hello "));
    }

    [Fact]
    public void TheCommandListHasTheThreeModeCommandsAndNoModeOrEditorRow()
    {
        var items = ReplSuggestions.Commands.Select(c => c.Item).ToArray();
        Assert.Equal(["/profile", "/ask", "/plan", "/edit", "/resume", "/diff", "/context", "/config", "/mcp",
            "/handoff", "/reasoning", "/help", "/exit"], items);
        Assert.Equal(["/edit"], Items(At(Create(), "/ed")));
        Assert.Equal("Switch to edit mode from the next prompt", At(Create(), "/edit")!.Items.Single().Description);
    }

    [Fact]
    public void ResumeArgumentsAreTheMostRecentSessionsExceptTheCurrentOneNewestFirst()
    {
        Directory.CreateDirectory(Sessions);
        var start = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);
        var ids = Enumerable.Range(0, 11).Select(_ => Guid.CreateVersion7().ToString()).ToArray();
        for (int i = 0; i < ids.Length; i++)
        {
            string path = SessionStore.PathFor(Sessions, ids[i]);
            File.WriteAllText(path, "{}\n");
            File.SetLastWriteTimeUtc(path, start.AddMinutes(i));
        }
        // Not sessions: a diagnostics log, a child file and a file that is not named by an id.
        File.WriteAllText(Path.Combine(Sessions, ids[10] + ".log.jsonl"), "");
        File.SetLastWriteTimeUtc(Path.Combine(Sessions, ids[10] + ".log.jsonl"), start.AddDays(1));
        File.WriteAllText(Path.Combine(Sessions, ids[10] + ".1.jsonl"), "");
        File.SetLastWriteTimeUtc(Path.Combine(Sessions, ids[10] + ".1.jsonl"), start.AddDays(1));
        File.WriteAllText(Path.Combine(Sessions, "notes.jsonl"), "");

        var source = Create(currentSession: ids[10]);
        var list = At(source, "/resume ");
        Assert.Equal(ids[2..10].Reverse(), Items(list));
        Assert.Equal(start.AddMinutes(9).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            list!.Items[0].Description);
        Assert.Equal([ids[9]], Items(At(source, "/resume " + ids[9][..^3].ToUpperInvariant())));

        Assert.Equal(SessionStore.PathFor(Sessions, ids[9]), SessionStore.FindLatest(Sessions, ids[10]));
        Assert.Equal(ids[10..].Concat(ids[..10].Reverse()).Take(3), SessionStore.ListRecent(Sessions, null, 3).Select(s => s.SessionId));
        Assert.Empty(SessionStore.ListRecent(Path.Combine(_root, "missing"), null, 8));
    }

    [Fact]
    public void ResumeWithNoSessionFolderShowsNoList()
    {
        Assert.Null(At(Create(), "/resume "));
    }

    [Fact]
    public async Task FilesMatchBySubstringOrderedBySegmentStartThenLengthThenOrdinal()
    {
        string[] relative =
        [
            "src/CodeNinja/Cli/Repl.cs",
            "src/CodeNinja/Cli/ReplSuggestions.cs",
            "tests/MyRepl.cs",
            "docs/repl.md",
            "src/B/repl.cs",
            "src/A/repl.cs",
            ".env",
            "keys/server.pem",
            "README.md"
        ];
        int listings = 0;
        var source = Create(files: _ =>
        {
            listings++;
            return Task.FromResult(relative.Select(r => Path.Combine(Project, r.Replace('/', Path.DirectorySeparatorChar))).ToList());
        });
        await source.FileListing;

        var list = At(source, "see @repl");
        Assert.Equal((4, 9, false), (list!.Start, list.End, list.AppendSpace));
        Assert.Equal(["docs/repl.md", "src/A/repl.cs", "src/B/repl.cs", "src/CodeNinja/Cli/Repl.cs",
            "src/CodeNinja/Cli/ReplSuggestions.cs", "tests/MyRepl.cs"], Items(list));
        Assert.All(list.Items, item => Assert.Equal("", item.Description));

        // Sensitive files are left out; an empty query lists everything else, shortest first.
        Assert.Equal(["README.md", "docs/repl.md", "src/A/repl.cs", "src/B/repl.cs", "tests/MyRepl.cs",
            "src/CodeNinja/Cli/Repl.cs", "src/CodeNinja/Cli/ReplSuggestions.cs"], Items(At(source, "@")));
        Assert.Null(At(source, "@.env"));
        Assert.Null(At(source, "@pem"));

        // A query with '/' that is not a substring matches path segments starting with its pieces, in order.
        Assert.Equal(["src/A/repl.cs", "src/B/repl.cs", "src/CodeNinja/Cli/Repl.cs", "src/CodeNinja/Cli/ReplSuggestions.cs"],
            Items(At(source, "@src/Repl")));
        Assert.Equal(["src/CodeNinja/Cli/Repl.cs", "src/CodeNinja/Cli/ReplSuggestions.cs"], Items(At(source, "@src/cli/r")));
        Assert.Equal(["src/A/repl.cs"], Items(At(source, "/review-guide look at @A/rep")));

        Assert.Equal(1, listings);
        source.BeginPrompt();
        await source.FileListing;
        At(source, "@x");
        Assert.Equal(2, listings);
    }

    [Fact]
    public async Task AFilePathWithASpaceIsQuotedAndALeadingDotSlashIsIgnored()
    {
        var source = Create(files: _ => Task.FromResult(new List<string>
        {
            Path.Combine(Project, "docs", "my notes.md"),
            Path.Combine(Project, "src", "A", "repl.cs")
        }));
        await source.FileListing;
        Assert.Equal(["\"docs/my notes.md\""], Items(At(source, "@notes")));
        Assert.Equal(["src/A/repl.cs"], Items(At(source, "@./src/A")));
        Assert.Equal(["src/A/repl.cs"], Items(At(source, "@./A/rep")));
    }

    [Fact]
    public async Task AFileListingThatTakesTooLongIsCancelledAt2Seconds_ShowsNoSuggestions_AndIsNotRetriedWithinThePrompt()
    {
        CancellationToken seen = default;
        int listings = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var source = Create(files: ct =>
        {
            listings++;
            seen = ct;
            return new TaskCompletionSource<List<string>>().Task;
        });

        // The key never waits for the listing.
        Assert.Null(At(source, "@"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"the key waited {watch.Elapsed}");

        await source.FileListing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(30));
        Assert.True(seen.IsCancellationRequested);

        // The listing is not retried within the prompt.
        Assert.Null(At(source, "@src"));
        Assert.Equal(1, listings);
    }

    [Fact]
    public async Task AnAtSignBeforeTheListingIsReady_ShowsNoFiles_WithoutWaiting_AndALaterKeyShowsThem()
    {
        var pending = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = Create(files: _ => pending.Task);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(At(source, "@"));
        Assert.Null(At(source, "@kep"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"the keys waited {watch.Elapsed}");

        pending.SetResult([Path.Combine(Project, "kept.txt")]);
        await source.FileListing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(["kept.txt"], Items(At(source, "@kept")));
    }

    [Fact]
    public async Task EachPromptStartsItsOwnListing_AndCancelsTheOneBefore()
    {
        var tokens = new System.Collections.Concurrent.ConcurrentQueue<CancellationToken>();
        using var calls = new SemaphoreSlim(0);
        var source = Create(files: ct =>
        {
            tokens.Enqueue(ct);
            calls.Release();
            return new TaskCompletionSource<List<string>>().Task;
        });
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(30)), "the first listing never started");
        var first = Assert.Single(tokens);
        Assert.False(first.IsCancellationRequested);

        source.BeginPrompt();

        Assert.True(first.IsCancellationRequested);
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(30)), "the second listing never started");
        Assert.Equal(2, tokens.Count);
        Assert.False(tokens.Last().IsCancellationRequested);
    }

    [Fact]
    public async Task TheListingNeverRunsOnThePromptThread()
    {
        int promptThread = Environment.CurrentManagedThreadId;
        int? listingThread = null;
        var source = Create(files: _ =>
        {
            listingThread = Environment.CurrentManagedThreadId;
            return Task.FromResult(new List<string>());
        });

        await source.FileListing;

        Assert.NotNull(listingThread);
        Assert.NotEqual(promptThread, listingThread);
    }

    [Fact]
    public async Task EndingTheSessionCancelsTheListing()
    {
        using var lifetime = new CancellationTokenSource();
        CancellationToken seen = default;
        var source = Create(files: ct =>
        {
            seen = ct;
            return new TaskCompletionSource<List<string>>().Task;
        }, lifetime: lifetime.Token);

        lifetime.Cancel();

        await source.FileListing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(seen.IsCancellationRequested);
        Assert.Null(At(source, "@"));
    }

    [Fact]
    public async Task AFileListingFailureShowsNoSuggestions()
    {
        var source = Create(files: _ => throw new InvalidOperationException("rg failed"));
        await source.FileListing;
        Assert.Null(At(source, "@"));
        var faulted = Create(files: _ => Task.FromException<List<string>>(new IOException("rg failed")));
        await faulted.FileListing;
        Assert.Null(At(faulted, "@src"));
    }

    [Fact]
    public async Task RealDiscoveryRespectsIgnoreFiles()
    {
        File.WriteAllText(Path.Combine(Project, ".ignore"), "ignored.txt\n");
        File.WriteAllText(Path.Combine(Project, "ignored.txt"), "");
        File.WriteAllText(Path.Combine(Project, "kept.txt"), "");
        File.WriteAllText(Path.Combine(Project, ".env"), "");
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project));
        source.BeginPrompt();
        await source.FileListing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([".ignore", "kept.txt"], Items(At(source, "@")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("src/")]
    [InlineData("b/c")]
    public async Task FileMatches_AreTheFirst200OfTheFullThreeKeyOrder(string query)
    {
        // A5: the bounded selection must equal sorting every match and taking the first 200.
        var random = new Random(7);
        var segments = new[] { "a", "ab", "b", "bc", "c", "src", "Src", "x y" };
        var relative = Enumerable.Range(0, 3000)
            .Select(_ => string.Join('/', Enumerable.Range(0, random.Next(1, 5)).Select(_ => segments[random.Next(segments.Length)]))
                         + "/f" + random.Next(1000).ToString(CultureInfo.InvariantCulture) + ".cs")
            .Distinct(StringComparer.Ordinal).ToList();
        var absolute = relative.Select(r => Path.Combine(Project, r.Replace('/', Path.DirectorySeparatorChar))).ToList();
        var source = Create(files: _ => Task.FromResult(absolute));
        await source.FileListing;

        var expected = relative
            .Select(path => (Path: path, Hit: ReferenceMatch(path, query)))
            .Where(m => m.Hit is not null)
            .OrderByDescending(m => m.Hit!.Value).ThenBy(m => m.Path.Length).ThenBy(m => m.Path, StringComparer.Ordinal)
            .Take(200)
            .Select(m => m.Path.Contains(' ') ? "\"" + m.Path + "\"" : m.Path)
            .ToArray();

        Assert.True(expected.Length > 0);
        Assert.Equal(expected, Items(At(source, "@" + query)));
    }

    /// <summary>The documented match rule, independently: a substring (segment start or not), else segment-start pieces.</summary>
    private static bool? ReferenceMatch(string path, string query)
    {
        var at = path.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            for (; at >= 0; at = query.Length == 0 || at + 1 > path.Length ? -1 : path.IndexOf(query, at + 1, StringComparison.OrdinalIgnoreCase))
                if (at == 0 || path[at - 1] == '/')
                    return true;

            return false;
        }

        var pieces = query.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length < 2) return null;
        var from = 0;
        foreach (var piece in pieces)
        {
            var found = path.IndexOf(piece, from, StringComparison.OrdinalIgnoreCase);
            while (found >= 0 && found != 0 && path[found - 1] != '/') found = path.IndexOf(piece, found + 1, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return null;
            from = found + piece.Length;
        }

        return true;
    }
}
