using System.Text;
using CodeNinja.CodeIntel;
using CodeNinja.Config;

namespace CodeNinja.Tests.CodeIntel;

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
        Assert.InRange(map.EstimatedTokens, 1, 1024);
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
    }

    [Fact]
    public async Task DeclarationNameReferencesDoNotBoostAnUnusedGoType()
    {
        var path = Write("source.go", "package main\ntype Unused int\nfunc Target() {}\nfunc Caller() { Target() }\n");
        var map = await new RepoMapBuilder().BuildAsync(_root, [path], 10000);
        var target = map.Entries.Single(e => e.Definition.Name == "Target");
        var unused = map.Entries.Single(e => e.Definition.Name == "Unused");
        Assert.True(target.Rank > unused.Rank);
        Assert.Equal("Target", map.Entries[0].Definition.Name);
    }

    [Fact]
    public async Task GenuineRecursiveCallsStillTransferRankToTheirOwnDefinition()
    {
        var path = Write("source.go", "package main\nfunc Unused() {}\nfunc Recursive() { Recursive() }\n");
        var map = await new RepoMapBuilder().BuildAsync(_root, [path], 10000);
        var recursive = map.Entries.Single(e => e.Definition.Name == "Recursive");
        var unused = map.Entries.Single(e => e.Definition.Name == "Unused");
        Assert.True(recursive.Rank > unused.Rank);
        Assert.Equal("Recursive", map.Entries[0].Definition.Name);
    }

    [Fact]
    public async Task RelativeAndAbsoluteInputsResolveToTheSameProjectFiles()
    {
        Assert.NotEqual(Path.GetFullPath(Environment.CurrentDirectory), _root);
        var path = Write("nested/source.py", "def Target(): pass\ndef Caller(): Target()\n");
        var builder = new RepoMapBuilder();
        var absolute = await builder.BuildAsync(_root, [path], 1024);
        var relative = await builder.BuildAsync(_root, [Path.GetRelativePath(_root, path)], 1024);
        Assert.Equal(absolute.Text, relative.Text);
        Assert.Equal(absolute.Entries, relative.Entries);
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
    public async Task CyclesRemainFiniteAndSymmetricAmbiguityDistributesRankEqually()
    {
        var a = Write("a.py", "def Target(): Cycle()\n");
        var b = Write("b.py", "def Target(): Cycle()\n");
        var cycle = Write("cycle.py", "def Cycle(): Target()\n");
        var loose = Write("loose.py", "def Loose(): pass\n");
        var map = await new RepoMapBuilder().BuildAsync(_root, [loose, cycle, b, a], 10000);
        var targets = map.Entries.Where(e => e.Definition.Name == "Target").ToArray();
        Assert.Equal(2, targets.Length);
        Assert.Equal(targets[0].Rank, targets[1].Rank, precision: 12);
        Assert.Equal(["a.py", "b.py"], targets.Select(e => e.RelativePath));
        var looseRank = map.Entries.Single(e => e.Definition.Name == "Loose").Rank;
        Assert.All(map.Entries, e => Assert.True(double.IsFinite(e.Rank) && e.Rank > 0));
        Assert.True(targets[0].Rank > looseRank);
        Assert.True(map.Entries.Single(e => e.Definition.Name == "Cycle").Rank > looseRank);
    }

    [Fact]
    public async Task TiesUseOrdinalRelativePathAndSourceOrder()
    {
        var a = Write("a.py", "def Zed(): pass\ndef Alpha(): pass\n");
        var b = Write("b.py", "def Beta(): pass\n");
        var map = await new RepoMapBuilder().BuildAsync(_root, [b, a], 10000);
        Assert.Equal(["Zed", "Alpha", "Beta"], map.Entries.Select(e => e.Definition.Name));
    }

    [Fact]
    public async Task UnicodeAndAllFormattingFitTheTokenBudgetWithOnlyCompleteEntries()
    {
        var path = Write("目录/é.py", "# 😀\r\ndef café(): pass\r\ndef other(): café()\r\n");
        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, [path], 10000);
        Assert.Contains("目录/é.py:2:5: function café\n", full.Text);
        // UTF-8 bytes, not chars: 目 and 录 count 3 bytes each and é counts 2.
        Assert.Equal((Encoding.UTF8.GetByteCount(full.Text) + 3) / 4, full.EstimatedTokens);
        Assert.Equal(TokenEstimator.Estimate(full.Text), full.EstimatedTokens);
        for (var budget = 0; budget <= full.EstimatedTokens + 1; budget++)
        {
            var map = await builder.BuildAsync(_root, [path], budget);
            Assert.InRange(map.EstimatedTokens, 0, budget);
            if (map.Entries.Count == 0) Assert.Equal(string.Empty, map.Text);
            else
            {
                Assert.StartsWith("Repository map (one-based line:column):\n", map.Text);
                Assert.True(map.Text.EndsWith('\n'));
                Assert.Equal(map.Entries.Count + 1, map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
                Assert.All(map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Contains(line + "\n", full.Text));
            }
        }
        Assert.Equal(full.Text, (await builder.BuildAsync(_root, [path], full.EstimatedTokens)).Text);
        var tighter = await builder.BuildAsync(_root, [path], full.EstimatedTokens - 1);
        Assert.NotEmpty(tighter.Entries);
        Assert.True(tighter.Entries.Count < full.Entries.Count);
    }

    [Fact]
    public async Task BudgetCountsEstimatedTokensNotBytes()
    {
        var path = Write("source.py", "def Alpha(): pass\ndef Beta(): pass\ndef Gamma(): Alpha(); Beta()\n");
        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, [path], 10000);
        Assert.Equal(3, full.Entries.Count);
        var map = await builder.BuildAsync(_root, [path], full.EstimatedTokens);
        Assert.Equal(full.Text, map.Text);
        // A byte budget this size would not even fit the heading.
        Assert.True(Encoding.UTF8.GetByteCount(map.Text) > full.EstimatedTokens);
        Assert.InRange(Encoding.UTF8.GetByteCount(map.Text), 4 * full.EstimatedTokens - 3, 4 * full.EstimatedTokens);
    }

    [Fact]
    public async Task AHigherRankedLineThatDoesNotFitIsSkippedForALaterShorterOne()
    {
        var path = Write("source.py", "def LongCentralDefinitionName(): pass\ndef S(): LongCentralDefinitionName()\n");
        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, [path], 10000);
        Assert.Equal(["LongCentralDefinitionName", "S"], full.Entries.Select(e => e.Definition.Name));
        var lines = full.Text.Split('\n');
        var budget = TokenEstimator.Estimate(lines[0] + "\n" + lines[2] + "\n");
        Assert.True(TokenEstimator.Estimate(lines[0] + "\n" + lines[1] + "\n") > budget);
        var map = await builder.BuildAsync(_root, [path], budget);
        Assert.Equal("S", Assert.Single(map.Entries).Definition.Name);
        Assert.DoesNotContain("LongCentralDefinitionName", map.Text);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task BudgetsThatFitNoEntryProduceAnEmptyMap(int budget)
    {
        // The heading is 40 bytes, 10 tokens: 1..9 cannot hold it, and 10 holds it but no entry line.
        Assert.Equal(10, TokenEstimator.Estimate("Repository map (one-based line:column):\n"));
        var path = Write("source.py", "def Target(): pass\n");
        Assert.Same(RepoMapSnapshot.Empty, await new RepoMapBuilder().BuildAsync(_root, [path], budget));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonpositiveBudgetSkipsReadsAndProducesAnEmptyMap(int budget)
    {
        Assert.Same(RepoMapSnapshot.Empty, await new RepoMapBuilder().BuildAsync(_root, [Path.Combine(_root, "missing.py")], budget));
    }

    [Fact]
    public async Task EmptyUnsupportedAndDefinitionFreeInputsProduceNoHeading()
    {
        var plain = Write("unsupported.txt", "broken source @@@");
        var empty = Write("empty.py", "# nothing here\nprint('hello')\n");
        var builder = new RepoMapBuilder();
        Assert.Same(RepoMapSnapshot.Empty, await builder.BuildAsync(_root, [], 1024));
        Assert.Same(RepoMapSnapshot.Empty, await builder.BuildAsync(_root, [plain, empty], 1024));
    }

    [Fact]
    public async Task ReadFaultsSkipTheFileButNativeFaultsCannotReturnPartialSuccess()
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
        var language = new LanguageDefinition("broken", "missing-native", [".py"],
            LanguageRegistry.Default.FindByExtension(".py")!.QueryResourceName);
        var failure = await Assert.ThrowsAsync<CodeParserException>(() =>
            new RepoMapBuilder(new LanguageRegistry([language])).BuildAsync(_root, [valid], 1024));
        Assert.Contains("native grammar loading", failure.Message);
    }

    [Fact]
    public async Task CancellationPropagatesEvenWhenDisabledAndSnapshotEntriesCannotBeMutated()
    {
        var path = Write("source.py", "def Target(): pass\n");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        foreach (var budget in new[] { 0, 1024 })
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RepoMapBuilder().BuildAsync(_root, [path], budget, cancellation.Token));
        var map = await new RepoMapBuilder().BuildAsync(_root, [path], 1024);
        var mutable = Assert.IsAssignableFrom<IList<RepoMapEntry>>(map.Entries);
        Assert.Throws<NotSupportedException>(() => mutable.Clear());
    }

    [Theory]
    [InlineData("test/a.py", true)]
    [InlineData("TEST/a.py", true)]
    [InlineData("tests/a.py", true)]
    [InlineData("Tests/a.py", true)]
    [InlineData("__tests__/a.py", true)]
    [InlineData("spec/a.py", true)]
    [InlineData("specs/a.py", true)]
    [InlineData("src/tests/a.py", true)]
    [InlineData("tests/sub/a.py", true)]
    [InlineData("tests\\sub\\a.py", true)]
    [InlineData("src/testing/a.py", false)]
    [InlineData("src/specs_extra/a.py", false)]
    [InlineData("FooTests.cs", true)]
    [InlineData("FooTest.cs", true)]
    [InlineData("src/Latest.cs", false)]
    [InlineData("src/Contests.cs", false)]
    [InlineData("src/latesttest.cs", false)]
    [InlineData("foo_test.go", true)]
    [InlineData("test_foo.py", true)]
    [InlineData("foo_test.py", true)]
    [InlineData("foo_test.rs", true)]
    [InlineData("tests.rs", true)]
    [InlineData("foo.test.ts", true)]
    [InlineData("foo.test.js", true)]
    [InlineData("foo.test.tsx", true)]
    [InlineData("foo.test.jsx", true)]
    [InlineData("foo.spec.ts", true)]
    [InlineData("foo.spec.js", true)]
    [InlineData("foo.spec.tsx", true)]
    [InlineData("foo.spec.jsx", true)]
    [InlineData("src/OrderService.cs", false)]
    [InlineData("src/main.py", false)]
    [InlineData("test.py", false)]
    public void IsTestPathDetectsDirectorySegmentsAndFileConventions(string path, bool expected)
    {
        Assert.Equal(expected, RepoMapBuilder.IsTestPath(path));
    }

    [Fact]
    public async Task UbiquitousDefinitionsAreDownWeightedComparedToUniqueDomainDefinitions()
    {
        var domain = Write("domain.py", "def UniqueDomain(): pass\n");
        var u1 = Write("u1.py", "def Format(): pass\n");
        var u2 = Write("u2.py", "def Format(): pass\n");
        var u3 = Write("u3.py", "def Format(): pass\n");
        var u4 = Write("u4.py", "def Format(): pass\n");
        var u5 = Write("u5.py", "def Format(): pass\n");
        var caller = Write("caller.py", "def Run():\n    UniqueDomain()\n    Format()\n");

        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, [domain, u1, u2, u3, u4, u5, caller], 10000);

        var domainEntry = map.Entries.Single(e => e.Definition.Name == "UniqueDomain");
        var ubiquitousEntries = map.Entries.Where(e => e.Definition.Name == "Format").ToArray();

        Assert.Equal(5, ubiquitousEntries.Length);
        Assert.All(ubiquitousEntries, u => Assert.True(domainEntry.Rank > u.Rank));
        Assert.Equal("UniqueDomain", map.Entries[0].Definition.Name);
    }

    [Fact]
    public async Task TestPathDePrioritization_ProductionDefinitionsOutrankTestDefinitions()
    {
        var prod = Write("src/service.py", "def ProductionService(): pass\n");
        var test = Write("tests/test_service.py", "def TestHelper(): pass\n");
        var caller = Write("src/app.py", "def App():\n    ProductionService()\n    TestHelper()\n");

        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, [prod, test, caller], 10000);

        var prodEntry = map.Entries.Single(e => e.Definition.Name == "ProductionService");
        var testEntry = map.Entries.Single(e => e.Definition.Name == "TestHelper");

        Assert.True(prodEntry.Rank > testEntry.Rank);
        Assert.Equal("ProductionService", map.Entries[0].Definition.Name);
    }

    [Fact]
    public async Task TestPathDePrioritization_OutgoingReferencesFromTestFilesAreDownWeighted()
    {
        var targetA = Write("src/target_a.py", "def TargetA(): pass\n");
        var targetB = Write("src/target_b.py", "def TargetB(): pass\n");
        var prodCaller = Write("src/caller.py", "def ProdCaller(): TargetA()\n");
        var testCaller = Write("tests/caller_test.py", "def TestCaller(): TargetB()\n");

        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, [targetA, targetB, prodCaller, testCaller], 10000);

        var entryA = map.Entries.Single(e => e.Definition.Name == "TargetA");
        var entryB = map.Entries.Single(e => e.Definition.Name == "TargetB");

        Assert.True(entryA.Rank > entryB.Rank);
    }

    [Fact]
    public async Task AllTestFilesInputProducesFiniteStablyNormalizedPageRankScores()
    {
        var testA = Write("tests/test_a.py", "def Alpha(): Beta()\n");
        var testB = Write("tests/test_b.py", "def Beta(): Alpha()\n");

        var builder = new RepoMapBuilder();
        var map = await builder.BuildAsync(_root, [testA, testB], 10000);

        Assert.Equal(2, map.Entries.Count);
        Assert.All(map.Entries, e => Assert.True(double.IsFinite(e.Rank) && e.Rank > 0));
        Assert.Contains("Alpha", map.Text);
        Assert.Contains("Beta", map.Text);
    }

    [Fact]
    public async Task ReferencesFromTestFilesTransferOnlyAFractionOfTheirRank()
    {
        var referenced = Write("src/b.py", "def TargetB(): pass\n");
        var unreferenced = Write("src/c.py", "def TargetC(): pass\n");
        var testCaller = Write("tests/caller.py", "def TestCaller(): TargetB()\n");

        var map = await new RepoMapBuilder().BuildAsync(_root, [referenced, unreferenced, testCaller], 10000);

        var b = map.Entries.Single(e => e.Definition.Name == "TargetB").Rank;
        var c = map.Entries.Single(e => e.Definition.Name == "TargetC").Rank;
        // Without the 0.1 source multiplier the test caller would lift TargetB by ~8.5% over TargetC.
        Assert.InRange(b / c, 1.0, 1.02);
    }

    [Fact]
    public async Task UnreferencedTestDefinitionsOrderAfterProductionDefinitions()
    {
        // "spec/" sorts before "src/" by path, so only test de-prioritization puts production first.
        var spec = Write("spec/a.py", "def SpecHelper(): pass\n");
        var prod = Write("src/z.py", "def Production(): pass\n");

        var map = await new RepoMapBuilder().BuildAsync(_root, [spec, prod], 10000);

        Assert.Equal(["Production", "SpecHelper"], map.Entries.Select(e => e.Definition.Name));
    }

    [Fact]
    public void CodeIntelSettingsDefaultRepoMapTokensIs4096()
    {
        var settings = new CodeNinja.Config.CodeIntelSettings();
        Assert.Equal(4096, settings.RepoMapTokens);
    }
}
