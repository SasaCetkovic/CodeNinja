using CodeNinja.CodeIntel;
using CodeNinja.Config;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>
/// The repository map: per-language captures, reference ranking with test paths de-prioritized, the token budget, and
/// unreadable files. <see cref="Languages" /> also drives the REPL's repo-map request test.
/// </summary>
public sealed class RepoMapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-map-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name, string source)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }

    public static IEnumerable<object[]> Languages =>
    [
        [".cs", "class Box { void Target() {} void Caller() { Target(); } }", "Target", "method"],
        [".go", "package main\nfunc Target() {}\nfunc Caller() { Target() }", "Target", "function"],
        [".py", "def Target(): pass\ndef Caller(): Target()\n", "Target", "function"],
        [".rs", "fn Target() {} fn Caller() { Target(); }", "Target", "function"],
        [".ts", "function Target() {} function Caller() { Target(); }", "Target", "function"],
        [".tsx", "function Target() { return <div/>; } Target();", "Target", "function"],
        [".js", "function Target() {} function Caller() { Target(); }", "Target", "function"],
        [".jsx", "function Target() { return <div/>; } Target();", "Target", "function"]
    ];

    [Theory]
    [MemberData(nameof(Languages))]
    public async Task SharedNativeCapturesRenderUsefulDefinitionsForEveryLanguage(string extension, string source,
        string name, string kind)
    {
        var path = Write("source" + extension, source);
        var map = await new RepoMapBuilder().BuildAsync(_root, [path], 1024);
        Assert.Contains($"{kind} {name}\n", map.Text);
        var entry = Assert.Single(map.Entries, e => e.Definition.Name == name);
        Assert.Contains($"source{extension}:{entry.Definition.NameLine}:{entry.Definition.NameRange.Start.Column + 1}:", map.Text);
        Assert.DoesNotContain(_root, map.Text);
        Assert.InRange(TokenEstimator.Estimate(map.Text), 1, 1024);
        Assert.True(map.Text.EndsWith('\n'));
    }

    [Fact]
    public async Task ReferencedDefinitionsOutrankDisconnectedDefinitionsAndInputOrderingIsIrrelevant()
    {
        var disconnected = Write("a.py", "def Disconnected(): pass\n");
        var target = Write("z.py", "def Central(): pass\n");
        var caller = Write("caller.py", "def Caller(): Central()\nCentral()\n");
        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, [disconnected, target, caller], 10000);
        Assert.Equal("Central", map.Entries[0].Definition.Name);
        Assert.True(map.Entries[0].Rank > map.Entries.Single(e => e.Definition.Name == "Disconnected").Rank);
        var reordered = await builder.BuildAsync(_root, [caller, target, disconnected, target], 10000);
        Assert.Equal(map.Text, reordered.Text);
        Assert.Equal(map.Entries, reordered.Entries);

        // A reference cycle keeps every rank finite, and its members still outrank the disconnected definition.
        var cycle = await builder.BuildAsync(_root,
            [Write("ping.py", "def Ping(): Pong()\n"), Write("pong.py", "def Pong(): Ping()\n"), disconnected], 10000);
        Assert.All(cycle.Entries, e => Assert.True(double.IsFinite(e.Rank) && e.Rank > 0));
        Assert.Equal("Disconnected", cycle.Entries[^1].Definition.Name);
    }

    [Fact]
    public async Task NestedCallsTransferRankFromTheInnermostDefinitionAndBudgetKeepsTheTarget()
    {
        var path = Write("source.py", "def Outer():\n    def Inner():\n        Target()\n    Inner()\ndef Target(): pass\n");
        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, [path], 10000);
        Assert.Equal(["Target", "Inner", "Outer"], map.Entries.Select(e => e.Definition.Name));
        Assert.True(map.Entries[0].Rank > map.Entries[1].Rank);
        var lines = map.Text.Split('\n');
        var firstEntryBudget = TokenEstimator.Estimate(lines[0] + "\n" + lines[1] + "\n");
        var trimmed = await builder.BuildAsync(_root, [path], firstEntryBudget);
        Assert.Equal("Target", Assert.Single(trimmed.Entries).Definition.Name);
    }

    [Fact]
    public async Task UnicodeAndAllFormattingFitTheTokenBudgetWithOnlyCompleteEntries()
    {
        var path = Write("目录/é.py", "# 😀\r\ndef café(): pass\r\ndef other(): café()\r\n");
        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, [path], 10000);
        Assert.Contains("目录/é.py:2:5: function café\n", full.Text);
        // Estimated from UTF-8 bytes, not chars: 目 and 录 count 3 bytes each and é counts 2.
        var fullTokens = TokenEstimator.Estimate(full.Text);
        for (var budget = 0; budget <= fullTokens + 1; budget++)
        {
            var map = await builder.BuildAsync(_root, [path], budget);
            Assert.InRange(TokenEstimator.Estimate(map.Text), 0, budget);
            if (map.Entries.Count == 0) Assert.Equal(string.Empty, map.Text);
            else
            {
                Assert.StartsWith("Repository map (one-based line:column):\n", map.Text);
                Assert.True(map.Text.EndsWith('\n'));
                Assert.Equal(map.Entries.Count + 1, map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
                Assert.All(map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Contains(line + "\n", full.Text));
            }
        }
        Assert.Equal(full.Text, (await builder.BuildAsync(_root, [path], fullTokens)).Text);
        var tighter = await builder.BuildAsync(_root, [path], fullTokens - 1);
        Assert.NotEmpty(tighter.Entries);
        Assert.True(tighter.Entries.Count < full.Entries.Count);
    }

    [Fact]
    public async Task ReadFaultsSkipOnlyTheUnreadableFile()
    {
        var valid = Write("a.py", "def Valid(): pass\n");
        var blocked = Write("z.py", "def Blocked(): pass\n");
        using (var exclusive = new FileStream(blocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var map = await new RepoMapBuilder().BuildAsync(_root, [valid, blocked], 1024);
            Assert.Contains("Valid", map.Text);
            Assert.DoesNotContain("Blocked", map.Text);
        }
        Assert.Same(RepoMapSnapshot.Empty,
            await new RepoMapBuilder().BuildAsync(_root, [Path.Combine(_root, "missing.py")], 1024));
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(blocked);
            try
            {
                File.SetUnixFileMode(blocked, UnixFileMode.None);
                var map = await new RepoMapBuilder().BuildAsync(_root, [valid, blocked], 1024);
                Assert.Contains("Valid", map.Text);
                Assert.DoesNotContain("Blocked", map.Text);
            }
            finally { File.SetUnixFileMode(blocked, mode); }
        }
    }

    // A definition in a test directory or a test-named file ranks below an equally referenced production one; a path
    // that only looks like a test path ranks the same.
    [Theory]
    [InlineData("tests/helper.py", true)]
    [InlineData("spec/helper.py", true)]
    [InlineData("src/test_helper.py", true)]
    [InlineData("src/helper_test.go", true)]
    [InlineData("src/HelperTests.cs", true)]
    [InlineData("src/helper.spec.ts", true)]
    [InlineData("src/testing/helper.py", false)]
    [InlineData("src/Contests.cs", false)]
    [InlineData("test.py", false)]
    public async Task TestPathDePrioritization_ProductionDefinitionsOutrankTestDefinitions(string helperPath, bool isTest)
    {
        var prod = Write("src/service.py", "def ProductionService(): pass\n");
        var helper = Write(helperPath, Path.GetExtension(helperPath) switch
        {
            ".cs" => "class Box { void Helper() {} }",
            ".go" => "package main\nfunc Helper() {}\n",
            ".ts" => "function Helper() {}\n",
            _ => "def Helper(): pass\n"
        });
        var caller = Write("src/app.py", "def App():\n    ProductionService()\n    Helper()\n");

        var map = await new RepoMapBuilder().BuildAsync(_root, [prod, helper, caller], 10000);

        var prodEntry = map.Entries.Single(e => e.Definition.Name == "ProductionService");
        var helperEntry = map.Entries.Single(e => e.Definition.Name == "Helper");
        if (isTest)
        {
            Assert.True(prodEntry.Rank > helperEntry.Rank);
            Assert.Equal("ProductionService", map.Entries[0].Definition.Name);
        }
        else Assert.Equal(prodEntry.Rank, helperEntry.Rank, precision: 12);
    }
}
