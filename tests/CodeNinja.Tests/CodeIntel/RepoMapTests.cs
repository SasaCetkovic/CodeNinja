using System.Text;
using CodeNinja.CodeIntel;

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
        Assert.InRange(map.TokenUpperBound, 1, 1024);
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
        var firstEntryBudget = Encoding.UTF8.GetByteCount(lines[0] + "\n" + lines[1] + "\n") + 2;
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
    public async Task UnicodeAndAllFormattingFitTheConservativeBoundWithOnlyCompleteEntries()
    {
        var path = Write("目录/é.py", "# 😀\r\ndef café(): pass\r\ndef other(): café()\r\n");
        var builder = new RepoMapBuilder();
        var full = await builder.BuildAsync(_root, [path], 10000);
        Assert.Contains("目录/é.py:2:5: function café\n", full.Text);
        Assert.Equal(Encoding.UTF8.GetByteCount(full.Text) + 2, full.TokenUpperBound);
        for (var budget = 0; budget <= full.TokenUpperBound + 1; budget++)
        {
            var map = await builder.BuildAsync(_root, [path], budget);
            Assert.InRange(map.TokenUpperBound, 0, budget);
            if (map.Entries.Count == 0) Assert.Equal(string.Empty, map.Text);
            else
            {
                Assert.StartsWith("Repository map (one-based line:column):\n", map.Text);
                Assert.True(map.Text.EndsWith('\n'));
                Assert.Equal(map.Entries.Count + 1, map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
                Assert.All(map.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Contains(line + "\n", full.Text));
            }
        }
        Assert.Equal(full.Text, (await builder.BuildAsync(_root, [path], full.TokenUpperBound)).Text);
        Assert.NotEmpty((await builder.BuildAsync(_root, [path], full.TokenUpperBound - 1)).Entries);
        Assert.True((await builder.BuildAsync(_root, [path], full.TokenUpperBound - 1)).Entries.Count < full.Entries.Count);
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
}
