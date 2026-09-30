using System.Diagnostics;
using CodeNinja.Config;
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

        Assert.Equal([.. PinnedPrefix, "--no-ignore", "--files", "--glob", "*.txt", "--glob", "!.git/", "--", _root], glob.BuildArguments(args));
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

        string grepResult = (string)(await grep.InvokeAsync(new AIFunctionArguments { ["pattern"] = "needle" }))!;
        string globResult = (string)(await glob.InvokeAsync(new AIFunctionArguments { ["pattern"] = "*.txt" }))!;

        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), grepResult);
        Assert.Equal(string.Join('\n', P("a.txt"), P("b.txt")), globResult);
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

        Assert.Equal(["Bash", "Read", "Grep", "Glob", "Symbols", "Write", "Edit"], tools.Select(t => t.Name));
        foreach (var tool in tools.Cast<AIFunction>())
        {
            string expectedAccess = tool.Name switch { "Write" or "Edit" => "write", "Bash" => "exec", _ => "read" };
            Assert.Equal(expectedAccess, tool.AdditionalProperties["cn.access"]);
            Assert.DoesNotContain("ripgrep", tool.Description, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("rg ", tool.Description);
            Assert.DoesNotContain("ripgrep", tool.JsonSchema.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
