using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Cli;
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

    private ToolInvoker Invoker(AgentMode mode = AgentMode.Ask) =>
        new(_root, "session", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_root) { Mode = mode });

    private static Dictionary<string, object?> Args(string selector, object? value) => new() { [selector] = value };

    private static FunctionInvocationContext Context(AIFunction tool, Dictionary<string, object?> args) =>
        new()
        {
            Function = tool, Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent("symbols", tool.Name, args)
        };

    private async Task<string> Invoke(Dictionary<string, object?> args, bool respectIgnore = false) =>
        Assert.IsType<string>(await Invoker().InvokeAsync(
            Context(Tools(respectIgnore).OfType<AIFunction>().Single(t => t.Name == "Symbols"), args), CancellationToken.None));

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
        var outline = await Invoke(Args("file_path", JsonSerializer.SerializeToElement(path, TestJson.Options)));
        var lines = outline.Split('\n');
        Assert.Equal($"{path}:{firstRange}: {first}", lines[0]);
        Assert.Contains($"{path}:{targetRange}: {target}", lines);
        Assert.Equal(first == target ? 1 : 2, lines.Length);
        var nameLine = targetRange.Split('-')[0];
        Assert.Equal($"{path}:{nameLine}: {target}", await Invoke(Args("name", "Target")));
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
                        mutationArgs.ToDictionary(p => p.Key, p => (object?)JsonSerializer.SerializeToElement(p.Value, TestJson.Options)))]),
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
        if (newFile) Assert.StartsWith("No definitions", results["before"]);
        else Assert.Equal($"{path}:1: function Old", results["before"]);
        Assert.False(results["mutation"].StartsWith("error:", StringComparison.Ordinal));
        Assert.Equal($"{path}:1-3: function Fresh\n{path}:2-3: function Nested", results["outline"]);
        Assert.Equal($"{path}:1: function Fresh", results["fresh"]);
        Assert.StartsWith("No definitions", results["stale"]);
        Assert.Equal(newSource, await File.ReadAllTextAsync(path));
    }
}
