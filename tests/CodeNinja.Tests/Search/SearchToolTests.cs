using System.Diagnostics;
using CodeNinja.Config;
using CodeNinja.Search;
using CodeNinja.Tests.Cli;
using CodeNinja.Tests.Tools;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Search;

/// <summary>
/// <c>Grep</c>, <c>Glob</c> and <c>Search</c> through their <see cref="AIFunction"/>s: ignore-file handling (setting and
/// per-call), Grep's modes and listed-file batches, Search's text and symbol union, scopes, links, binary files, long
/// lines, the 255-entry cap and the ranker hand-off, and a backend killed on cancellation.
/// </summary>
public sealed class SearchToolTests : IDisposable
{
    private readonly string _root;

    public SearchToolTests()
    {
        // Use the physical Git root, as ProjectRootResolver does: rg anchors globs to its physical cwd.
        var root = Path.Combine(Path.GetTempPath(), "cn-search-" + Guid.NewGuid().ToString("N"));
        _root = ProjectTrust.Canonical(Directory.CreateDirectory(root).FullName);
        TestGit.Run(_root, "init", "-q");
        Write(".gitignore", "ignored.txt\n");
        Write("b.txt", "needle in b\n");
        Write("a.txt", "needle in a\nsecond line\n");
        Write("ignored.txt", "needle in ignored\n");
        Write("sub/c.cs", "class Needle {}\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relative, string content)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string P(string relative) => Path.GetFullPath(relative, _root);

    private static AIFunctionArguments Args(params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return args;
    }

    private static async Task<string> InvokeAsync(AIFunction tool, params (string Key, object? Value)[] pairs) =>
        (string)(await tool.InvokeAsync(Args(pairs)))!;

    private AIFunction Grep(bool respectIgnore = false) => new GrepTool(_root, respectIgnore).Create();

    private Task<string> SearchAsync(string query, string? path = null, bool? respectIgnore = null) =>
        InvokeAsync(new SearchTool(_root).Create(), ("query", query), ("path", path), ("respectIgnore", respectIgnore));

    public static TheoryData<string, bool, bool?> IgnoreCases()
    {
        var data = new TheoryData<string, bool, bool?>();
        foreach (string tool in new[] { GrepTool.Name, GlobTool.Name, SearchTool.Name })
            foreach (bool setting in new[] { false, true })
                foreach (bool? perCall in new bool?[] { null, false, true })
                    data.Add(tool, setting, perCall);
        return data;
    }

    [Theory]
    [MemberData(nameof(IgnoreCases))]
    public async Task PerCallRespectIgnore_OverridesTheSetting(string tool, bool setting, bool? perCall)
    {
        var (function, key, pattern) = tool switch
        {
            GrepTool.Name => (Grep(setting), "pattern", "needle"),
            GlobTool.Name => (new GlobTool(_root, setting).Create(), "pattern", "*.txt"),
            _ => (new SearchTool(_root, setting).Create(), "query", "needle")
        };

        string result = await InvokeAsync(function, (key, pattern), ("respectIgnore", perCall));

        Assert.Contains(P("a.txt"), result);
        Assert.Equal(!(perCall ?? setting), result.Contains(P("ignored.txt")));
    }

    [Fact]
    public async Task Grep_CountAndContentModes_CaseInsensitive_AndHeadLimit()
    {
        Assert.Equal($"{P("a.txt")}:1", await InvokeAsync(Grep(), ("pattern", "needle"), ("output_mode", "count"), ("path", "a.txt")));
        Assert.Equal($"{P("sub/c.cs")}:1:class Needle {{}}",
            await InvokeAsync(Grep(), ("pattern", "NEEDLE"), ("output_mode", "content"), ("-i", true), ("glob", "*.cs")));
        Assert.Equal(P("a.txt"), await InvokeAsync(Grep(), ("pattern", "needle"), ("head_limit", 1)));
    }

    [Fact]
    public async Task Grep_DashPattern_IsSearchedAsText_InAPathRelativeToTheRoot()
    {
        Write("top.txt", "-x at the top\n");
        Write("sub/dash.txt", "keep -x here\n");

        string result = await InvokeAsync(Grep(), ("pattern", "-x"), ("path", "sub"), ("output_mode", "content"));

        Assert.Equal(P("sub/dash.txt") + ":1:keep -x here", result);
    }

    [Fact]
    public async Task Grep_WithGlobAndRespectIgnore_MoreThanOneBatch_ReturnsAllHitsInPathOrder()
    {
        for (int i = 0; i < 600; i++)
        {
            Write($"many/f{i:D3}.txt", i is 3 or 550 ? "needle\n" : "hay\n");
        }
        Write("many/.gitignore", "f551.txt\n");
        Write("many/f551.txt", "needle\n"); // re-written, still ignored

        string result = await InvokeAsync(Grep(respectIgnore: true), ("pattern", "needle"), ("glob", "many/*.txt"));

        Assert.Equal(string.Join('\n', P("many/f003.txt"), P("many/f550.txt")), result);
    }

    [Fact]
    public async Task Grep_LongQuotedPaths_SplitBefore500_KeepOrderAndWithholdAcrossBatches()
    {
        // Even without the temp directory, 300 quoted paths exceed CreateProcessW's limit.
        var folder = "space " + new string('x', 100);
        string Relative(int i) => $"{folder}/f{i:D3}.cs";
        const string pattern = "say \"hello\"";
        for (int i = 0; i < 300; i++) Write(Relative(i), pattern + "\n");
        Write($"{folder}/.gitignore", "f005.cs\n");
        Write($"{folder}/a.txt", pattern + "\n");
        Write($"{folder}/secrets.cs", pattern + " withheld\n");

        string result = await InvokeAsync(Grep(respectIgnore: true), ("pattern", pattern), ("glob", folder + "/*"),
            ("type", "cs"), ("output_mode", "content"), ("head_limit", 298));

        var expected = Enumerable.Range(0, 300).Where(i => i != 5).Take(298)
            .Select(i => $"{P(Relative(i))}:1:{pattern}").Prepend(SensitiveFiles.WithheldNotice(1));
        Assert.Equal(expected, result.Split('\n'));
    }

    [Session.PlatformFact(Session.Needs.Unix)] // Requires a POSIX FIFO.
    public async Task RunAsync_CanceledWhileBackendBlocks_KillsItPromptly()
    {
        string fifo = await TestFifo.CreateAsync(P("pipe"));
        var argv = RipgrepRunner.BuildBaseArguments(false);
        argv.AddRange(["-e", "x", "--", fifo]);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RipgrepRunner.RunAsync(argv, _root, cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {sw.Elapsed}");
    }

    [Fact]
    public async Task BuiltInTools_SearchRespectIgnoreSetting_ReachesTools()
    {
        var tools = BuiltInTools.Create(_root, new Settings(Search: new SearchSettings(RespectIgnore: true))).OfType<AIFunction>().ToList();

        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")),
            await InvokeAsync(tools.Single(t => t.Name == GrepTool.Name), ("pattern", "needle")));
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")),
            await InvokeAsync(tools.Single(t => t.Name == GlobTool.Name), ("pattern", "*.txt")));
        Assert.Equal(string.Join('\n', P("a.txt") + ":1:needle in a", P("b.txt") + ":1:needle in b"),
            await InvokeAsync(tools.Single(t => t.Name == SearchTool.Name), ("query", "needle")));
    }

    [Fact]
    public async Task Search_MixedUnion_SortsBeforeCappingAt255_AlsoAcrossFiles()
    {
        Write("00-first.cs", "class Target {}\n");
        Write("zz-later.txt", string.Concat(Enumerable.Repeat("Target\n", 255)));
        string[] lines = (await SearchAsync("^Target$")).Split('\n');
        Assert.Equal(255, lines.Length);
        Assert.Equal(P("00-first.cs") + ":1:class Target", lines[0]);
        Assert.Equal(P("zz-later.txt") + ":254:Target", lines[^1]);

        for (int i = 0; i < 260; i++) Write($"capped/file{i:D3}.txt", "capEntry\n");
        string[] capped = (await SearchAsync("capEntry")).Split('\n');
        Assert.Equal(255, capped.Length);
        Assert.Equal(P("capped/file000.txt") + ":1:capEntry", capped[0]);
        Assert.Equal(P("capped/file254.txt") + ":1:capEntry", capped[^1]);
    }

    [Fact]
    public async Task Search_MultilineCppNamespaceDoesNotShiftSubsequentSymbolMatches()
    {
        Write("api.cpp", "namespace net::\nio {\nvoid Target() {}\n}\n");
        Assert.Equal(P("api.cpp") + ":3:function Target", await SearchAsync("^Target$"));
    }

    [Fact]
    public async Task Search_Utf8SymbolNames_MapToTheCorrectSourceLines()
    {
        Write("names.json", "{\n  \"Café\": 1,\n  \"skip\": 2,\n  \"東京😀\": 3\n}\n");

        Assert.Equal(string.Join('\n', P("names.json") + ":2:key Café", P("names.json") + ":4:key 東京😀"),
            await SearchAsync("^(Café|東京😀)$", "names.json"));
    }

    [Fact]
    public async Task Search_JsonRecords_PreserveUnicodeSeparatorsAndUnterminatedLines()
    {
        Write("records.txt", "recordTarget\u2028middle\u0085end\r\nrecordTarget two\r\r\nrecordTarget last");

        Assert.Equal(string.Join('\n', P("records.txt") + ":1:recordTarget\u2028middle\u0085end",
            P("records.txt") + ":2:recordTarget two\r", P("records.txt") + ":3:recordTarget last"), await SearchAsync("recordTarget"));
    }

    [Fact]
    public async Task Search_JsonByteRecords_DecodeAsUtf8WithReplacement()
    {
        File.WriteAllBytes(P("bytes.txt"), [.. "rawTarget "u8, 0xff, (byte)'\n']);

        Assert.Equal(P("bytes.txt") + ":1:rawTarget \uFFFD", await SearchAsync("rawTarget"));
    }

    [Fact]
    public async Task Search_CombinesTextAndSymbols_DeduplicatesAndKeepsTextContent()
    {
        Write("union.cs", "class Target {}\n// Target text\nclass LaterTarget {}\n");
        string result = await SearchAsync("Target");
        Assert.Equal(string.Join('\n', P("union.cs") + ":1:class Target {}",
            P("union.cs") + ":2:// Target text", P("union.cs") + ":3:class LaterTarget {}"), result);
    }

    [Fact]
    public async Task Search_SymbolExclusion_ForGitignoredCodeFiles_WhenRespectIgnoreDefaultIsFalse()
    {
        Write(".gitignore", "ignored.txt\nignored.cs\nignored/\n");
        Write("ignored.cs", "class SecretSymbol {}\n");
        Write("ignored/hidden.cs", "class HiddenTarget {}\n");
        Assert.Equal("No matches found", await SearchAsync("^SecretSymbol$"));
        Assert.Equal(P("ignored.cs") + ":1:class SecretSymbol {}", await SearchAsync("SecretSymbol"));
        Assert.Equal("No matches found", await SearchAsync("SecretSymbol", respectIgnore: true));

        // An explicitly requested ignored directory or file yields no symbols either, whatever the text setting.
        foreach (string scope in new[] { "ignored", "ignored/hidden.cs" })
            foreach (bool respectIgnore in new[] { false, true })
                Assert.Equal("No matches found", await SearchAsync("^HiddenTarget$", scope, respectIgnore));
    }

    [Theory]
    [InlineData("ScopeTarget", "class ScopeTarget {}")]
    [InlineData("^ScopeTarget$", "class ScopeTarget")]
    public async Task Search_PathScope_ExcludesSameQueryOutsideScope_ForTextAndSymbols(string query, string content)
    {
        Write("inside/match.cs", "class ScopeTarget {}\n");
        Write("outside/match.cs", "class ScopeTarget {}\n");
        Write("inside-extra/match.cs", "class ScopeTarget {}\n");
        Assert.Equal(P("inside/match.cs") + ":1:" + content, await SearchAsync(query, "inside"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_BinaryDetection_DiscardsAllTextHitsFromBinaryFile(bool respectIgnore)
    {
        Write("binary.bin", "binaryTarget\0data\nbinaryTarget clean line\n");
        Write("healthy.txt", "binaryTarget healthy\n");
        Assert.Equal(P("healthy.txt") + ":1:binaryTarget healthy",
            await SearchAsync("binaryTarget", respectIgnore: respectIgnore));
    }

    [Fact]
    public async Task Search_LongLine_IsTruncatedWithMarker_ShortLinesUnchanged()
    {
        const int cap = RipgrepRunner.MaxLineColumns;
        string longLine = "longTarget " + new string('x', 3000);
        // A surrogate pair straddling the cap is never split.
        string pairLine = "longTarget" + new string('y', cap - 11) + "\U0001F600" + new string('z', 1000);
        Write("long.txt", longLine + "\n");
        Write("pair.txt", pairLine + "\n");
        Write("short.txt", "longTarget short\n");

        string result = await SearchAsync("longTarget");

        Assert.Equal(string.Join('\n',
            P("long.txt") + ":1:" + longLine[..cap] + RipgrepRunner.OmittedLineMarker,
            P("pair.txt") + ":1:" + pairLine[..(cap - 1)] + RipgrepRunner.OmittedLineMarker,
            P("short.txt") + ":1:longTarget short"), result);
    }

    [Fact]
    public async Task Search_CustomRanker_ReceivesBoundedDeduplicatedShortlist_AndCanSignalRelevance()
    {
        Write("00-pure.cs", "class Target {}\n");
        Write("01-overlap.cs", "class\nTarget\n{}\n");
        Write("zz-later.txt", string.Concat(Enumerable.Repeat("Target\n", 260)));
        var ranker = new ReverseRanker();
        var tool = new SearchTool(_root, ranker: ranker).Create();
        string result = (string)(await tool.InvokeAsync(Args(("query", "^Target$"))))!;
        Assert.Equal("^Target$", ranker.Query);
        SearchHit[] expected = [new(P("00-pure.cs"), 1, "class Target"),
            new(P("01-overlap.cs"), 2, "Target"),
            .. Enumerable.Range(1, 253).Select(line => new SearchHit(P("zz-later.txt"), line, "Target"))];
        Assert.Equal(expected, ranker.Candidates);
        Assert.Equal("no relevant hits\n" + string.Join('\n', expected.Reverse().Select(hit => hit.ToString())), result);
    }

    [SymlinkFact]
    public async Task Search_ExplicitAlias_DoesNotFollowNonrequestedNestedLinks()
    {
        Write("real/healthy.cs", "class AliasTarget {}\n");
        Write("other/target.cs", "class NestedTarget {}\n");
        Directory.CreateSymbolicLink(P("real/nested-link"), P("other"));
        File.CreateSymbolicLink(P("real/nested-file.cs"), P("other/target.cs"));
        Directory.CreateSymbolicLink(P("alias"), P("real"));
        string healthy = P("alias/healthy.cs");
        Assert.Equal(healthy + ":1:class AliasTarget", await SearchAsync("^(AliasTarget|NestedTarget)$", "alias"));
        foreach (bool respectIgnore in new[] { false, true })
            Assert.Equal(healthy + ":1:class AliasTarget {}",
                await SearchAsync("AliasTarget|NestedTarget", "alias", respectIgnore));
        // An explicitly requested nested link is still eligible and keeps its alias identity.
        Assert.Equal(P("alias/nested-file.cs") + ":1:class NestedTarget",
            await SearchAsync("^NestedTarget$", "alias/nested-file.cs"));
    }

    private sealed class ReverseRanker : ISearchRanker
    {
        public string? Query { get; private set; }
        public IReadOnlyList<SearchHit>? Candidates { get; private set; }
        public Task<SearchRankingResult> RankAsync(string query, IReadOnlyList<SearchHit> candidates, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Query = query;
            Candidates = candidates;
            return Task.FromResult(new SearchRankingResult(candidates.Reverse().ToArray(), NoRelevantHits: true));
        }
    }
}
