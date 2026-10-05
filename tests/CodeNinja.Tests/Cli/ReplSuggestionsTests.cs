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

    private ReplSuggestions Create(SkillCatalog? skills = null, Settings? settings = null, Func<Profile, bool>? hasSignIn = null,
        string? currentSession = null, Func<CancellationToken, Task<List<string>>>? files = null, SensitiveFiles? sensitive = null)
    {
        var catalog = skills ?? SkillCatalog.Empty;
        var source = new ReplSuggestions(Project, settings ?? new Settings(), () => catalog, hasSignIn ?? (_ => true), Sessions,
            () => currentSession, sensitive ?? new SensitiveFiles(Project), files ?? (_ => Task.FromResult(new List<string>())));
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

        // The argument is the rest of the line, so a name with a space keeps matching; an exact name with a space after it is done.
        Assert.Equal(["Kimi K3"], Items(At(source, "/PROFILE   kimi ")));
        Assert.Equal((11, 16), (At(source, "/profile   kimi ")!.Start, At(source, "/profile   kimi ")!.End));
        Assert.Null(At(source, "/profile Kimi K3 "));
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
    public void ModeAndReasoningArgumentsFilterByPrefix()
    {
        var source = Create();
        Assert.Equal(["ask", "plan", "edit"], Items(At(source, "/mode ")));
        Assert.Equal(["plan"], Items(At(source, "/mode P")));
        Assert.Equal(["on", "off"], Items(At(source, "/reasoning ")));
        Assert.Equal(["off"], Items(At(source, "/reasoning of")));
        Assert.Null(At(source, "/mode ask "));
        Assert.Null(At(source, "/diff "));
        Assert.Null(At(source, "hello "));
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
    public void FilesMatchBySubstringOrderedBySegmentStartThenLengthThenOrdinal()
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
        At(source, "@x");
        Assert.Equal(2, listings);
    }

    [Fact]
    public void AFilePathWithASpaceIsQuotedAndALeadingDotSlashIsIgnored()
    {
        var source = Create(files: _ => Task.FromResult(new List<string>
        {
            Path.Combine(Project, "docs", "my notes.md"),
            Path.Combine(Project, "src", "A", "repl.cs")
        }));
        Assert.Equal(["\"docs/my notes.md\""], Items(At(source, "@notes")));
        Assert.Equal(["src/A/repl.cs"], Items(At(source, "@./src/A")));
        Assert.Equal(["src/A/repl.cs"], Items(At(source, "@./A/rep")));
    }

    [Fact]
    public void AFileListingThatTakesTooLongShowsNoSuggestions()
    {
        CancellationToken seen = default;
        var source = Create(files: ct =>
        {
            seen = ct;
            return new TaskCompletionSource<List<string>>().Task;
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(At(source, "@"));
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(30));
        Assert.True(seen.IsCancellationRequested);
        // The listing is not retried within the prompt.
        Assert.Null(At(source, "@src"));
    }

    [Fact]
    public void AFileListingFailureShowsNoSuggestions()
    {
        var source = Create(files: _ => throw new InvalidOperationException("rg failed"));
        Assert.Null(At(source, "@"));
        var faulted = Create(files: _ => Task.FromException<List<string>>(new IOException("rg failed")));
        Assert.Null(At(faulted, "@src"));
    }

    [Fact]
    public void RealDiscoveryRespectsIgnoreFiles()
    {
        File.WriteAllText(Path.Combine(Project, ".ignore"), "ignored.txt\n");
        File.WriteAllText(Path.Combine(Project, "ignored.txt"), "");
        File.WriteAllText(Path.Combine(Project, "kept.txt"), "");
        File.WriteAllText(Path.Combine(Project, ".env"), "");
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project));
        source.BeginPrompt();
        Assert.Equal([".ignore", "kept.txt"], Items(At(source, "@")));
    }
}
