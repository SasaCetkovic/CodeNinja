using CodeNinja.Cli;
using CodeNinja.Config;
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
    private ReplSuggestions Create(SkillCatalog? skills = null, Func<CancellationToken, Task<List<string>>>? files = null)
    {
        var catalog = skills ?? SkillCatalog.Empty;
        var source = new ReplSuggestions(Project, new Settings(), () => catalog, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), files ?? (_ => Task.FromResult(new List<string>())));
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
        string[] items = Items(all);
        Assert.Equal((0, 1, true), (all!.Start, all.End, all.AppendSpace));

        // The built-ins come first, then the skills by name; a skill named like a built-in is not offered, as the
        // built-in wins.
        Assert.Equal(["/deploy", "/review-guide"], items[^2..]);
        Assert.Contains("/help", items[..^2]);
        Assert.Contains("/exit", items[..^2]);
        Assert.Single(items, "/help");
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
    public void EffortSuggestions_FollowTheLiveProfile_MarkTheCurrentLevel_AndOfferReset()
    {
        var profile = new Profile("first", Effort: "high | Custom");
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ => Task.FromResult(new List<string>()), currentProfile: () => profile);
        source.BeginPrompt();

        Assert.Equal(["/effort"], Items(At(source, "/eff")));
        Assert.Equal(["high", "Custom", "default"], Items(At(source, "/effort ")));
        Assert.Equal("current", Assert.Single(At(source, "/effort H")!.Items).Description);
        Assert.Equal(["Custom"], Items(At(source, "/effort cu")));

        profile = ProfileResolver.ResolveProfile(new Settings(Effort: "max"), new Profile("second", Model: "m"));
        source.BeginPrompt();
        var levels = At(source, "/effort ");
        Assert.Equal(["low", "medium", "high", "xhigh", "max", "default"], Items(levels));
        Assert.Equal("max", Assert.Single(levels!.Items, item => item.Description == "current").Item);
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DiscoveryDeadlineDoesNotCancelFilteringButANewPromptStillCan(bool slowDiscovery, bool cancelPrompt)
    {
        var clock = new ManualTimeProvider();
        using var prompt = new CancellationTokenSource();
        var sensitive = new SensitiveFiles(Project);
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            sensitive, _ =>
            {
                if (slowDiscovery) clock.Advance(TimeSpan.FromSeconds(2));
                return Task.FromResult<List<string>>([Path.Combine(Project, ".env"), Path.Combine(Project, "found.txt")]);
            });

        var filtered = 0;
        var files = await source.ListFilesAsync(prompt.Token, clock, file =>
        {
            filtered++;
            clock.Advance(TimeSpan.FromSeconds(2));
            if (cancelPrompt) prompt.Cancel();
            return sensitive.IsSensitive(file);
        });

        Assert.Equal(slowDiscovery ? 0 : cancelPrompt ? 1 : 2, filtered);
        if (slowDiscovery || cancelPrompt) Assert.Null(files);
        else Assert.Equal(["found.txt"], files);
    }

    [Fact]
    public async Task ShutdownDrainsActiveAndSupersededListingsWithoutBlockingNewPrompts()
    {
        using var lifetime = new CancellationTokenSource();
        var first = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishNext = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), token =>
            {
                // The old worker still owns its process while it handles cancellation.
                var initial = Interlocked.Increment(ref calls) == 1;
                (initial ? first : next).SetResult(token);
                return (initial ? finishFirst : finishNext).Task;
            }, lifetime: lifetime.Token);
        var timeout = TimeSpan.FromSeconds(10);
        source.BeginPrompt();
        var firstToken = await first.Task.WaitAsync(timeout);
        source.BeginPrompt();
        var nextToken = await next.Task.WaitAsync(timeout);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.False(nextToken.IsCancellationRequested);
        Assert.Null(At(source, "@"));

        lifetime.Cancel();
        var drained = source.DrainListingsAsync();
        Assert.True(nextToken.IsCancellationRequested);
        Assert.False(drained.IsCompleted);
        finishNext.SetResult([Path.Combine(Project, "late.txt")]);
        await source.FileListing.WaitAsync(timeout);
        Assert.Null(At(source, "@"));
        Assert.False(drained.IsCompleted);
        finishFirst.SetResult([]);
        await drained.WaitAsync(timeout);
        source.BeginPrompt();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ShutdownDoesNotWaitIndefinitelyForAnUnresponsiveFileProbe()
    {
        using var lifetime = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ =>
            {
                started.SetResult();
                return release.Task;
            }, lifetime: lifetime.Token);
        var timeout = TimeSpan.FromSeconds(10);
        source.BeginPrompt();
        try
        {
            await started.Task.WaitAsync(timeout);
            lifetime.Cancel();
            await source.DrainListingsAsync().WaitAsync(timeout);
            Assert.False(source.FileListing.IsCompleted);
        }
        finally
        {
            release.SetResult([Path.Combine(Project, "late.txt")]);
            await source.FileListing.WaitAsync(timeout);
        }
        Assert.Null(At(source, "@"));
    }

    [Fact]
    public async Task DefaultFileDiscovery_SuggestsGitignoredFiles_WhileExcludingGitAndSensitiveFiles()
    {
        TestGit.Run(Project, "init", "-q");
        File.WriteAllText(Path.Combine(Project, ".gitignore"), "ignored/\n*.log\nAGENTS.md\n");
        File.WriteAllText(Path.Combine(Project, "README.md"), "readme\n");
        File.WriteAllText(Path.Combine(Project, "AGENTS.md"), "local instructions\n");
        File.WriteAllText(Path.Combine(Project, "debug.log"), "log\n");
        File.WriteAllText(Path.Combine(Project, ".env"), "SECRET=1\n");
        Directory.CreateDirectory(Path.Combine(Project, "ignored"));
        File.WriteAllText(Path.Combine(Project, "ignored", "notes.md"), "notes\n");
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.local.json"), "{}\n");

        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project));
        source.BeginPrompt();
        await source.FileListing.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["AGENTS.md"], Items(At(source, "@AGENTS")));
        Assert.Equal(["ignored/notes.md"], Items(At(source, "@notes")));
        Assert.Equal(["debug.log"], Items(At(source, "@debug")));
        Assert.Equal([".codeninja/settings.local.json"], Items(At(source, "@settings.local")));
        Assert.Equal(["README.md"], Items(At(source, "@README")));

        Assert.Null(At(source, "@.env"));
        Assert.Null(At(source, "@.git/"));
        Assert.DoesNotContain(Items(At(source, "@")), item => item.StartsWith(".git/", StringComparison.Ordinal));
    }
}
