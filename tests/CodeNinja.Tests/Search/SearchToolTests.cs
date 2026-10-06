using System.Diagnostics;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Search;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Search;

public sealed class SearchToolTests : IDisposable
{
    private static readonly string[] PinnedPrefix = ["--no-config", "--sort=path", "--hidden", "--glob", "!.git/"];

    private readonly string _root;

    public SearchToolTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cn-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        RunGit("init", "-q");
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

    private void RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    private string P(string relative) => Path.Combine(_root, relative);

    private static AIFunctionArguments Args(params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return args;
    }

    [Fact]
    public void BaseArguments_ArePinned_WithNoIgnoreOrNoIgnoreGlobal()
    {
        Assert.Equal([.. PinnedPrefix, "--no-ignore"], RipgrepRunner.BuildBaseArguments(respectIgnore: false));
        Assert.Equal([.. PinnedPrefix, "--no-ignore-global"], RipgrepRunner.BuildBaseArguments(respectIgnore: true));
    }

    [Fact]
    public async Task Grep_Defaults_FindsIgnoredFile_InPathOrder_WithAbsolutePaths()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);
        var args = Args(("pattern", "needle"));

        Assert.Equal([.. PinnedPrefix, "--no-ignore"], grep.BuildArguments(args).Take(6));
        string result = await grep.ExecuteAsync(args, CancellationToken.None);

        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt"), P("ignored.txt")), result);
    }

    [Fact]
    public async Task Grep_RespectIgnoreSetting_ExcludesIgnoredFile()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: true);
        var args = Args(("pattern", "needle"));

        Assert.Equal([.. PinnedPrefix, "--no-ignore-global"], grep.BuildArguments(args).Take(6));
        string result = await grep.ExecuteAsync(args, CancellationToken.None);

        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), result);
    }

    [Fact]
    public async Task Grep_PerCallRespectIgnore_OverridesSetting()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);
        string result = await grep.ExecuteAsync(Args(("pattern", "needle"), ("respectIgnore", true)), CancellationToken.None);
        Assert.DoesNotContain("ignored.txt", result);

        var grepRespecting = new GrepTool(_root, respectIgnoreDefault: true);
        string result2 = await grepRespecting.ExecuteAsync(Args(("pattern", "needle"), ("respectIgnore", false)), CancellationToken.None);
        Assert.Contains(P("ignored.txt"), result2);
    }

    [Fact]
    public async Task Grep_WithGlob_RespectIgnore_ExcludesIgnoredFile_DefaultIncludesIt()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        string included = await grep.ExecuteAsync(Args(("pattern", "needle"), ("glob", "*.txt")), CancellationToken.None);
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt"), P("ignored.txt")), included);

        string respected = await grep.ExecuteAsync(
            Args(("pattern", "needle"), ("glob", "*.txt"), ("respectIgnore", true), ("output_mode", "content")),
            CancellationToken.None);
        Assert.Equal(string.Join('\n', P("a.txt") + ":1:needle in a", P("b.txt") + ":1:needle in b"), respected);
    }

    [Fact]
    public async Task Grep_ContentMode_ShowsLineNumbersByDefault_AndCaseInsensitive()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        string result = await grep.ExecuteAsync(
            Args(("pattern", "NEEDLE"), ("output_mode", "content"), ("-i", true), ("glob", "*.cs")),
            CancellationToken.None);

        Assert.Equal($"{P("sub/c.cs")}:1:class Needle {{}}", result);
    }

    [Fact]
    public async Task Grep_CountMode_AndHeadLimit()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        string count = await grep.ExecuteAsync(Args(("pattern", "needle"), ("output_mode", "count"), ("path", "a.txt")), CancellationToken.None);
        Assert.Equal($"{P("a.txt")}:1", count);

        string limited = await grep.ExecuteAsync(Args(("pattern", "needle"), ("head_limit", 1)), CancellationToken.None);
        Assert.Equal(P("a.txt"), limited);
    }

    [Fact]
    public void Grep_PatternPassedWithE_PathAfterDoubleDash_RelativePathResolvedAgainstRoot()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        var argv = grep.BuildArguments(Args(("pattern", "-x"), ("path", "sub")));

        Assert.Equal(["-e", "-x", "--", P("sub")], argv.TakeLast(4));
    }

    [Fact]
    public async Task Grep_NoHits_ReturnsNoMatchesFound()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);
        string result = await grep.ExecuteAsync(Args(("pattern", "zzz_not_there")), CancellationToken.None);
        Assert.Equal("No matches found", result);
    }

    [Fact]
    public async Task Grep_BadRegex_ReturnsFirstStderrLine_WithoutBackendName()
    {
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        string result = await grep.ExecuteAsync(Args(("pattern", "(unclosed")), CancellationToken.None);

        Assert.StartsWith("error: ", result);
        Assert.DoesNotContain("rg:", result);
        Assert.DoesNotContain("\n", result);
    }

    [Fact]
    public async Task Glob_Defaults_FindsIgnoredFile_RespectIgnoreExcludesIt()
    {
        var glob = new GlobTool(_root, respectIgnoreDefault: false);
        var args = Args(("pattern", "*.txt"));

        Assert.Equal([.. PinnedPrefix, "--no-ignore", "--files", "--null", "--glob", "*.txt", "--glob", "!.git/", "--", _root], glob.BuildArguments(args));
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt"), P("ignored.txt")), await glob.ExecuteAsync(args, CancellationToken.None));

        string respecting = await glob.ExecuteAsync(Args(("pattern", "*.txt"), ("respectIgnore", true)), CancellationToken.None);
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), respecting);

        var globSetting = new GlobTool(_root, respectIgnoreDefault: true);
        Assert.Equal([.. PinnedPrefix, "--no-ignore-global"], globSetting.BuildArguments(args).Take(6));
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), await globSetting.ExecuteAsync(args, CancellationToken.None));
    }

    [Fact]
    public async Task Glob_IncludesHiddenFiles_ExcludesGitDirectory_AndHandlesNoHits()
    {
        Write(".hidden.txt", "x");
        var glob = new GlobTool(_root, respectIgnoreDefault: false);

        string all = await glob.ExecuteAsync(Args(("pattern", "*")), CancellationToken.None);
        Assert.Contains(P(".hidden.txt"), all);
        Assert.DoesNotContain("/.git/", all);

        Assert.Equal("No files found", await glob.ExecuteAsync(Args(("pattern", "*.zzz")), CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_Cancelled_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RipgrepRunner.RunAsync(RipgrepRunner.BuildBaseArguments(false), _root, cts.Token));
    }

    [Fact]
    public async Task Grep_WithGlobTypeAndRespectIgnore_AppliesTypeToCandidateListing()
    {
        Write("sub/d.txt", "needle in txt\n");
        var grep = new GrepTool(_root, respectIgnoreDefault: false);

        string result = await grep.ExecuteAsync(
            Args(("pattern", "needle"), ("-i", true), ("glob", "sub/*"), ("type", "cs"), ("respectIgnore", true)),
            CancellationToken.None);

        Assert.Equal(P("sub/c.cs"), result);
    }

    [Fact]
    public async Task BuiltInTools_SearchRespectIgnoreSetting_ReachesTools()
    {
        var tools = BuiltInTools.Create(_root, new Settings(Search: new SearchSettings(RespectIgnore: true)));
        var grep = tools.OfType<AIFunction>().Single(t => t.Name == "Grep");
        var glob = tools.OfType<AIFunction>().Single(t => t.Name == "Glob");
        var search = tools.OfType<AIFunction>().Single(t => t.Name == "Search");

        string grepResult = (string)(await grep.InvokeAsync(new AIFunctionArguments { ["pattern"] = "needle" }))!;
        string globResult = (string)(await glob.InvokeAsync(new AIFunctionArguments { ["pattern"] = "*.txt" }))!;

        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), grepResult);
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), globResult);
        Assert.Equal(string.Join('\n', P("a.txt") + ":1:needle in a", P("b.txt") + ":1:needle in b"),
            await search.InvokeAsync(Args(("query", "needle"))));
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

        var grep = new GrepTool(_root, respectIgnoreDefault: true);

        string result = await grep.ExecuteAsync(Args(("pattern", "needle"), ("glob", "many/*.txt")), CancellationToken.None);

        Assert.Equal(string.Join('\n', P("many/f003.txt"), P("many/f550.txt")), result);
    }

    [Fact]
    public async Task RunAsync_CancelledWhileBackendBlocks_KillsItPromptly()
    {
        string fifo = P("pipe");
        var mk = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { fifo } })!;
        mk.WaitForExit();
        Assert.Equal(0, mk.ExitCode);

        var argv = RipgrepRunner.BuildBaseArguments(false);
        argv.AddRange(["-e", "x", "--", fifo]);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RipgrepRunner.RunAsync(argv, _root, cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {sw.Elapsed}");
    }

    [Fact]
    public void BuiltInTools_NamesDescriptionsNeverMentionBackend_AndAreReadAccess()
    {
        var tools = BuiltInTools.Create(_root, new Settings());

        Assert.Equal(["Bash", "Read", "Grep", "Glob", "Search", "Symbols", "Write", "Edit", "Delete"], tools.Select(t => t.Name));
        foreach (var tool in tools.Cast<AIFunction>())
        {
            string expectedAccess = tool.Name switch { "Write" or "Edit" or "Delete" => "write", "Bash" => "exec", _ => "read" };
            Assert.Equal(expectedAccess, tool.AdditionalProperties["cn.access"]);
            Assert.DoesNotContain("ripgrep", tool.Description, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("rg ", tool.Description);
            Assert.DoesNotContain("ripgrep", tool.JsonSchema.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }
    private AIFunction Search(bool respectIgnore = false) => BuiltInTools.Create(_root,
        new Settings(Search: new SearchSettings(RespectIgnore: respectIgnore))).OfType<AIFunction>().Single(t => t.Name == "Search");

    private async Task<string> SearchAsync(string query, string? path = null, bool? respectIgnore = null, int? limit = null)
    {
        return (string)(await Search().InvokeAsync(Args(("query", query), ("path", path),
            ("respectIgnore", respectIgnore), ("head_limit", limit))))!;
    }

    [Fact]
    public async Task Search_DefaultIgnoreSetting_AndBothPerCallOverrides_ReachTextRetrieval()
    {
        Assert.Equal(string.Join('\n', P("a.txt") + ":1:needle in a", P("b.txt") + ":1:needle in b",
            P("ignored.txt") + ":1:needle in ignored"), await SearchAsync("needle"));
        Assert.DoesNotContain("ignored.txt", await SearchAsync("needle", respectIgnore: true));
        Assert.Contains(P("ignored.txt"), (string)(await Search(respectIgnore: true)
            .InvokeAsync(Args(("query", "needle"), ("respectIgnore", false))))!);
    }

    [Fact]
    public async Task Search_CapsAcrossFiles_InOrdinalPathOrder()
    {
        for (int i = 0; i < 260; i++) Write($"capped/file{i:D3}.txt", "capEntry\n");
        string[] lines = (await SearchAsync("capEntry")).Split('\n');
        Assert.Equal(255, lines.Length);
        Assert.Equal(P("capped/file000.txt") + ":1:capEntry", lines[0]);
        Assert.Equal(P("capped/file254.txt") + ":1:capEntry", lines[^1]);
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
    public async Task Search_PureSymbolMatch_WithLineAnchoredRegex_WhenTextDoesNotMatch()
    {
        Write("pure.cs", "class Target {}\n");
        Assert.Equal(P("pure.cs") + ":1:class Target", await SearchAsync("^Target$"));
    }

    [Theory]
    [InlineData("(?U)^Target$")]
    [InlineData("(?-u:^Target$)")]
    public async Task Search_BackendRegexOptions_AlsoMatchSymbolNames(string query)
    {
        Write("dialect.cs", "class Target {}\nclass target {}\n");
        Assert.Equal(P("dialect.cs") + ":1:class Target", await SearchAsync(query));
    }

    [Theory]
    [InlineData("colon:name.txt")]
    [InlineData("new\nline.txt")]
    public async Task Search_TextFilenameIdentity_PreservesActualPathLineAndContent(string filename)
    {
        if (OperatingSystem.IsWindows()) return;
        Write(filename, "hay\nuniqueTextOnly: remains\n");
        Assert.Equal(P(filename) + ":2:uniqueTextOnly: remains", await SearchAsync("uniqueTextOnly"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Search_ExplicitIgnoredScope_ExcludesSymbols(bool respectIgnore, bool directory)
    {
        Write(".gitignore", "ignored.txt\nignored/\n");
        Write("ignored/hidden.cs", "class HiddenTarget {}\n");
        Assert.Equal("No matches found", await SearchAsync("^HiddenTarget$",
            directory ? "ignored" : "ignored/hidden.cs", respectIgnore));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Search_OutsideRootExplicitIgnoredScope_ExcludesSymbols(bool respectIgnore, bool directory)
    {
        string outsideRoot = Path.Combine(Path.GetTempPath(), "cn-search-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(outsideRoot, "ignored"));
        try
        {
            using var init = Process.Start(new ProcessStartInfo("git")
                { WorkingDirectory = outsideRoot, ArgumentList = { "init", "-q" } })!;
            init.WaitForExit();
            File.WriteAllText(Path.Combine(outsideRoot, ".gitignore"), "ignored/\n");
            string file = Path.Combine(outsideRoot, "ignored", "hidden.cs");
            File.WriteAllText(file, "class HiddenTarget {}\n");
            Assert.Equal("No matches found", await SearchAsync("^HiddenTarget$",
                directory ? Path.GetDirectoryName(file) : file, respectIgnore));
        }
        finally { Directory.Delete(outsideRoot, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_ExternalNonignoredScope_ReturnsSymbols(bool directory)
    {
        string outside = Path.Combine(Path.GetTempPath(), "cn-search-positive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            string file = Path.Combine(outside, "target.cs");
            File.WriteAllText(file, "class ExternalTarget {}\n");
            Assert.Equal(file + ":1:class ExternalTarget",
                await SearchAsync("^ExternalTarget$", directory ? outside : file));
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_ExplicitIgnoredTextScope_RespectsPerCallSetting(bool directory)
    {
        Write(".gitignore", "ignored.txt\nignored/\n");
        Write("ignored/hidden.cs", "class HiddenTarget {}\n");
        string scope = directory ? "ignored" : "ignored/hidden.cs";
        Assert.Equal("No matches found", await SearchAsync("HiddenTarget", scope, respectIgnore: true));
        Assert.Equal(P("ignored/hidden.cs") + ":1:class HiddenTarget {}",
            await SearchAsync("HiddenTarget", scope, respectIgnore: false));
    }

    [Fact]
    public async Task Search_IgnoreFilteredText_AcrossBackendBatches_ReturnsAllEligibleHits()
    {
        for (int i = 0; i < 300; i++)
            Write($"batches/file{i:D3}.txt", i is 0 or 299 ? "batchTarget\n" : "hay\n");
        Write("batches/.gitignore", "ignored.txt\n");
        Write("batches/ignored.txt", "batchTarget\n");
        Assert.Equal(string.Join('\n', P("batches/file000.txt") + ":1:batchTarget",
            P("batches/file299.txt") + ":1:batchTarget"),
            await SearchAsync("batchTarget", "batches", respectIgnore: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_ExternalRgignoreAncestor_ExcludesIgnoredTextAndSymbols(bool directory)
    {
        string outside = Path.Combine(Path.GetTempPath(), "cn-search-rgignore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(outside, "excluded"));
        try
        {
            File.WriteAllText(Path.Combine(outside, ".rgignore"), "excluded/\n");
            string file = Path.Combine(outside, "excluded", "hidden.cs");
            File.WriteAllText(file, "class HiddenTarget {}\n");
            string scope = directory ? Path.GetDirectoryName(file)! : file;
            Assert.Equal("No matches found", await SearchAsync("^HiddenTarget$", scope));
            Assert.Equal("No matches found", await SearchAsync("HiddenTarget", scope, respectIgnore: true));
            Assert.Equal(file + ":1:class HiddenTarget {}",
                await SearchAsync("HiddenTarget", scope, respectIgnore: false));
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_ExplicitSymlinkScope_PreservesAliasPathAndIgnores(bool directory)
    {
        if (OperatingSystem.IsWindows()) return;
        Write("real/target.cs", "class AliasTarget {}\n");
        string alias = P(directory ? "alias" : "alias.cs");
        if (directory) Directory.CreateSymbolicLink(alias, P("real"));
        else File.CreateSymbolicLink(alias, P("real/target.cs"));
        string aliasFile = directory ? Path.Combine(alias, "target.cs") : alias;
        Assert.Equal(aliasFile + ":1:class AliasTarget", await SearchAsync("^AliasTarget$", alias));
        Assert.Equal(aliasFile + ":1:class AliasTarget",
            await SearchAsync("^AliasTarget$", aliasFile));
        Assert.Equal(aliasFile + ":1:class AliasTarget {}",
            await SearchAsync("AliasTarget", alias, respectIgnore: true));
        Write(".gitignore", "alias\nalias.cs\n");
        Assert.Equal("No matches found", await SearchAsync("^AliasTarget$", alias));
        Assert.Equal("No matches found", await SearchAsync("AliasTarget", alias, respectIgnore: true));
        Assert.Equal(aliasFile + ":1:class AliasTarget {}",
            await SearchAsync("AliasTarget", alias, respectIgnore: false));
    }

    [Theory]
    [InlineData("ReadableTarget", "class ReadableTarget {}")]
    [InlineData("^ReadableTarget$", "class ReadableTarget")]
    public async Task Search_UnrelatedUnreadableDirectory_PreservesScopedMatches(string query, string content)
    {
        if (OperatingSystem.IsWindows()) return;
        Write("readable.cs", "class ReadableTarget {}\n");
        Write("unreadable/other.cs", "class OtherTarget {}\n");
        string unreadable = P("unreadable");
        UnixFileMode mode = File.GetUnixFileMode(unreadable);
        try
        {
            File.SetUnixFileMode(unreadable, UnixFileMode.None);
            Assert.Equal(P("readable.cs") + ":1:" + content,
                await SearchAsync(query, "readable.cs", respectIgnore: true));
        }
        finally { File.SetUnixFileMode(unreadable, mode); }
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
    [InlineData("ScopeTarget", "class ScopeTarget {}")]
    [InlineData("^ScopeTarget$", "class ScopeTarget")]
    public async Task Search_FileScope_ExcludesSameQueryInOtherFiles(string query, string content)
    {
        Write("one.cs", "class ScopeTarget {}\n");
        Write("two.cs", "class ScopeTarget {}\n");
        Assert.Equal(P("one.cs") + ":1:" + content, await SearchAsync(query, "one.cs"));
    }

    [Fact]
    public async Task Search_MixedUnion_SortsBeforeCappingAt255()
    {
        Write("00-first.cs", "class Target {}\n");
        Write("zz-later.txt", string.Concat(Enumerable.Repeat("Target\n", 255)));
        string result = await SearchAsync("^Target$");
        string[] lines = result.Split('\n');
        Assert.Equal(255, lines.Length);
        Assert.Equal(P("00-first.cs") + ":1:class Target", lines[0]);
        Assert.Equal(P("zz-later.txt") + ":254:Target", lines[^1]);
        Assert.DoesNotContain(P("zz-later.txt") + ":255:Target", lines);
    }

    [Fact]
    public async Task Search_TextLimit_OrdersPathsAndNumericLines_AndHeadLimit()
    {
        Write("limit-a.txt", string.Concat(Enumerable.Repeat("bounded\n", 260)));
        Write("limit-b.txt", "bounded\n");
        string[] lines = (await SearchAsync("bounded")).Split('\n');
        Assert.Equal(255, lines.Length);
        Assert.Equal(P("limit-a.txt") + ":1:bounded", lines[0]);
        Assert.Equal(P("limit-a.txt") + ":255:bounded", lines[^1]);
        Assert.Equal(P("limit-a.txt") + ":1:bounded", await SearchAsync("bounded", limit: 1));
    }

    [Fact]
    public async Task Search_SymbolExclusion_ForGitignoredCodeFiles_WhenRespectIgnoreDefaultIsFalse()
    {
        Write(".gitignore", "ignored.txt\nignored.cs\n");
        Write("ignored.cs", "class SecretSymbol {}\n");
        Assert.Equal("No matches found", await SearchAsync("^SecretSymbol$"));
        Assert.Equal(P("ignored.cs") + ":1:class SecretSymbol {}", await SearchAsync("SecretSymbol"));
        Assert.Equal("No matches found", await SearchAsync("SecretSymbol", respectIgnore: true));
    }

    [Fact]
    public async Task Search_OneRecoverableFileReadFailure_RetainsHealthyDefinitions()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("00-healthy.cs", "class HealthyTarget {}\n");
        Write("zz-locked.cs", "class LockedTarget {}\n");
        using var locked = new FileStream(P("zz-locked.cs"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // The native text backend can read this file, while managed file reads honor the sharing lock.
        await Assert.ThrowsAsync<IOException>(() => File.ReadAllTextAsync(P("zz-locked.cs")));
        Assert.Equal(P("00-healthy.cs") + ":1:class HealthyTarget", await SearchAsync("^HealthyTarget$"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task Search_MissingOrBlankQuery_ReturnsClearError(string? query)
    {
        Assert.Equal("error: query must not be blank", await Search().InvokeAsync(Args(("query", query))));
    }

    [Fact]
    public async Task Search_NoMatches_AndBadRegex_HaveCleanOutput()
    {
        Assert.Equal("No matches found", await SearchAsync("unfindable"));
        string error = await SearchAsync("(");
        Assert.StartsWith("error: ", error);
        Assert.DoesNotContain("rg:", error);
        Assert.DoesNotContain('\n', error);
    }

    [Fact]
    public async Task Search_CancelledAtEntry_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Search().InvokeAsync(Args(("query", "needle")), cts.Token));
    }

    [Fact]
    public async Task Search_CancelledWhileRegisteredBackendBlocks_PropagatesPromptly()
    {
        if (OperatingSystem.IsWindows()) return;
        string fifo = P("search-pipe");
        using var mk = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { fifo } })!;
        mk.WaitForExit();
        Assert.Equal(0, mk.ExitCode);
        using var cts = new CancellationTokenSource();
        var invocation = Search().InvokeAsync(Args(("query", "x"), ("path", fifo)), cts.Token).AsTask();
        try
        {
            await Task.Delay(200);
            Assert.False(invocation.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            cts.Cancel();
            if (!invocation.IsCompleted)
            {
                // Opening both ends avoids blocking cleanup when cancellation fails to close the pipe.
                using var release = new FileStream(fifo, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                release.Write("x\n"u8);
                release.Flush();
            }
        }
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

    private async Task<(string Output, RecordingJevClient Client)> JevSearchAsync(RecordingJevClient client, int? limit = null)
    {
        var ranker = new JevSearchRanker(new JevDecisions(client, new JevSettings(Enabled: true), null), _root);
        var tool = new SearchTool(_root, ranker: ranker).Create();
        string output = (string)(await tool.InvokeAsync(Args(("query", "needle in"), ("head_limit", limit))))!;
        return (output, client);
    }

    // Grep order for "needle in": a.txt (h1), b.txt (h2), ignored.txt (h3).
    private string GrepLine(string file) => $"{P(file)}:1:needle in {Path.GetFileNameWithoutExtension(file)}";

    [Fact]
    public async Task Search_JevConfident_ShowsJevOrder_ThenAppliesHeadLimit()
    {
        var answer = RecordingJevClient.Result(relevant: 0.95, choice: "h3", confidence: 0.9,
            new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.3, ["h3"] = 0.6 });

        var (output, client) = await JevSearchAsync(RecordingJevClient.Answering(answer));
        Assert.Equal(string.Join('\n', GrepLine("ignored.txt"), GrepLine("b.txt"), GrepLine("a.txt")), output);
        var (state, _) = Assert.Single(client.Requests);
        Assert.Contains("\"at\":\"a.txt:1\"", state);

        var (limited, _) = await JevSearchAsync(RecordingJevClient.Answering(answer), limit: 1);
        Assert.Equal(GrepLine("ignored.txt"), limited);
    }

    [Fact]
    public async Task Search_JevSaysNoneRelevant_PrintsFlagFirst()
    {
        var (output, _) = await JevSearchAsync(RecordingJevClient.Answering(RecordingJevClient.Result(relevant: 0.05,
            choice: "h2", confidence: 0.4, new Dictionary<string, double> { ["h1"] = 0.2, ["h2"] = 0.5, ["h3"] = 0.3 })));

        Assert.Equal(string.Join('\n', "no relevant hits", GrepLine("b.txt"), GrepLine("ignored.txt"), GrepLine("a.txt")), output);
    }

    [Fact]
    public async Task Search_JevFails_KeepsGrepOrderWithoutFlag()
    {
        var (output, client) = await JevSearchAsync(RecordingJevClient.Throwing(new JevException("HTTP 500", 500)));

        Assert.Single(client.Requests);
        Assert.Equal(string.Join('\n', GrepLine("a.txt"), GrepLine("b.txt"), GrepLine("ignored.txt")), output);
    }

    [Fact]
    public void Search_Metadata_DescribesRegexCapAndSymbolIgnores()
    {
        var tool = Search();
        Assert.Equal("read", ToolFunction.ToolAccess(tool));
        Assert.Equal(["query"], tool.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["head_limit", "path", "query", "respectIgnore"],
            tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Contains("case-sensitive regular expression", tool.Description);
        Assert.Contains("255", tool.Description);
        Assert.Contains("symbol discovery always honors repository ignore rules", tool.Description);
        Assert.Contains("Escape", tool.JsonSchema.GetProperty("properties").GetProperty("query").GetProperty("description").GetString());
    }


    [Fact]
    public async Task Search_LongPaths_BatchesWithinQuotedCommandLineBudget()
    {
        var files = new List<string>();
        for (int i = 0; i < 200; i++)
        {
            string relative = $"long/file{i:D3}-" + new string('p', 150) + ".txt";
            Write(relative, i is 0 or 199 ? "budgetTarget\n" : "hay\n");
            files.Add(P(relative));
        }
        string query = new string('x', 1_200) + "|budgetTarget";
        Assert.True(files.Sum(file => file.Length + 3) > 32_767);
        Assert.Equal(string.Join('\n', files[0] + ":1:budgetTarget", files[^1] + ":1:budgetTarget"),
            await SearchAsync(query, "long", respectIgnore: true));
    }

    [Theory]
    [InlineData(false, "missing.cs")]
    [InlineData(true, "missing.cs")]
    [InlineData(false, "missing/directory")]
    [InlineData(true, "missing/directory")]
    public async Task Search_MissingExplicitScope_ReturnsCleanError(bool respectIgnore, string scope)
    {
        Assert.Equal("error: path does not exist: " + P(scope),
            await SearchAsync("needle", scope, respectIgnore));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_RequestedUnreadableDirectory_ReturnsCleanError(bool respectIgnore)
    {
        if (OperatingSystem.IsWindows()) return;
        Write("requested-unreadable/target.txt", "inaccessibleTarget\n");
        string directory = P("requested-unreadable");
        UnixFileMode mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
            var argv = RipgrepRunner.BuildBaseArguments(true);
            argv.AddRange(["--files", "--", _root]);
            var backend = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None);
            Assert.Equal(2, backend.ExitCode);
            Assert.Contains(directory, backend.StandardError);
            string error = await SearchAsync("inaccessibleTarget", directory, respectIgnore);
            Assert.StartsWith("error: ", error);
            Assert.Contains(directory, error);
            Assert.DoesNotContain("rg:", error);
            Assert.DoesNotContain('\n', error);
        }
        finally { File.SetUnixFileMode(directory, mode); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_InvalidRegex_WithEntirelyIgnoredScope_ReturnsCleanError(bool directory)
    {
        Write(".gitignore", "ignored/\n");
        Write("ignored/target.cs", "class HiddenTarget {}\n");
        string error = await SearchAsync("(", directory ? "ignored" : "ignored/target.cs", respectIgnore: true);
        Assert.StartsWith("error: ", error);
        Assert.DoesNotContain("rg:", error);
        Assert.DoesNotContain('\n', error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_ProjectBelowSymlinkAncestor_DoesNotFollowDescendantLinks(bool rootIsLink)
    {
        if (OperatingSystem.IsWindows()) return;
        string outside = Path.Combine(Path.GetTempPath(), "cn-search-ancestor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(outside, "real", "project"));
        try
        {
            string project = Path.Combine(outside, "real", "project");
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            File.WriteAllText(Path.Combine(project, "healthy.cs"), "class AncestorTarget {}\n");
            Directory.CreateDirectory(Path.Combine(outside, "nested"));
            File.WriteAllText(Path.Combine(outside, "nested", "target.cs"), "class NestedTarget {}\n");
            Directory.CreateSymbolicLink(Path.Combine(project, "nested-link"), Path.Combine(outside, "nested"));
            string alias = Path.Combine(outside, "alias");
            Directory.CreateSymbolicLink(alias, rootIsLink ? project : Path.Combine(outside, "real"));
            string aliasProject = rootIsLink ? alias : Path.Combine(alias, "project");
            var tool = new SearchTool(aliasProject).Create();
            string aliasFile = Path.Combine(aliasProject, "healthy.cs");
            Assert.Equal(aliasFile + ":1:class AncestorTarget", (string)(await tool.InvokeAsync(
                Args(("query", "^(AncestorTarget|NestedTarget)$"))))!);
            Assert.Equal(aliasFile + ":1:class AncestorTarget {}", (string)(await tool.InvokeAsync(
                Args(("query", "AncestorTarget|NestedTarget"), ("respectIgnore", true))))!);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public async Task Search_ExplicitAlias_DoesNotFollowNonrequestedNestedLinks()
    {
        if (OperatingSystem.IsWindows()) return;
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
        const string marker = " [... omitted end of long line]";
        string longLine = "longTarget " + new string('x', 3000);
        // A surrogate pair straddling the cap is never split.
        string pairLine = "longTarget" + new string('y', 489) + "\U0001F600" + new string('z', 1000);
        Write("long.txt", longLine + "\n");
        Write("pair.txt", pairLine + "\n");
        Write("short.txt", "longTarget short\n");

        string result = await SearchAsync("longTarget");

        Assert.Equal(string.Join('\n',
            P("long.txt") + ":1:" + longLine[..RipgrepRunner.MaxLineColumns] + marker,
            P("pair.txt") + ":1:" + pairLine[..499] + marker,
            P("short.txt") + ":1:longTarget short"), result);
        Assert.Equal(500, RipgrepRunner.MaxLineColumns);
    }

    [Fact]
    public async Task Grep_ContentMode_LongLine_IsShownAsPreview()
    {
        Write("long.txt", "longTarget " + new string('x', 3000) + "\n");
        var grep = new GrepTool(_root, respectIgnoreDefault: false);
        var args = Args(("pattern", "longTarget"), ("output_mode", "content"), ("path", "long.txt"));

        string[] argv = [.. grep.BuildArguments(args)];
        int index = Array.IndexOf(argv, "--max-columns");
        Assert.True(index >= 0);
        Assert.Equal("500", argv[index + 1]);
        Assert.Contains("--max-columns-preview", argv);
        Assert.DoesNotContain("--max-columns", grep.BuildArguments(Args(("pattern", "longTarget"))));
        Assert.DoesNotContain("--max-columns", grep.BuildArguments(Args(("pattern", "x"), ("output_mode", "count"))));

        string result = await grep.ExecuteAsync(args, CancellationToken.None);
        string prefix = P("long.txt") + ":1:";
        Assert.StartsWith(prefix + "longTarget x", result);
        Assert.EndsWith("[... omitted end of long line]", result);
        Assert.True(result.Length <= prefix.Length + 500 + " [... omitted end of long line]".Length, result);
    }

    [Fact]
    public async Task BuiltInSearchAndSymbols_ShareOneDefinitionCache()
    {
        var tools = BuiltInTools.Create(_root, new Settings()).OfType<AIFunction>().ToList();
        var search = tools.Single(t => t.Name == SearchTool.Name);
        var symbols = tools.Single(t => t.Name == SymbolsTool.Name);
        var settled = DateTime.UtcNow.AddHours(-1);
        Write("shared.py", "def OldName():\n    pass\n");
        File.SetLastWriteTimeUtc(P("shared.py"), settled);
        Assert.Equal(P("shared.py") + ":1: function OldName",
            (string)(await symbols.InvokeAsync(Args(("name", "OldName"))))!);

        // Same length and mtime: only a cache shared with Symbols can still report the old definition.
        Write("shared.py", "def NewName():\n    pass\n");
        File.SetLastWriteTimeUtc(P("shared.py"), settled);
        Assert.Equal(P("shared.py") + ":1:function OldName",
            (string)(await search.InvokeAsync(Args(("query", "^OldName$"))))!);
    }

    [Fact]
    public async Task Search_ParserFaultInOneFile_KeepsOtherTextAndSymbolHits()
    {
        var registry = new LanguageRegistry([.. LanguageRegistry.Default.Definitions,
            new LanguageDefinition("broken", "python", [".brk"], "missing-query.scm")]);
        Write("good.py", "def needle():\n    pass\nneedle\n");
        Write("bad.brk", "needle\n");
        var tool = new SearchTool(_root, symbolIndex: new SymbolIndex(registry)).Create();

        string result = (string)(await tool.InvokeAsync(Args(("query", "^needle$"))))!;

        Assert.Equal(string.Join('\n', P("bad.brk") + ":1:needle", P("good.py") + ":1:function needle",
            P("good.py") + ":3:needle"), result);
    }

    [Fact]
    public async Task RunAsync_LargeStdin_CancellationWhileChildBlocks_IsBounded()
    {
        if (OperatingSystem.IsWindows()) return;
        string fifo = P("stdin-blocked-pipe");
        using var mk = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { fifo } })!;
        mk.WaitForExit();
        Assert.Equal(0, mk.ExitCode);
        var argv = RipgrepRunner.BuildBaseArguments(false);
        argv.AddRange(["-e", "x", "--", fifo]);
        using var cts = new CancellationTokenSource();
        var invocation = RipgrepRunner.RunAsync(argv, _root, cts.Token, new string('x', 2_000_000));
        try
        {
            await Task.Delay(200);
            Assert.False(invocation.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            cts.Cancel();
            if (!invocation.IsCompleted)
            {
                using var release = new FileStream(fifo, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                release.Write("x\n"u8);
                release.Flush();
            }
        }
    }

    [Fact]
    public async Task RunAsync_InvalidRegex_WithLargeStdin_PreservesCleanBackendError()
    {
        var argv = RipgrepRunner.BuildBaseArguments(true);
        argv.AddRange(["--json", "-e", "(", "--", "-"]);
        var result = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None, new string('x', 2_000_000))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("regex", result.FirstErrorLine);
        Assert.DoesNotContain("rg:", result.FirstErrorLine);
        Assert.DoesNotContain('\n', result.FirstErrorLine);
    }

    [Fact]
    public async Task Search_DefaultTextTraversalError_PreservesHealthyOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("traversal/healthy.txt", "traversalTarget healthy\n");
        Write("traversal/unreadable/other.txt", "traversalTarget inaccessible\n");
        string directory = P("traversal/unreadable");
        UnixFileMode mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
            var argv = RipgrepRunner.BuildBaseArguments(false);
            argv.AddRange(["--json", "-e", "traversalTarget", "--", P("traversal")]);
            var backend = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None);
            Assert.Equal(2, backend.ExitCode);
            Assert.Contains(directory, backend.StandardError);
            Assert.Equal(P("traversal/healthy.txt") + ":1:traversalTarget healthy",
                await SearchAsync("traversalTarget", "traversal", respectIgnore: false));
        }
        finally { File.SetUnixFileMode(directory, mode); }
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
