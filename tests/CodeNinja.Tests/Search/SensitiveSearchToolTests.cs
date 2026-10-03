using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Search;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Search;

/// <summary>
/// Story 9.2: <c>Search</c>, <c>Grep</c> and <c>Glob</c> (as <see cref="BuiltInTools"/> builds them) withhold every result
/// from a sensitive file and say how many they withheld; env templates and other gitignored files are still found.
/// </summary>
public sealed class SensitiveSearchToolTests : IDisposable
{
    private const string Notice1 = "[1 match in sensitive files withheld]";
    private const string Secret = "postgres://u:pw@h/db";

    private readonly string _root;

    /// <summary>The AC fixture: a git repo whose <c>.env</c> and <c>notes/</c> are gitignored.</summary>
    public SensitiveSearchToolTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cn-sensitive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("init");
        psi.ArgumentList.Add("-q");
        using (var git = Process.Start(psi)!) git.WaitForExit();
        Write(".gitignore", ".env\nnotes/\n");
        Write(".env", "DATABASE_URL=" + Secret + "\n");
        Write(".env.example", "DATABASE_URL=\n");
        Write("notes/local.md", "# Local notes\n\nsee DATABASE_URL\n");
    }

    /// <summary>The (prefix, suffix) of every name <see cref="RenameWithFfByte"/> made; .NET cannot delete them.</summary>
    private readonly List<(string Prefix, string Suffix)> _ffNames = [];

    public void Dispose()
    {
        foreach (var (prefix, suffix) in _ffNames) WithFfByte("rm -f -- \"$2$(printf '\\377')$3\"", "", prefix, suffix);
        Directory.Delete(_root, recursive: true);
    }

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

    private string Example => P(".env.example");
    private string Notes => P(Path.Combine("notes", "local.md"));

    [Fact]
    public async Task Search_WithholdsEnv_FindsTemplateAndIgnoredNotes()
    {
        string result = await Run("Search", ("query", "DATABASE_URL"));

        Assert.Equal(Lines(Notice1, Example + ":1:DATABASE_URL=", Notes + ":3:see DATABASE_URL"), result);
        Assert.DoesNotContain("postgres", result);
    }

    [Fact]
    public async Task Grep_EveryMode_WithholdsEnv_FindsTemplateAndIgnoredNotes()
    {
        Assert.Equal(Lines(Notice1, Example, Notes), await Run("Grep", ("pattern", "DATABASE_URL")));
        Assert.Equal(Lines(Notice1, Example, Notes),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "files_with_matches")));
        Assert.Equal(Lines(Notice1, Example + ":1", Notes + ":1"),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "count")));
        string content = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"));
        Assert.Equal(Lines(Notice1, Example + ":1:DATABASE_URL=", Notes + ":3:see DATABASE_URL"), content);
        Assert.DoesNotContain("postgres", content);
    }

    [Fact]
    public async Task Glob_WithholdsEnv_ListsTemplateAndIgnoredNotes()
    {
        Assert.Equal(Lines(Notice1, Example, P(".gitignore"), Notes), await Run("Glob", ("pattern", "**/*")));
        Assert.Equal(Lines(Notice1, Example), await Run("Glob", ("pattern", ".env*")));
    }

    [Fact]
    public async Task Grep_ContentWithContext_RebuildsV1Lines_AndKeepsSeparatorsOnlyBetweenKeptGroups()
    {
        Write("m/secrets.txt", "a\nDATABASE_URL=s3cr3t\nb\n");
        const string notice = "[2 matches in sensitive files withheld]";

        string numbered = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("-C", 1), ("-n", true));
        Assert.Equal(Lines(notice, Example + ":1:DATABASE_URL=", "--", Notes + "-2-", Notes + ":3:see DATABASE_URL"), numbered);

        string plain = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("-C", 1), ("-n", false));
        Assert.Equal(Lines(notice, Example + ":DATABASE_URL=", "--", Notes + "-", Notes + ":see DATABASE_URL"), plain);
        Assert.DoesNotContain("s3cr3t", plain);
        Assert.DoesNotContain("secrets.txt", plain);
    }

    [Fact]
    public async Task OnlySensitiveHits_GiveTheNoticeThenTheUsualEmptyResult()
    {
        foreach (string mode in new[] { "files_with_matches", "count", "content" })
            Assert.Equal(Lines(Notice1, "No matches found"), await Run("Grep", ("pattern", "postgres"), ("output_mode", mode)));
        Assert.Equal(Lines(Notice1, "No matches found"), await Run("Search", ("query", "postgres")));
        Assert.Equal(Lines(Notice1, "No files found"), await Run("Glob", ("pattern", ".env")));
    }

    [Fact]
    public async Task ExplicitSensitiveScope_IsWithheldToo()
    {
        foreach (string mode in new[] { "files_with_matches", "count", "content" })
        {
            Assert.Equal(Lines(Notice1, "No matches found"),
                await Run("Grep", ("pattern", "DATABASE_URL"), ("path", ".env"), ("output_mode", mode)));
            Assert.Equal(Lines(Notice1, "No matches found"),
                await Run("Grep", ("pattern", "DATABASE_URL"), ("path", P(".env")), ("output_mode", mode)));
        }

        Assert.Equal(Lines(Notice1, "No matches found"), await Run("Search", ("query", "DATABASE_URL"), ("path", ".env")));
        Assert.Equal(Lines(Notice1, "No matches found"), await Run("Search", ("query", "DATABASE_URL"), ("path", P(".env"))));
    }

    [Fact]
    public async Task HeadLimit_AppliesToKeptLinesOnly()
    {
        Assert.Equal(Lines(Notice1, Example + ":1:DATABASE_URL="),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("head_limit", 1)));
        Assert.Equal(Lines(Notice1, Example), await Run("Grep", ("pattern", "DATABASE_URL"), ("head_limit", 1)));
        Assert.Equal(Lines(Notice1, Example + ":1:DATABASE_URL="),
            await Run("Search", ("query", "DATABASE_URL"), ("head_limit", 1)));
    }

    [Fact]
    public async Task PerCallGlobAndType_AndListedFileBatches_AreFiltered()
    {
        Write("config/secrets.yml", "DATABASE_URL: zzz\n");

        // An exclusion glob does not stop the backend from searching a file it is given; the output is filtered.
        Assert.Equal(Lines(Notice1, "No matches found"), await Run("Grep", ("pattern", "DATABASE_URL"), ("glob", ".env")));
        Assert.Equal(Lines(Notice1, "No matches found"), await Run("Grep", ("pattern", "DATABASE_URL"), ("type", "yaml")));
        // With ignore files respected, glob candidates are listed and then searched explicitly in batches.
        Assert.Equal(Lines(Notice1, Example),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("glob", "**/*"), ("respectIgnore", true)));
        Assert.Equal(Lines(Notice1, Example + ":1:DATABASE_URL="),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("glob", "**/*"), ("respectIgnore", true), ("output_mode", "content")));
        Assert.Equal(Lines(Notice1, "No matches found"),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("glob", "*.yml"), ("type", "yaml"), ("respectIgnore", true)));
    }

    [Fact]
    public async Task RespectIgnoreTrue_SkipsGitignoredFilesAsBefore_SoNothingIsWithheld()
    {
        Assert.Equal(Example + ":1:DATABASE_URL=", await Run("Search", ("query", "DATABASE_URL"), ("respectIgnore", true)));
        Assert.Equal(Example, await Run("Grep", ("pattern", "DATABASE_URL"), ("respectIgnore", true)));
        Assert.Equal(Lines(Example, P(".gitignore")), await Run("Glob", ("pattern", "**/*"), ("respectIgnore", true)));

        var setting = new Settings(Search: new SearchSettings(RespectIgnore: true));
        Assert.Equal(Example, await Run("Grep", setting, ("pattern", "DATABASE_URL")));
        Assert.Equal(Lines(Notice1, Example, Notes), await Run("Grep", setting, ("pattern", "DATABASE_URL"), ("respectIgnore", false)));
    }

    [Fact]
    public async Task AddedPatterns_AreWithheldToo()
    {
        Write("creds.secret", "DATABASE_URL=zzz\n");
        var settings = new Settings(Search: new SearchSettings(SensitiveFiles: ["*.secret", "notes/*"]));
        const string notice = "[3 matches in sensitive files withheld]";

        Assert.Equal(Lines(notice, Example), await Run("Grep", settings, ("pattern", "DATABASE_URL")));
        Assert.Equal(Lines(notice, Example + ":1:DATABASE_URL="), await Run("Search", settings, ("query", "DATABASE_URL")));
        Assert.Equal(Lines(notice, Example, P(".gitignore")), await Run("Glob", settings, ("pattern", "**/*")));

        // An added pattern applies to an env template too.
        var template = new Settings(Search: new SearchSettings(SensitiveFiles: [".env.example"]));
        Assert.Equal(Lines("[2 matches in sensitive files withheld]", P("creds.secret"), Notes),
            await Run("Grep", template, ("pattern", "DATABASE_URL")));
    }

    [Fact]
    public async Task WithheldCount_CountsResults_PerMode()
    {
        Write(".env", "DATABASE_URL=" + Secret + "\nDATABASE_URL_RO=postgres://ro\n");

        Assert.StartsWith("[2 matches in sensitive files withheld]\n",
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content")));
        // Count mode withholds the file's count: two matching lines in one file.
        Assert.StartsWith("[2 matches in sensitive files withheld]\n",
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "count")));
        Assert.StartsWith(Notice1 + "\n", await Run("Grep", ("pattern", "DATABASE_URL")));
        Assert.StartsWith("[2 matches in sensitive files withheld]\n", await Run("Search", ("query", "DATABASE_URL")));
        // Context lines never count.
        Assert.StartsWith("[2 matches in sensitive files withheld]\n",
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("-C", 5)));
        // A multiline match spanning both lines prints, and counts, each matching line.
        Assert.Equal(Lines("[2 matches in sensitive files withheld]", "No matches found"),
            await Run("Grep", ("pattern", "h/db\\nDATABASE_URL_RO"), ("output_mode", "content"), ("multiline", true)));
    }

    [Fact]
    public async Task Search_CountsWithheldEntriesBeforeTheCap()
    {
        Write("big.key", string.Concat(Enumerable.Repeat("capTarget\n", 300)));
        Write("a.txt", "capTarget\n");

        Assert.Equal(Lines("[300 matches in sensitive files withheld]", P("a.txt") + ":1:capTarget"),
            await Run("Search", ("query", "capTarget")));
    }

    [Fact]
    public async Task Search_WithholdsSymbolHitsFromSensitiveFiles()
    {
        Write("secrets.py", "def connect_db():\n    pass\n");
        Write("db.py", "def connect_db():\n    pass\n");

        Assert.Equal(Lines(Notice1, P("db.py") + ":1:function connect_db"), await Run("Search", ("query", "^connect_db$")));
        // A text hit and a symbol hit on the same sensitive line are one entry, withheld once.
        Assert.Equal(Lines(Notice1, P("db.py") + ":1:def connect_db():"), await Run("Search", ("query", "connect_db")));
    }

    private sealed class NoneRelevantRanker : ISearchRanker
    {
        public Task<SearchRankingResult> RankAsync(string query, IReadOnlyList<SearchHit> candidates,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SearchRankingResult(FallbackSearchRanker.GrepOrder(candidates), NoRelevantHits: true));
    }

    [Fact]
    public async Task Search_WithheldLine_ComesBeforeTheNoRelevantHitsLine()
    {
        var tool = new SearchTool(_root, ranker: new NoneRelevantRanker()).Create();

        string result = (string)(await tool.InvokeAsync(Args(("query", "DATABASE_URL"))))!;

        Assert.StartsWith(Notice1 + "\nno relevant hits\n", result);
        Assert.Equal(Lines(Notice1, "no relevant hits", Example + ":1:DATABASE_URL=", Notes + ":3:see DATABASE_URL"), result);
    }

    [Fact]
    public async Task Grep_BinaryNoticeOfASensitiveFile_IsDroppedUncounted()
    {
        Write("bin.key", "DATABASE_URL\0x\n");

        Assert.Equal("No matches found",
            await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("path", "bin.key")));
    }

    [Fact]
    public async Task Grep_StoppedSearchingBinaryWarningOfASensitiveFile_IsDropped()
    {
        // A match on line 1 and a NUL far past the first block: in a directory walk the backend prints the match, then
        // "<path>: WARNING: stopped searching binary file after match (…)" with no NUL.
        Write("big.key", "DATABASE_URL=x\n" + new string('a', 200_000) + "\n\0tail\n");

        string result = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"));

        Assert.DoesNotContain("big.key", result);
        Assert.Equal(Lines("[2 matches in sensitive files withheld]", Example + ":1:DATABASE_URL=", Notes + ":3:see DATABASE_URL"),
            result);
    }

    [Fact]
    public async Task Search_JevRerank_NeverSeesWithheldHits()
    {
        Write("a.txt", "DATABASE_URL here\n");
        var client = RecordingJevClient.Answering(RecordingJevClient.Result(relevant: 0.9, choice: "h2", confidence: 0.9,
            new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.8, ["h3"] = 0.1 }));
        var ranker = new JevSearchRanker(new JevDecisions(client, new JevSettings(Enabled: true), null), _root);
        var tool = new SearchTool(_root, ranker: ranker).Create();

        string result = (string)(await tool.InvokeAsync(Args(("query", "DATABASE_URL"))))!;

        Assert.StartsWith(Notice1 + "\n", result);
        var (state, _) = Assert.Single(client.Requests);
        Assert.DoesNotContain(".env\"", state);
        Assert.DoesNotContain(".env:", state);
        Assert.DoesNotContain("postgres", state);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal([".env.example:1", "a.txt:1", "notes/local.md:3"],
            doc.RootElement.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("at").GetString()));
    }

    [Fact]
    public async Task ReadAndBash_StillReturnSensitiveContent()
    {
        Assert.Contains(Secret, await Run("Read", ("file_path", P(".env"))));
        Assert.Contains(Secret, await Run("Bash", ("command", "cat .env")));
    }

    [Fact]
    public void Descriptions_SayWhatIsLeftOut_WithoutNamingTheBackend()
    {
        const string sentence = "Sensitive files such as .env files and private keys are left out; the result says how many matches were withheld.";
        foreach (var tool in BuiltInTools.Create(_root, new Settings()).Cast<AIFunction>())
        {
            Assert.Equal(tool.Name is "Grep" or "Glob" or "Search", tool.Description.EndsWith(sentence, StringComparison.Ordinal));
            Assert.DoesNotContain("ripgrep", tool.Description, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static readonly string[] Modes = ["files_with_matches", "count", "content"];

    /// <summary>Grep in every mode, directly and through listed-file batches (<c>glob</c> with ignore files respected).</summary>
    private static IEnumerable<(string Mode, (string Key, object? Value)[] Args)> GrepCalls(string pattern, string path) =>
        Modes.SelectMany(mode => new[]
        {
            (mode, new (string, object?)[] { ("pattern", pattern), ("path", path), ("output_mode", mode) }),
            (mode, new (string, object?)[] { ("pattern", pattern), ("path", path), ("output_mode", mode), ("glob", "**/*"), ("respectIgnore", true) })
        });

    [Fact]
    public async Task LineBreakName_NotSensitive_IsShownWithItsRawName_AsV1ShowedIt()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("lb/new\nline.txt", "needle\n");
        Write("lb/z.txt", "needle\n");
        string name = P("lb/new\nline.txt");
        string z = P("lb/z.txt");
        var expected = new Dictionary<string, string>
        {
            ["files_with_matches"] = Lines(name, z),
            ["count"] = Lines(name + ":1", z + ":1"),
            ["content"] = Lines(name + ":1:needle", z + ":1:needle")
        };

        foreach (var (mode, args) in GrepCalls("needle", "lb"))
            Assert.Equal(expected[mode], await Run("Grep", args));

        // Glob: the same backend call without --null gives the same bytes.
        var glob = new GlobTool(_root, respectIgnoreDefault: false);
        foreach (bool respectIgnore in new[] { false, true })
        {
            var args = Args(("pattern", "**/*"), ("path", "lb"), ("respectIgnore", respectIgnore));
            var argv = glob.BuildArguments(args);
            Assert.True(argv.Remove("--null"));
            var v1 = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None);
            string actual = await glob.ExecuteAsync(args, CancellationToken.None);
            Assert.Equal(v1.StandardOutput.TrimEnd('\n', '\r'), actual);
            Assert.Equal(Lines(name, z), actual);
        }
    }

    [Fact]
    public async Task LineBreakInADirectoryName_SensitiveFileBelowIt_IsWithheldWhole()
    {
        if (OperatingSystem.IsWindows()) return;
        // Not gitignored, so the listed-file batches and the ignore-respecting Glob reach it too.
        Write("nl/dir\n/server.key", "DATABASE_URL=" + Secret + "\n");
        Write("nl/ok.txt", "DATABASE_URL=fine\n");
        string ok = P("nl/ok.txt");
        var expected = new Dictionary<string, string>
        {
            ["files_with_matches"] = Lines(Notice1, ok),
            ["count"] = Lines(Notice1, ok + ":1"),
            ["content"] = Lines(Notice1, ok + ":1:DATABASE_URL=fine")
        };

        foreach (var (mode, args) in GrepCalls("DATABASE_URL", "nl"))
        {
            string result = await Run("Grep", args);
            Assert.Equal(expected[mode], result);
            Assert.DoesNotContain(Secret, result);
        }

        foreach (bool respectIgnore in new[] { false, true })
            Assert.Equal(Lines(Notice1, ok), await Run("Glob", ("pattern", "**/*"), ("path", "nl"), ("respectIgnore", respectIgnore)));

        // The same for an .env below such a directory; it is gitignored, so only the walk reaches it.
        Write("nl-env/dir\n/.env", "DATABASE_URL=" + Secret + "\n");
        Write("nl-env/ok.txt", "DATABASE_URL=fine\n");
        string okEnv = P("nl-env/ok.txt");
        Assert.Equal(Lines(Notice1, okEnv), await Run("Grep", ("pattern", "DATABASE_URL"), ("path", "nl-env")));
        Assert.Equal(Lines(Notice1, okEnv + ":1"),
            await Run("Grep", ("pattern", "DATABASE_URL"), ("path", "nl-env"), ("output_mode", "count")));
        string content = await Run("Grep", ("pattern", "DATABASE_URL"), ("path", "nl-env"), ("output_mode", "content"));
        Assert.Equal(Lines(Notice1, okEnv + ":1:DATABASE_URL=fine"), content);
        Assert.DoesNotContain(Secret, content);
        Assert.Equal(Lines(Notice1, okEnv), await Run("Glob", ("pattern", "**/*"), ("path", "nl-env")));
    }

    [Fact]
    public async Task BinaryNotice_ForALineBreakName_IsReadWhole()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("bin/.env\nx.bin", "DATABASE_URL\0" + Secret + "\n");
        Write("bin/c\nd.bin", "DATABASE_URL\0x\n");
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        var sensitive = Args(("pattern", "DATABASE_URL"), ("output_mode", "content"), ("path", "bin/.env\nx.bin"));
        Assert.Equal("No matches found", await grep.ExecuteAsync(sensitive, CancellationToken.None));

        var plain = Args(("pattern", "DATABASE_URL"), ("output_mode", "content"), ("path", "bin/c\nd.bin"));
        string notice = await grep.ExecuteAsync(plain, CancellationToken.None);
        Assert.Equal(P("bin/c\nd.bin") + ": binary file matches (found \"\\0\" byte around offset 12)", notice);
        Assert.Equal(await V1Async(grep, plain, "content", null, null), notice);

        // A walk prints the sensitive file's match, then its NUL-less warning, then the next file's record.
        Write("bw/.env\nbig.bin", "DATABASE_URL=x\n" + new string('a', 200_000) + "\n\0tail\n");
        Write("bw/zz.txt", "DATABASE_URL=ok\n");
        string walk = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("path", "bw"));
        Assert.Equal(Lines(Notice1, P("bw/zz.txt") + ":1:DATABASE_URL=ok"), walk);
        Assert.DoesNotContain("big.bin", walk);
        Assert.DoesNotContain(".env", walk);
    }

    [Fact]
    public async Task DirectoryNamedLikeABinaryNotice_IsReadAsPartOfThePath()
    {
        if (OperatingSystem.IsWindows()) return;
        // "<root>/imit/x" does not exist, so the notice-shaped first line is the start of a longer path.
        const string directory = "x: binary file matches (found \"\\0\" byte around offset 1)\n";
        Write("imit/" + directory + "/.env", "hit " + Secret + "\n");
        Write("imit/" + directory + "/y.txt", "hit\n");

        string result = await Run("Grep", ("pattern", "hit"), ("output_mode", "content"), ("path", "imit"));

        Assert.Equal(Lines(Notice1, P("imit/" + directory + "/y.txt") + ":1:hit"), result);
        Assert.DoesNotContain(Secret, result);
    }

    [Fact]
    public async Task DirectoryNamedLikeABinaryNotice_WithADecoyFile_IsStillReadAsPartOfThePath()
    {
        if (OperatingSystem.IsWindows()) return;
        // "<root>/imit2/x" exists, but the longer path through the next NUL exists too, so it wins.
        const string directory = "x: binary file matches (found \"\\0\" byte around offset 1)\n";
        Write("imit2/x", "decoy\n");
        Write("imit2/" + directory + "/.env", "hit " + Secret + "\n");
        Write("imit2/" + directory + "/y.txt", "hit\n");

        string result = await Run("Grep", ("pattern", "hit"), ("output_mode", "content"), ("path", "imit2"));

        Assert.Equal(Lines(Notice1, P("imit2/" + directory + "/y.txt") + ":1:hit"), result);
        Assert.DoesNotContain(Secret, result);
    }

    /// <summary>
    /// Renames <paramref name="source"/> to <paramref name="prefix"/> + the byte 0xFF + <paramref name="suffix"/>, a
    /// name that is not UTF-8 (.NET cannot create one), so the backend's output decodes it with U+FFFD.
    /// </summary>
    private void RenameWithFfByte(string source, string prefix, string suffix = "")
    {
        _ffNames.Add((prefix, suffix));
        WithFfByte("mv -- \"$1\" \"$2$(printf '\\377')$3\"", source, prefix, suffix);
    }

    /// <summary>Runs <c>sh -c <paramref name="command"/></c> with $1 = <paramref name="source"/>, $2 and $3.</summary>
    private static void WithFfByte(string command, string source, string prefix, string suffix)
    {
        var psi = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-c", command, "sh", source, prefix, suffix })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task UnconfirmedNoticeShapedLine_WithholdsTheRecordThatEndsItsRun()
    {
        if (!OperatingSystem.IsLinux()) return;
        // The warning names "secret\uFFFD.key", which does not exist, so it reads as the start of a longer path that
        // does not exist either: the zz.txt record ending that run cannot be framed, so it is withheld.
        Write("nu/staging", "DATABASE_URL=x\n" + new string('a', 200_000) + "\n\0tail\n");
        RenameWithFfByte(P("nu/staging"), P("nu/secret"), ".key");
        Write("nu/zz.txt", "DATABASE_URL=ok\n");

        string result = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"), ("path", "nu"));

        Assert.Equal(Lines("[2 matches in sensitive files withheld]", "No matches found"), result);
        Assert.DoesNotContain(".key", result);
    }

    [Fact]
    public async Task RecordFramedAsANotFullyQualifiedPath_IsWithheldAndCounted()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string other = "mysql://u:pw@h/other";
        // The name's first line is a notice for the existing .env; its second line, a lone 0xFF, frames as "\uFFFD".
        Write("staging", "DATABASE_URL=" + other + "\n");
        RenameWithFfByte(P("staging"), P(".env: binary file matches (found \"\\0\" byte around offset 1)\n"));

        string result = await Run("Grep", ("pattern", "DATABASE_URL"), ("output_mode", "content"));

        Assert.Equal(Lines("[2 matches in sensitive files withheld]", Example + ":1:DATABASE_URL=", Notes + ":3:see DATABASE_URL"),
            result);
        Assert.DoesNotContain(other, result);
    }

    public static TheoryData<string, bool?, int?, int?, int?, bool> V1Cases()
    {
        var data = new TheoryData<string, bool?, int?, int?, int?, bool>();
        foreach (bool multiline in new[] { false, true })
        {
            foreach (bool? numbers in new bool?[] { null, true, false })
                foreach (var (a, b, c) in new (int?, int?, int?)[] { (null, null, null), (1, null, null), (null, 2, null), (null, null, 0), (null, null, 1), (2, 1, null) })
                    data.Add("content", numbers, a, b, c, multiline);
            // -n, -A, -B and -C apply to content mode only.
            data.Add("files_with_matches", null, null, null, null, multiline);
            data.Add("count", null, null, null, null, multiline);
        }

        return data;
    }

    /// <summary>With nothing withheld, Grep output is byte-identical to v1 (the same backend call without the new flags).</summary>
    [Theory]
    [MemberData(nameof(V1Cases))]
    public async Task Grep_NothingWithheld_IsByteIdenticalToV1(string mode, bool? numbers, int? after, int? before, int? context, bool multiline)
    {
        Write("v1/a.txt", "one\nneedle 1\ntwo\nthree\nfour\nneedle 2\nfive\n");
        Write("v1/b.txt", "needle b\r\nctx\r\n");
        Write("v1/c-d.txt", "x\nneedle:c\ny\n");
        Write("v1/sub/multi.txt", "needle start\nneedle end\n");
        Write("v1/data.bin", "needle\0binary\n");
        // A file name with a line break is shown with its raw name, as v1 showed it.
        if (!OperatingSystem.IsWindows()) Write("v1/new\nline.txt", "needle nl\nctx\n");
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        foreach (string? path in new[] { "v1", "v1/data.bin", "v1/a.txt" })
        {
            foreach (int? limit in new int?[] { null, 2 })
            {
                var args = Args(("pattern", multiline ? "needle( start\\nneedle)?" : "needle"), ("path", path),
                    ("output_mode", mode), ("-n", numbers), ("-A", after), ("-B", before), ("-C", context),
                    ("multiline", multiline), ("head_limit", limit));
                string actual = await grep.ExecuteAsync(args, CancellationToken.None);
                Assert.Equal(await V1Async(grep, args, mode, numbers, limit), actual);
                Assert.DoesNotContain("withheld", actual);
            }
        }
    }

    /// <summary>The v1 result: the v1 argv (no <c>--null</c>; <c>--line-number</c> only when -n is not false), v1 formatting.</summary>
    private async Task<string> V1Async(GrepTool grep, AIFunctionArguments args, string mode, bool? numbers, int? limit)
    {
        var argv = grep.BuildArguments(args);
        Assert.True(argv.Remove("--null"));
        if (mode == "content" && numbers == false) Assert.True(argv.Remove("--line-number"));

        var result = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None);
        string output = result.StandardOutput.TrimEnd('\n', '\r');
        if (output.Length == 0) return result.ExitCode >= 2 ? $"error: {result.FirstErrorLine}" : "No matches found";
        var lines = output.Split('\n');
        return limit is int n && lines.Length > n ? string.Join('\n', lines.Take(n)) : output;
    }
}
