using System.Text;
using CodeNinja.CodeIntel;
using CodeNinja.Config;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>
/// The repository map: directory-grouped file tree formatting, deterministic ordering, test/fixture collapsing
/// priority, partial expansion, omitted-directory footers, and strict token-budget adherence.
/// </summary>
public sealed class RepoMapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-map-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string relative) => Path.Combine(_root, relative);

    [Fact]
    public async Task GroupsFilesByDirectoryInOrdinalOrderAcrossAllFileTypesWithoutReadingDisk()
    {
        // Paths need not exist on disk and are not limited to tree-sitter languages.
        string[] files =
        [
            P("src/zeta/B.cs"),
            P("README.md"),
            P("src/alpha/data.json"),
            P("src/zeta/A.cs"),
            P("CodeNinja.slnx"),
            P("src/zeta/A.cs") // duplicate
        ];

        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, files, 4096);
        var reordered = await builder.BuildAsync(_root, files.Reverse(), 4096);

        Assert.Equal(map.Text, reordered.Text);
        Assert.Equal(map.Directories.Count, reordered.Directories.Count);
        Assert.Equal(
            "Repository files:\n" +
            "./: CodeNinja.slnx, README.md\n" +
            "src/alpha/: data.json\n" +
            "src/zeta/: A.cs, B.cs\n",
            map.Text);
        Assert.Equal(5, map.TotalFiles);
        Assert.Equal(3, map.TotalDirectories);
        Assert.Equal(0, map.OmittedDirectories);
        Assert.Equal(0, map.OmittedFiles);
        Assert.All(map.Directories, d => Assert.False(d.IsCollapsed));
    }

    [Fact]
    public async Task ZeroOrNegativeBudgetAndEmptyFilesReturnEmpty()
    {
        var builder = new RepoMapBuilder();
        Assert.Same(RepoMapSnapshot.Empty, await builder.BuildAsync(_root, [P("a.cs")], 0));
        Assert.Same(RepoMapSnapshot.Empty, await builder.BuildAsync(_root, [P("a.cs")], -10));
        Assert.Same(RepoMapSnapshot.Empty, await builder.BuildAsync(_root, [], 4096));
    }

    [Fact]
    public async Task UnicodeAndAllFormattingFitTheTokenBudgetAcrossEveryBudgetValue()
    {
        string[] files =
        [
            P("目录/é.py"),
            P("目录/α.cs"),
            P("src/app.cs"),
            P("src/util.cs")
        ];

        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, files, 10000);
        Assert.Contains("目录/: é.py, α.cs\n", full.Text);
        Assert.Contains("src/: app.cs, util.cs\n", full.Text);

        // Estimated from UTF-8 bytes, not chars: 目 and 录 count 3 bytes each and é/α count 2.
        var fullTokens = TokenEstimator.Estimate(full.Text);
        for (var budget = 0; budget <= fullTokens + 1; budget++)
        {
            var map = await builder.BuildAsync(_root, files, budget);
            Assert.InRange(TokenEstimator.Estimate(map.Text), 0, budget);
            if (map.Text.Length == 0)
            {
                Assert.Same(RepoMapSnapshot.Empty, map);
            }
            else
            {
                Assert.StartsWith("Repository files:\n", map.Text);
                Assert.True(map.Text.EndsWith('\n'));
                Assert.NotEmpty(map.Directories);
            }
        }

        Assert.Equal(full.Text, (await builder.BuildAsync(_root, files, fullTokens)).Text);
        var tighter = await builder.BuildAsync(_root, files, fullTokens - 1);
        Assert.NotEqual(full.Text, tighter.Text);
        Assert.InRange(TokenEstimator.Estimate(tighter.Text), 1, fullTokens - 1);
    }

    [Fact]
    public async Task TestDirectoriesCollapseBeforeProductionDirectoriesUnderTightBudget()
    {
        var files = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            files.Add(P($"src/Core/Service{i:D2}.cs"));
        }

        for (var i = 0; i < 25; i++)
        {
            files.Add(P($"tests/Core/Service{i:D2}Tests.cs"));
        }

        // Budget large enough to expand src/Core/ and keep tests/Core/ collapsed (or partially expanded),
        // but too small to expand all 25 test files.
        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, files, 10000);
        var fullTokens = TokenEstimator.Estimate(full.Text);
        var tightBudget = 55;
        Assert.True(tightBudget < fullTokens);

        var map = await builder.BuildAsync(_root, files, tightBudget);
        Assert.InRange(TokenEstimator.Estimate(map.Text), 1, tightBudget);
        Assert.Equal(0, map.OmittedDirectories);

        var prod = Assert.Single(map.Directories, d => d.RelativePath == "src/Core");
        var test = Assert.Single(map.Directories, d => d.RelativePath == "tests/Core");
        Assert.False(prod.IsCollapsed);
        Assert.Equal(6, prod.ListedFiles.Count);
        Assert.True(test.IsCollapsed);
        Assert.True(test.ListedFiles.Count < 25);
        Assert.Contains("src/Core/: Service00.cs, Service01.cs, Service02.cs, Service03.cs, Service04.cs, Service05.cs\n", map.Text);
    }

    [Fact]
    public async Task SingleLargeDirectoryPartiallyExpandsToUseAvailableBudget()
    {
        var files = Enumerable.Range(0, 30).Select(i => P($"gen/file_{i:D2}.py")).ToArray();
        var map = await new RepoMapBuilder().BuildAsync(_root, files, 35);

        Assert.InRange(TokenEstimator.Estimate(map.Text), 1, 35);
        var dir = Assert.Single(map.Directories);
        Assert.Equal("gen", dir.RelativePath);
        Assert.Equal(30, dir.TotalFileCount);
        Assert.True(dir.IsCollapsed);
        Assert.InRange(dir.ListedFiles.Count, 1, 29);
        Assert.Contains("… (+", map.Text);
        Assert.Contains(" more)\n", map.Text);
    }

    [Fact]
    public async Task MassiveDirectoryCountEmitsExplicitOmissionFooterAndPrefersShallowProductionDirs()
    {
        var files = new List<string>
        {
            P("README.md"),
            P("src/App.cs"),
            P("src/Mcp/Client.cs")
        };

        for (var i = 0; i < 40; i++)
        {
            files.Add(P($"tests/suite_{i:D2}/SpecA.cs"));
            files.Add(P($"tests/suite_{i:D2}/SpecB.cs"));
        }

        // Too small to list even collapsed lines for all 43 directories.
        var map = await new RepoMapBuilder().BuildAsync(_root, files, 60);

        Assert.InRange(TokenEstimator.Estimate(map.Text), 1, 60);
        Assert.True(map.OmittedDirectories > 0);
        Assert.True(map.OmittedFiles > 0);
        Assert.Contains("./: README.md\n", map.Text);
        Assert.Contains("src/: App.cs\n", map.Text);
        Assert.Contains("src/Mcp/: Client.cs\n", map.Text);
        Assert.Contains($"… (+{map.OmittedDirectories} ", map.Text);
        Assert.Contains($", {map.OmittedFiles} ", map.Text);
    }

    [Fact]
    public async Task ProductionDirectoriesWithTestLikeNamesStayPrimary()
    {
        var files = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            files.Add(P($"src/Contests/Item{i:D2}.cs"));
            files.Add(P($"src/testing/Helper{i:D2}.cs"));
        }

        for (var i = 0; i < 20; i++)
        {
            files.Add(P($"src/unit/Case{i:D2}Tests.cs"));
        }

        // Directory with all *Tests.cs files is secondary; Contests and testing are production.
        var map = await new RepoMapBuilder().BuildAsync(_root, files, 85);

        Assert.InRange(TokenEstimator.Estimate(map.Text), 1, 85);
        Assert.False(Assert.Single(map.Directories, d => d.RelativePath == "src/Contests").IsCollapsed);
        Assert.False(Assert.Single(map.Directories, d => d.RelativePath == "src/testing").IsCollapsed);
        Assert.True(Assert.Single(map.Directories, d => d.RelativePath == "src/unit").IsCollapsed);
    }

    [Fact]
    public async Task ControlCharactersInNamesAreEscapedOnOneLine()
    {
        // The builder formats paths without opening them, even on hosts that forbid tabs in filenames.
        var map = await new RepoMapBuilder().BuildAsync(_root, [P("dir/tab\tname.txt")], 1024);
        Assert.Contains("dir/: tab\\tname.txt\n", map.Text);
        Assert.Equal(2, map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task SensitiveFilesAreOmittedUsingDefaultAndCustomPatterns()
    {
        string[] files =
        [
            P(".env"),
            P(".env.example"),
            P("keys/id_rsa"),
            P("config/custom.secret"),
            P("src/App.cs")
        ];
        var sensitive = new SensitiveFiles(_root, ["*.secret"]);

        var map = await new RepoMapBuilder().BuildAsync(_root, files, 4096, sensitiveFiles: sensitive);

        Assert.Contains("./: .env.example\n", map.Text);
        Assert.Contains("src/: App.cs\n", map.Text);
        Assert.DoesNotContain(".env\n", map.Text);
        Assert.DoesNotContain("id_rsa", map.Text);
        Assert.DoesNotContain("custom.secret", map.Text);
        Assert.Equal(2, map.TotalFiles);
    }

    [Fact]
    public async Task ProductionPartialExpansionRunsBeforeTestFullExpansion()
    {
        // Finding 4 regression: 16 tokens (64 bytes); src should partially expand Aaa.cs before tests expands.
        string[] files =
        [
            P("src/Aaa.cs"),
            P("src/LongProductionNameA.cs"),
            P("src/LongProductionNameB.cs"),
            P("tests/A.cs"),
            P("tests/B.cs")
        ];

        var map = await new RepoMapBuilder().BuildAsync(_root, files, 16);

        Assert.InRange(TokenEstimator.Estimate(map.Text), 1, 16);
        Assert.Contains("src/: Aaa.cs, … (+2 more)\n", map.Text);
        Assert.Contains("tests/: (2 files)\n", map.Text);
        var src = Assert.Single(map.Directories, d => d.RelativePath == "src");
        var tests = Assert.Single(map.Directories, d => d.RelativePath == "tests");
        Assert.Equal(["Aaa.cs"], src.ListedFiles);
        Assert.Empty(tests.ListedFiles);
    }

    [Fact]
    public async Task ExpandedMultiFileGroupIsUsedAsMinimumWhenShorterThanCountSummary()
    {
        // Finding 5 regression: root files `a` and `b` fit in 27 bytes (7 tokens), while `./: (2 files)\n` needs 32 bytes.
        var map = await new RepoMapBuilder().BuildAsync(_root, [P("a"), P("b")], 7);

        Assert.Equal("Repository files:\n./: a, b\n", map.Text);
        Assert.Equal(27, Encoding.UTF8.GetByteCount(map.Text));
        Assert.Equal(7, TokenEstimator.Estimate(map.Text));
        var rootDir = Assert.Single(map.Directories);
        Assert.False(rootDir.IsCollapsed);
        Assert.Equal(["a", "b"], rootDir.ListedFiles);
    }

    [Fact]
    public async Task BackslashIsASeparatorOnWindowsAndALiteralOnUnix()
    {
        string[] files = [P(@"a\b.cs"), P("a/b.cs")];
        var map = await new RepoMapBuilder().BuildAsync(_root, files, 4096);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, map.TotalFiles);
            Assert.Equal(1, map.TotalDirectories);
            Assert.Equal("Repository files:\na/: b.cs\n", map.Text);
        }
        else
        {
            // Finding 7 regression: `a\b.cs` is a root file with a literal backslash, distinct from `a/b.cs`.
            Assert.Equal(2, map.TotalFiles);
            Assert.Equal(2, map.TotalDirectories);
            Assert.Equal("Repository files:\n./: a\\\\b.cs\na/: b.cs\n", map.Text);
        }
    }

    [Fact]
    public async Task PartialExpansionCountsUtf8Incrementally_HonorsCancellation_AndAvoidsQuadraticAllocations()
    {
        // Exact suffix byte formula matches UTF-8 encoding across all digit counts.
        foreach (var remainder in new[] { 1, 9, 10, 99, 100, 999, 1000, 15999, 100000 })
        {
            Assert.Equal(Encoding.UTF8.GetByteCount($", … (+{remainder} more)\n"), RepoMapBuilder.PartialSuffixBytes(remainder));
        }

        // Exact token bound with multibyte filenames in partial expansion.
        var unicodeFiles = Enumerable.Range(0, 20).Select(i => P($"目录/文件_{i:D2}_é.cs")).ToArray();
        var unicodeMap = await new RepoMapBuilder().BuildAsync(_root, unicodeFiles, 40);
        Assert.InRange(TokenEstimator.Estimate(unicodeMap.Text), 1, 40);
        Assert.Contains("… (+", unicodeMap.Text);

        // Pre-canceled token throws immediately.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => new RepoMapBuilder().Build(_root, unicodeFiles, 40, cts.Token));

        // 16k flat files at a 64k-token budget must avoid quadratic prefix allocations (was ~4.5 GB).
        var flatFiles = Enumerable.Range(0, 16_000).Select(i => P($"flat/file_{i:D5}.cs")).ToArray();
        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        var bigMap = new RepoMapBuilder().Build(_root, flatFiles, 65_536);
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        Assert.InRange(TokenEstimator.Estimate(bigMap.Text), 1, 65_536);
        Assert.True(allocatedBytes < 64L * 1024 * 1024, $"Expected < 64 MB allocated, observed {allocatedBytes / (1024.0 * 1024.0):F1} MB");
    }

    [Fact]
    public async Task ExcludedDirectoriesOmitSessionStateWithoutHidingProjectJsonlFiles()
    {
        var sessionDir = P(".state/codeninja/sessions/proj-123");
        string[] files =
        [
            P("src/App.cs"),
            P("data/events.jsonl"),
            Path.Combine(sessionDir, "abc.jsonl"),
            Path.Combine(sessionDir, "abc.log.jsonl")
        ];

        var map = await new RepoMapBuilder().BuildAsync(_root, files, 4096, excludedDirectories: [sessionDir, _root]);

        Assert.Contains("src/: App.cs\n", map.Text);
        Assert.Contains("data/: events.jsonl\n", map.Text);
        Assert.DoesNotContain("abc.jsonl", map.Text);
        Assert.DoesNotContain("abc.log.jsonl", map.Text);
        Assert.Equal(2, map.TotalFiles);
    }

    [Fact]
    public async Task SnapshotAndDirectoryCollectionsAreImmutable()
    {
        // Finding 9 regression: neither Directories nor ListedFiles expose mutable arrays.
        var files = new List<string> { P("src/A.cs"), P("src/B.cs") };
        for (var i = 0; i < 20; i++)
        {
            files.Add(P($"tests/T{i:D2}Tests.cs"));
        }

        var map = await new RepoMapBuilder().BuildAsync(_root, files, 20);

        Assert.False(map.Directories is RepoMapDirectory[]);
        var dirList = Assert.IsAssignableFrom<IList<RepoMapDirectory>>(map.Directories);
        Assert.Throws<NotSupportedException>(() => dirList[0] = new RepoMapDirectory("x", 0, [], false));
        Assert.Throws<NotSupportedException>(() => dirList.Clear());

        foreach (var dir in map.Directories)
        {
            Assert.False(dir.ListedFiles is string[]);
            var fileList = Assert.IsAssignableFrom<IList<string>>(dir.ListedFiles);
            Assert.Throws<NotSupportedException>(() => fileList.Add("injected.cs"));
            if (fileList.Count > 0)
            {
                Assert.Throws<NotSupportedException>(() => fileList[0] = "mutated.cs");
            }
        }

        // Mutating a caller-supplied array after constructing RepoMapDirectory does not alter the record.
        string[] callerOwned = ["A.cs"];
        var directory = new RepoMapDirectory("src", 1, callerOwned, false);
        callerOwned[0] = "Mutated.cs";
        Assert.Equal(["A.cs"], directory.ListedFiles);
    }
}
