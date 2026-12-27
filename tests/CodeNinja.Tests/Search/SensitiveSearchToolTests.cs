using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Search;
using CodeNinja.Tests.Cli;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Search;

/// <summary>
/// Story 9.2: <c>Search</c>, <c>Grep</c> and <c>Glob</c> (as <see cref="BuiltInTools"/> builds them) withhold every result
/// from a sensitive file and say how many they withheld; env templates and other gitignored files are still found.
/// </summary>
public sealed class SensitiveSearchToolTests : IDisposable
{
    private const string Secret = "postgres://u:pw@h/db";

    private readonly string _root;

    /// <summary>The AC fixture: a git repo whose <c>.env</c> and <c>notes/</c> are gitignored.</summary>
    public SensitiveSearchToolTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cn-sensitive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        TestGit.Run(_root, "init", "-q");
        Write(".gitignore", ".env\nnotes/\n");
        Write(".env", "DATABASE_URL=" + Secret + "\n");
        Write(".env.example", "DATABASE_URL=\n");
        Write("notes/local.md", "# Local notes\n\nsee DATABASE_URL\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relative, string content)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string P(string relative) => Path.Combine(_root, relative);

    private static AIFunctionArguments Args(params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return args;
    }

    private async Task<string> Run(string tool, Settings? settings, params (string Key, object? Value)[] args)
    {
        var function = BuiltInTools.Create(_root, settings ?? new Settings()).OfType<AIFunction>().Single(t => t.Name == tool);
        return (string)(await function.InvokeAsync(Args(args)))!;
    }

    private Task<string> Run(string tool, params (string Key, object? Value)[] args) => Run(tool, null, args);

    private static string Lines(params string[] lines) => string.Join('\n', lines);

    /// <summary>The first result line of a call that withheld <paramref name="count"/> matches.</summary>
    private static string Withheld(int count) => SensitiveFiles.WithheldNotice(count);

    private string Example => P(".env.example");
    private string Notes => P(Path.Combine("notes", "local.md"));

    [Theory]
    [InlineData("Grep", null)]
    [InlineData("Grep", "files_with_matches")]
    [InlineData("Grep", "count")]
    [InlineData("Grep", "content")]
    [InlineData("Glob", null)]
    [InlineData("Search", null)]
    public async Task EveryToolAndGrepMode_WithholdsEnv_FindsTemplateAndIgnoredNotes(string tool, string? mode)
    {
        string result = tool switch
        {
            "Glob" => await Run("Glob", ("pattern", "**/*")),
            "Search" => await Run("Search", ("query", "DATABASE_URL")),
            _ => await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", mode))
        };

        string[] kept = (tool, mode) switch
        {
            ("Glob", _) => [Example, P(".gitignore"), Notes],
            ("Grep", "count") => [Example + ":1", Notes + ":1"],
            ("Grep", "content") or ("Search", _) => [Example + ":1:DATABASE_URL=", Notes + ":3:see DATABASE_URL"],
            _ => [Example, Notes]
        };
        Assert.Equal(Lines([Withheld(1), .. kept]), result);
        Assert.DoesNotContain(Secret, result);
    }

    [Fact]
    public async Task Grep_ContentWithContext_RebuildsV1Lines_AndKeepsSeparatorsOnlyBetweenKeptGroups()
    {
        Write("m/secrets.txt", "a\nDATABASE_URL=s3cr3t\nb\n");

        string numbered = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("-C", 1), ("-n", true));
        Assert.Equal(Lines(Withheld(2), Example + ":1:DATABASE_URL=", "--", Notes + "-2-", Notes + ":3:see DATABASE_URL"), numbered);

        string plain = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("-C", 1), ("-n", false));
        Assert.Equal(Lines(Withheld(2), Example + ":DATABASE_URL=", "--", Notes + "-", Notes + ":see DATABASE_URL"), plain);
        Assert.DoesNotContain("s3cr3t", plain);
        Assert.DoesNotContain("secrets.txt", plain);
    }

    [Fact]
    public async Task Grep_ListedContentMatchesDirectContextGroupsAcrossBatchesAndHeadLimit()
    {
        for (var i = 0; i <= 500; i++) Write($"groups/{i:D3}.txt", "needle\n");

        Task<string> Content(bool listed, params (string Key, object? Value)[] options) => Run("Grep",
            [("pattern", "needle"), ("path", "groups"), ("output_mode", "content"), ("respectIgnore", true),
                ("glob", listed ? "*.txt" : null), .. options]);

        var direct = await Content(false, ("-C", 1));
        Assert.Equal(500, direct.Split('\n').Count(line => line == "--"));
        Assert.Equal(direct, await Content(true, ("-C", 1)));
        Assert.Equal(direct, await Content(true, ("-B", 1)));
        Assert.Equal(direct[..direct.LastIndexOf('\n')], await Content(true, ("-A", 1), ("head_limit", 1000)));
        Assert.Equal(direct.Replace("\n--\n", "\n"), await Content(true, ("-A", 0), ("-B", 0), ("-C", 1)));
    }

    [Fact]
    public async Task ExplicitSensitiveScope_IsWithheldToo()
    {
        foreach (string mode in new[] { "files_with_matches", "count", "content" })
        {
            Assert.Equal(Lines(Withheld(1), "No matches found"),
                await Run("Grep", ("pattern", "DATABASE_URL"), ("path", ".env"), ("output_mode", mode)));
            Assert.Equal(Lines(Withheld(1), "No matches found"),
                await Run("Grep", ("pattern", "DATABASE_URL"), ("path", P(".env")), ("output_mode", mode)));
        }

        Assert.Equal(Lines(Withheld(1), "No matches found"), await Run("Search", ("query", "DATABASE_URL"), ("path", ".env")));
        Assert.Equal(Lines(Withheld(1), "No matches found"), await Run("Search", ("query", "DATABASE_URL"), ("path", P(".env"))));
    }

    [Fact]
    public async Task AddedPatterns_AreWithheldToo()
    {
        Write("creds.secret", "DATABASE_URL=zzz\n");
        var settings = new Settings(Search: new SearchSettings(SensitiveFiles: ["*.secret", "notes/*"]));

        Assert.Equal(Lines(Withheld(3), Example), await Run("Grep", settings, ("pattern", "DATABASE_URL")));
        Assert.Equal(Lines(Withheld(3), Example + ":1:DATABASE_URL="), await Run("Search", settings, ("query", "DATABASE_URL")));
        Assert.Equal(Lines(Withheld(3), Example, P(".gitignore")), await Run("Glob", settings, ("pattern", "**/*")));

        // An added pattern applies to an env template too.
        var template = new Settings(Search: new SearchSettings(SensitiveFiles: [".env.example"]));
        Assert.Equal(Lines(Withheld(2), P("creds.secret"), Notes), await Run("Grep", template, ("pattern", "DATABASE_URL")));
    }

    [Fact]
    public async Task Search_WithholdsSymbolHitsFromSensitiveFiles()
    {
        Write("secrets.py", "def connect_db():\n    pass\n");
        Write("db.py", "def connect_db():\n    pass\n");

        Assert.Equal(Lines(Withheld(1), P("db.py") + ":1:function connect_db"), await Run("Search", ("query", "^connect_db$")));
        // A text hit and a symbol hit on the same sensitive line are one entry, withheld once.
        Assert.Equal(Lines(Withheld(1), P("db.py") + ":1:def connect_db():"), await Run("Search", ("query", "connect_db")));
    }

    [Fact]
    public async Task Search_JevRerank_NeverSeesWithheldHits()
    {
        Write("a.txt", "DATABASE_URL here\n");
        var client = RecordingDecisionEngine.Answering(RecordingDecisionEngine.Result(relevant: 0.9, choice: "h2", confidence: 0.9,
            new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.8, ["h3"] = 0.1 }));
        var ranker = new DecisionSearchRanker(new DecisionRunner(client, new JevSettings(Enabled: true), NullLogger<DecisionRunner>.Instance, TimeProvider.System), _root);
        var tool = new SearchTool(_root, ranker: ranker).Create();

        string result = (string)(await tool.InvokeAsync(Args(("query", "DATABASE_URL"))))!;

        Assert.StartsWith(Withheld(1) + "\n", result);
        var (state, _) = Assert.Single(client.Requests);
        Assert.DoesNotContain(".env\"", state);
        Assert.DoesNotContain(".env:", state);
        Assert.DoesNotContain("postgres", state);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal([".env.example:1", "a.txt:1", "notes/local.md:3"],
            doc.RootElement.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("at").GetString()));
    }

    /// <summary>Grep in every mode, directly and through listed-file batches (<c>glob</c> with ignore files respected).</summary>
    private static IEnumerable<(string Mode, (string Key, object? Value)[] Args)> GrepCalls(string pattern, string path) =>
        new[] { "files_with_matches", "count", "content" }.SelectMany(mode => new[]
        {
            (mode, new (string, object?)[] { ("pattern", pattern), ("path", path), ("output_mode", mode) }),
            (mode, new (string, object?)[] { ("pattern", pattern), ("path", path), ("output_mode", mode), ("glob", "**/*"), ("respectIgnore", true) })
        });

    [Session.PlatformFact(Session.Needs.Unix)] // Win32 forbids LF in a directory name.
    public async Task LineBreakInADirectoryName_SensitiveFileBelowIt_IsWithheldWhole()
    {
        // Not gitignored, so the listed-file batches and the ignore-respecting Glob reach it too.
        Write("nl/dir\n/server.key", "DATABASE_URL=" + Secret + "\n");
        Write("nl/ok.txt", "DATABASE_URL=fine\n");
        string ok = P("nl/ok.txt");
        var expected = new Dictionary<string, string>
        {
            ["files_with_matches"] = Lines(Withheld(1), ok),
            ["count"] = Lines(Withheld(1), ok + ":1"),
            ["content"] = Lines(Withheld(1), ok + ":1:DATABASE_URL=fine")
        };

        foreach (var (mode, args) in GrepCalls("DATABASE_URL", "nl"))
        {
            string result = await Run("Grep", args);
            Assert.Equal(expected[mode], result);
            Assert.DoesNotContain(Secret, result);
        }

        foreach (bool respectIgnore in new[] { false, true })
            Assert.Equal(Lines(Withheld(1), ok), await Run("Glob", ("pattern", "**/*"), ("path", "nl"), ("respectIgnore", respectIgnore)));

        // The same for an .env below such a directory; it is gitignored, so only the walk reaches it.
        Write("nl-env/dir\n/.env", "DATABASE_URL=" + Secret + "\n");
        Write("nl-env/ok.txt", "DATABASE_URL=fine\n");
        string okEnv = P("nl-env/ok.txt");
        Assert.Equal(Lines(Withheld(1), okEnv), await Run("Grep", ("pattern", "DATABASE_URL"), ("path", "nl-env")));
        Assert.Equal(Lines(Withheld(1), okEnv + ":1"),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("path", "nl-env"), ("output_mode", "count")));
        string content = await Run("Grep", ("pattern", "DATABASE_URL"), ("path", "nl-env"), ("output_mode", "content"));
        Assert.Equal(Lines(Withheld(1), okEnv + ":1:DATABASE_URL=fine"), content);
        Assert.DoesNotContain(Secret, content);
        Assert.Equal(Lines(Withheld(1), okEnv), await Run("Glob", ("pattern", "**/*"), ("path", "nl-env")));
    }
}
