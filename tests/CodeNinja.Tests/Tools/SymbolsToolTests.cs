using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class SymbolsToolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-symbols-").FullName;

    public SymbolsToolTests()
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _root };
        start.ArgumentList.Add("init");
        start.ArgumentList.Add("-q");
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string relative) => Path.Combine(_root, relative);

    private string Write(string relative, string source)
    {
        var path = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }

    private IReadOnlyList<AITool> Tools(bool respectIgnore = false) =>
        BuiltInTools.Create(_root, new Settings(Search: new SearchSettings(RespectIgnore: respectIgnore)));

    private ToolInvoker Invoker(AgentMode mode = AgentMode.Ask, int budget = 10000) =>
        new(_root, "session", new ToolSettings(MaxResultChars: budget), new ModeGate(_root) { Mode = mode });

    private static Dictionary<string, object?> Args(string selector, object? value) => new() { [selector] = value };

    private static FunctionInvocationContext Context(AIFunction tool, Dictionary<string, object?> args, string id = "symbols") =>
        new()
        {
            Function = tool, Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent(id, tool.Name, args)
        };

    private async Task<string> Invoke(Dictionary<string, object?> args, bool respectIgnore = false,
        ToolInvoker? invoker = null, AIFunction? tool = null) =>
        Assert.IsType<string>(await (invoker ?? Invoker()).InvokeAsync(
            Context(tool ?? Tools(respectIgnore).OfType<AIFunction>().Single(t => t.Name == "Symbols"), args), CancellationToken.None));

    public static IEnumerable<object[]> LanguageSources =>
    [
        new object[] { ".cs", "class Box {\n    void Target() {\n    }\n}\n", "class Box", "method Target", "1-4", "2-3" },
        new object[] { ".go", "package demo\nfunc Target() {\n}\n", "function Target", "function Target", "2-3", "2-3" },
        new object[] { ".py", "class Box:\n    def Target(self):\n        pass\n", "class Box", "function Target", "1-3", "2-3" },
        new object[] { ".rs", "struct Box;\nimpl Box {\n    fn Target() {\n    }\n}\n", "class Box", "method Target", "1-1", "3-4" },
        new object[] { ".ts", "class Box {\n    Target(): void {\n    }\n}\n", "class Box", "method Target", "1-4", "2-3" },
        new object[] { ".tsx", "class Box {\n    Target() {\n        return <div />;\n    }\n}\n", "class Box", "method Target", "1-5", "2-4" },
        new object[] { ".js", "class Box {\n    Target() {\n    }\n}\n", "class Box", "method Target", "1-4", "2-3" },
        new object[] { ".jsx", "class Box {\n    Target() {\n        return <div />;\n    }\n}\n", "class Box", "method Target", "1-5", "2-4" },
        new object[] { ".mjs", "function Target() {\n}\n", "function Target", "function Target", "1-2", "1-2" },
        new object[] { ".cjs", "function Target() {\n}\n", "function Target", "function Target", "1-2", "1-2" }
    ];

    [Theory]
    [MemberData(nameof(LanguageSources))]
    public async Task RegisteredOutlinesAndLookupUseSharedLanguagesAndInclusiveRanges(string extension, string source,
        string first, string target, string firstRange, string targetRange)
    {
        var path = Write("source" + extension, source);
        // Exercise values as they arrive from the model as well as plain CLR arguments.
        var outline = await Invoke(Args("file_path", JsonSerializer.SerializeToElement(path)));
        var lines = outline.Split('\n');
        Assert.Equal($"{path}:{firstRange}: {first}", lines[0]);
        Assert.Contains($"{path}:{targetRange}: {target}", lines);
        Assert.Equal(first == target ? 1 : 2, lines.Length);
        var nameLine = targetRange.Split('-')[0];
        Assert.Equal($"{path}:{nameLine}: {target}", await Invoke(Args("name", "Target")));
    }

    [Fact]
    public async Task OutlineIncludesNestedDefinitionsInSourceOrderAndNeverReferences()
    {
        var path = Write("nested.py", "# 😀\r\ndef outer():\r\n    def inner():\r\n        pass\r\n    inner()\r\nouter()\r\n");
        Assert.Equal($"{path}:2-5: function outer\n{path}:3-4: function inner", await Invoke(Args("file_path", path)));
    }

    [Fact]
    public async Task MultilineDeclarationUsesDeclarationStartForOutlineAndIdentifierLineForLookup()
    {
        var path = Write("source.cs", "class Box {\n    void\n    Target() {}\n}\n");
        Assert.Equal($"{path}:1-4: class Box\n{path}:2-3: method Target", await Invoke(Args("file_path", path)));
        Assert.Equal($"{path}:3: method Target", await Invoke(Args("name", "Target")));
    }

    [Fact]
    public async Task LookupIsExactOrdinalAndReturnsEveryDefinitionInPathAndSourceOrder()
    {
        var b = Write("b.js", "function Target() {}\nfunction TargetSuffix() {}\nfunction target() {}\n");
        var a = Write("a.py", "def Target():\n    pass\ndef Target():\n    pass\nTarget()\n");
        Assert.Equal($"{a}:1: function Target\n{a}:3: function Target\n{b}:1: function Target",
            await Invoke(Args("name", "Target")));
        Assert.Equal($"{b}:3: function target", await Invoke(Args("name", "target")));
        Assert.StartsWith("No definitions", await Invoke(Args("name", "TARGET")));
        Assert.StartsWith("No definitions", await Invoke(Args("name", " Target ")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LookupAlwaysHonorsIgnoreRulesNegationsHiddenFilesAndGitExclusion(bool respectIgnore)
    {
        Write(".gitignore", "ignored.py\n*.js\n!allowed.js\nblocked/*\n!blocked/allowed.py\n");
        Write(".ignore", "ignore-file.py\n");
        Write("ignored.py", "def Target(): pass\n");
        Write("ignored.js", "function Target() {}\n");
        Write("blocked/no.py", "def Target(): pass\n");
        Write("ignore-file.py", "def Target(): pass\n");
        Write(".git/private.py", "def Target(): pass\n");
        var hidden = Write(".hidden.py", "def Target(): pass\n");
        var allowedJs = Write("allowed.js", "function Target() {}\n");
        var allowedPy = Write("blocked/allowed.py", "def Target(): pass\n");
        Assert.Equal($"{hidden}:1: function Target\n{allowedJs}:1: function Target\n{allowedPy}:1: function Target",
            await Invoke(Args("name", "Target"), respectIgnore));

        Assert.Contains("function Target", await Invoke(Args("file_path", P("ignored.py")), respectIgnore));
        Assert.DoesNotContain(P("ignored.py"), await Invoke(Args("name", "Target"), respectIgnore));
    }

    [Fact]
    public void DiscoveryUsesPinnedIgnoreRespectingArgumentsWithoutPositiveGlobs()
    {
        Assert.Equal(["--no-config", "--sort=path", "--hidden", "--glob", "!.git/", "--no-ignore-global",
            "--files", "--null", "--", _root], new SymbolsTool(_root).BuildArguments());
    }

    [Fact]
    public async Task EmptyUnsupportedAndNoMatchesHaveClearResults()
    {
        var empty = Write("empty.py", "# no definitions\nprint('hello')\n");
        var unsupported = Write("unknown.unknown", "this is not parseable source @@@");
        Assert.Equal($"No definitions found in {empty}", await Invoke(Args("file_path", empty)));
        Assert.Equal($"Unsupported source file: {unsupported}", await Invoke(Args("file_path", unsupported)));
        Assert.Equal("No definitions found for name 'Absent'", await Invoke(Args("name", "Absent")));
    }

    [Theory]
    [InlineData("neither")]
    [InlineData("both")]
    [InlineData("blank")]
    [InlineData("relative")]
    [InlineData("missing")]
    [InlineData("directory")]
    [InlineData("wrong-type")]
    public async Task InvalidRequestsReturnActionableErrors(string scenario)
    {
        var args = scenario switch
        {
            "neither" => new Dictionary<string, object?>(),
            "both" => new() { ["file_path"] = P("source.py"), ["name"] = "Target" },
            "blank" => Args("name", " \t\n"),
            "relative" => Args("file_path", "source.py"),
            "missing" => Args("file_path", P("missing.py")),
            "directory" => Args("file_path", _root),
            _ => Args("name", 123)
        };
        var result = await Invoke(args);
        Assert.StartsWith("error:", result);
        Assert.Contains(scenario switch
        {
            "relative" => "absolute", "missing" => "file not found", "directory" => "directory", _ => "invalid arguments"
        }, result);
    }

    [Theory]
    [InlineData("Write", false)]
    [InlineData("Write", true)]
    [InlineData("Edit", false)]
    public async Task RealFiccNextRequestSeesFreshOutlineAndLookupAfterCompletedMutation(string mutation, bool newFile)
    {
        var path = P("source.py");
        const string oldSource = "def Old():\n    pass\n";
        const string newSource = "def Fresh():\n    def Nested():\n        pass\n";
        if (!newFile) Write("source.py", oldSource);
        var mutationArgs = mutation == "Write"
            ? new Dictionary<string, object?> { ["file_path"] = path, ["content"] = newSource }
            : new() { ["file_path"] = path, ["old_string"] = oldSource, ["new_string"] = newSource };
        var fake = new ScriptedChatClient();
        var request = 0;
        fake.OnGetStreamingResponse = (_, _) =>
        {
            var iteration = ++request;
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await Task.Yield();
                yield return iteration switch
                {
                    1 => new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("before", "Symbols", Args("name", "Old"))]),
                    2 => new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("mutation", mutation,
                        mutationArgs.ToDictionary(p => p.Key, p => (object?)JsonSerializer.SerializeToElement(p.Value)))]),
                    3 => new ChatResponseUpdate(ChatRole.Assistant,
                    [
                        new FunctionCallContent("outline", "Symbols", Args("file_path", path)),
                        new FunctionCallContent("fresh", "Symbols", Args("name", "Fresh")),
                        new FunctionCallContent("stale", "Symbols", Args("name", "Old"))
                    ]),
                    _ => new ChatResponseUpdate(ChatRole.Assistant, "done")
                };
            }
            return Stream();
        };
        using var ficc = FunctionInvocation.Wrap(fake, new ToolSettings(), Invoker(AgentMode.Edit));
        await foreach (var _ in ficc.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "change and navigate")],
            new ChatOptions { Tools = Tools().ToList() })) { }

        Assert.Equal(4, fake.RequestsReceived.Count);
        var results = fake.RequestsReceived[3].SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .ToDictionary(r => r.CallId, r => Assert.IsType<string>(r.Result));
        Assert.Equal(newFile ? "No definitions found for name 'Old'" : $"{path}:1: function Old", results["before"]);
        Assert.False(results["mutation"].StartsWith("error:", StringComparison.Ordinal));
        Assert.Equal($"{path}:1-3: function Fresh\n{path}:2-3: function Nested", results["outline"]);
        Assert.Equal($"{path}:1: function Fresh", results["fresh"]);
        Assert.Equal("No definitions found for name 'Old'", results["stale"]);
        Assert.Equal(newSource, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task NativeContractFailureReturnsExplicitErrorForBothSelectors()
    {
        var registry = new LanguageRegistry([new LanguageDefinition("broken", "python", [".py"], "missing-query.scm")]);
        var tool = new SymbolsTool(_root, new SymbolIndex(registry)).Create();
        var path = Write("broken.py", "def Target(): pass\n");
        foreach (var args in new[] { Args("file_path", path), Args("name", "Target") })
        {
            var result = await Invoke(args, tool: tool);
            Assert.StartsWith("error:", result);
            Assert.Contains("embedded query loading", result);
        }
    }

    [Fact]
    public async Task UnsupportedFilesDoNotLoadNativeGrammarOrQuery()
    {
        var registry = new LanguageRegistry([new LanguageDefinition("broken", "missing-grammar", [".py"], "missing-query.scm")]);
        var tool = new SymbolsTool(_root, new SymbolIndex(registry)).Create();
        var path = Write("unsupported.txt", "@@@");
        Assert.StartsWith("Unsupported", await Invoke(Args("file_path", path), tool: tool));
        Assert.StartsWith("No definitions", await Invoke(Args("name", "Target"), tool: tool));
    }

    [Fact]
    public async Task DiscoveryFailureCannotClaimCompleteLookup()
    {
        var tool = BuiltInTools.Create(P("missing-root"), new Settings()).OfType<AIFunction>().Single(t => t.Name == "Symbols");
        var result = await Invoke(Args("name", "Target"), tool: tool);
        Assert.StartsWith("error: repository discovery failed: ", result);
        Assert.Contains(P("missing-root"), result);
        Assert.DoesNotContain("rg:", result);
    }

    [Fact]
    public async Task UnreadableSourceFailsOutlineButNameLookupKeepsHealthyDefinitions()
    {
        var healthy = Write("a.py", "def Target(): pass\n");
        var path = Write("z.py", "def Target(): pass\n");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.StartsWith("error:", await Invoke(Args("file_path", path)));
        Assert.Equal($"{healthy}:1: function Target", await Invoke(Args("name", "Target")));
    }

    [Fact]
    public async Task UnreadableDirectoryAndFileKeepHealthyNameLookupAndSearchHits()
    {
        if (OperatingSystem.IsWindows()) return;
        var healthy = Write("a.py", "def Target(): pass\n");
        var lockedFile = Write("z.py", "def Target(): pass\n");
        Write("locked/other.py", "def Target(): pass\n");
        var lockedDirectory = P("locked");
        UnixFileMode fileMode = File.GetUnixFileMode(lockedFile);
        UnixFileMode directoryMode = File.GetUnixFileMode(lockedDirectory);
        try
        {
            File.SetUnixFileMode(lockedFile, UnixFileMode.None);
            File.SetUnixFileMode(lockedDirectory, UnixFileMode.None);
            Assert.Equal($"{healthy}:1: function Target", await Invoke(Args("name", "Target")));
            var search = await new CodeNinja.Search.SearchEngine(_root).SearchAsync("Target", respectIgnore: true);
            Assert.Contains(search.Hits, hit => hit.FilePath == healthy);
        }
        finally
        {
            File.SetUnixFileMode(lockedDirectory, directoryMode);
            File.SetUnixFileMode(lockedFile, fileMode);
        }
    }

    [Fact]
    public async Task CancellationIsPreservedByHandlerAndConvertedByCommonInvoker()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var tool = Tools().OfType<AIFunction>().Single(t => t.Name == "Symbols");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await tool.InvokeAsync(new AIFunctionArguments(Args("name", "Target")), cancellation.Token));
        Assert.Equal("error: cancelled", await Invoker().InvokeAsync(Context(tool, Args("name", "Target")), cancellation.Token));
    }

    [Fact]
    public async Task CommonResultLimitStillTruncatesAndSpillsCompleteDefinitions()
    {
        var path = Write("source.py", "def Target(): pass\n");
        var invoker = Invoker(budget: 10);
        Assert.Contains("output truncated", await Invoke(Args("file_path", path), invoker: invoker));
        var spill = Assert.Single(Directory.GetFiles(invoker.SpillFolder));
        Assert.Equal($"{path}:1-1: function Target", await File.ReadAllTextAsync(spill));
    }

    [Fact]
    public void ExclusiveEndAtColumnZeroConvertsToPreviousInclusiveLine()
    {
        var definition = new SymbolDefinition(P("source.py"), "function", "Target",
            new(new(4, 0, 4), new(10, 0, 10)), new(new(0, 0, 0), new(20, 2, 0)));
        Assert.Equal(1, definition.StartLine);
        Assert.Equal(2, definition.EndLine);
    }
}
