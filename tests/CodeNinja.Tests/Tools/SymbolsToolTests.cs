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

    private string P(string relative) => Path.GetFullPath(relative, _root);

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
        new object[] { ".cjs", "function Target() {\n}\n", "function Target", "function Target", "1-2", "1-2" },
        new object[] { ".bash", "#!/bin/bash\nTarget() {\n  :\n}\n", "function Target", "function Target", "2-4", "2-4" },
        new object[] { ".c", "int Target(void) {\n return 1;\n}\n", "function Target", "function Target", "1-1", "1-1" },
        new object[] { ".h", "#define Target 1\n", "macro Target", "macro Target", "1-1", "1-1" },
        new object[] { ".cpp", "class Box {\n void Target() {\n }\n};", "class Box", "method Target", "1-4", "2-2" },
        new object[] { ".css", "Target {\n  color: red;\n}", "selector Target", "selector Target", "1-3", "1-3" },
        new object[] { ".html", "<main id='Box'>\n<h1>Target</h1>\n</main>", "id Box", "heading Target", "1-3", "2-2" },
        new object[] { ".json", "{\n  \"Target\": {\n    \"nested\": true\n  }\n}", "key Target", "key Target", "2-4", "2-4" },
        new object[] { ".razor", "@code {\n void Target() {\n }\n}", "method Target", "method Target", "2-3", "2-3" },
        new object[] { ".cshtml", "@section Target {\n <p>Hello</p>\n}", "section Target", "section Target", "1-3", "1-3" },
        .. OptionalLanguageSources()
    ];

    private static IEnumerable<object[]> OptionalLanguageSources()
    {
        var index = new CodeNinja.CodeIntel.SymbolIndex();
        if (index.SupportsPath("source.toml"))
            yield return [".toml", "[Box]\nTarget = 1\n", "table Box", "key Target", "1-2", "2-2"];
        if (index.SupportsPath("source.swift"))
            yield return [".swift", "class Box {\n    func Target() {\n    }\n}\n", "class Box", "method Target", "1-4", "2-3"];
    }

    [Theory]
    [MemberData(nameof(LanguageSources))]
    public async Task RegisteredOutlinesAndLookupUseSharedLanguagesAndInclusiveRanges(
        string extension,
        string source,
        string first,
        string target,
        string firstRange,
        string targetRange)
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

        // The anchored regex matches the name but not the source line, so the hit must come from the index.
        var search = Tools().OfType<AIFunction>().Single(t => t.Name == "Search");
        Assert.Equal($"{path}:{nameLine}:{target}", await search.InvokeAsync(new AIFunctionArguments(Args("query", "^Target$"))));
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

    [Fact]
    public async Task DirectoryOutlineGroupsDefinitionsByFileAndHonorsIgnoreRules()
    {
        Write(".gitignore", "mod/ignored.cs\n");
        var first = Write("mod/A.cs", "namespace Demo;\npublic record Item(int Id);\npublic enum Kind { One, Two }\n");
        var second = Write("mod/sub/B.cs", "public struct Box {\n    public void Open() {\n    }\n}\n");
        Write("mod/ignored.cs", "public class Ignored {}\n");
        Write("mod/notes.md", "# ignored non-source file\n");

        // Directory path with and without trailing separator gives the same grouped outline.
        var outline = await Invoke(Args("file_path", P("mod") + Path.DirectorySeparatorChar));
        Assert.Equal(
            $"{first}:\n" +
            "  2-2: record Item\n" +
            "  3-3: enum Kind\n" +
            $"{second}:\n" +
            "  1-4: struct Box\n" +
            "  2-3: method Open",
            outline);
        Assert.Equal(outline, await Invoke(Args("file_path", P("mod"))));

        // Unsupported/empty directory returns a clean No definitions message; missing path returns error.
        var emptyDir = Directory.CreateDirectory(P("empty")).FullName;
        Write("empty/readme.txt", "plain text");
        Assert.Equal($"No definitions found in {emptyDir}", await Invoke(Args("file_path", emptyDir)));
        Assert.Equal($"error: file not found: {P("does-not-exist")}", await Invoke(Args("file_path", P("does-not-exist"))));
    }

    [Fact]
    public async Task SupplementQueriesIndexCSharpRecordsStructsEnumsDelegatesAndTypeScriptTypesEnums()
    {
        var cs = Write("Types.cs",
            "namespace Demo;\n" +
            "public record Person(string Name);\n" +
            "public readonly record struct Point(int X, int Y);\n" +
            "public struct SpanBox { }\n" +
            "public enum State { Ready, Done }\n" +
            "public delegate void Callback(int code);\n");
        var ts = Write("types.ts",
            "export type UserId = string;\n" +
            "export enum Role { Admin, User }\n");
        var tsx = Write("view.tsx",
            "export type Props = { title: string };\n" +
            "export enum Theme { Light, Dark }\n");

        Assert.Equal(
            $"{cs}:2-2: record Person\n" +
            $"{cs}:3-3: record Point\n" +
            $"{cs}:4-4: struct SpanBox\n" +
            $"{cs}:5-5: enum State\n" +
            $"{cs}:6-6: delegate Callback",
            await Invoke(Args("file_path", cs)));
        Assert.Equal($"{cs}:2: record Person", await Invoke(Args("name", "Person")));
        Assert.Equal($"{cs}:3: record Point", await Invoke(Args("name", "Point")));
        Assert.Equal($"{cs}:4: struct SpanBox", await Invoke(Args("name", "SpanBox")));
        Assert.Equal($"{cs}:5: enum State", await Invoke(Args("name", "State")));
        Assert.Equal($"{cs}:6: delegate Callback", await Invoke(Args("name", "Callback")));

        Assert.Equal($"{ts}:1-1: type UserId\n{ts}:2-2: enum Role", await Invoke(Args("file_path", ts)));
        Assert.Equal($"{ts}:1: type UserId", await Invoke(Args("name", "UserId")));
        Assert.Equal($"{ts}:2: enum Role", await Invoke(Args("name", "Role")));

        Assert.Equal($"{tsx}:1-1: type Props\n{tsx}:2-2: enum Theme", await Invoke(Args("file_path", tsx)));
    }

    [Fact]
    public async Task RepositoryLookupOmitsKeysFromSensitiveJsonFiles()
    {
        var path = Write("public.json", "{\"Target\": 1}");
        Write("credentials.json", "{\"Target\": 2}");
        Assert.Equal($"{path}:1: key Target", await Invoke(Args("name", "Target")));
    }

    [Fact]
    public async Task DirectoryOutlineHonorsConfiguredSensitiveSlashPatternWhileExplicitFileStillWorks()
    {
        var pub = Write("src/Public.cs", "public class PublicApi { public void Ping() {} }\n");
        var secret = Write("private/Secret.cs", "public class SecretVault { public void ReadMasterKey() {} }\n");
        var nestedSecret = Write("config/keys/Hidden.cs", "public record HiddenToken(string Value);\n");

        var settings = new Settings(Search: new SearchSettings(SensitiveFiles: ["private/*.cs", "/config/keys/*.cs"]));
        var tools = BuiltInTools.Create(_root, settings);
        var symbols = tools.OfType<AIFunction>().Single(t => t.Name == "Symbols");

        async Task<string> RunSymbols(Dictionary<string, object?> args) =>
            Assert.IsType<string>(await Invoker().InvokeAsync(Context(symbols, args), CancellationToken.None));

        // Directory outline of root omits both sensitive files before indexing.
        var rootOutline = await RunSymbols(Args("file_path", _root));
        Assert.Contains(pub, rootOutline);
        Assert.Contains("class PublicApi", rootOutline);
        Assert.DoesNotContain("Secret.cs", rootOutline);
        Assert.DoesNotContain("SecretVault", rootOutline);
        Assert.DoesNotContain("ReadMasterKey", rootOutline);
        Assert.DoesNotContain("Hidden.cs", rootOutline);
        Assert.DoesNotContain("HiddenToken", rootOutline);

        // Directory outline of the sensitive folder itself yields no definitions.
        Assert.Equal($"No definitions found in {P("private")}", await RunSymbols(Args("file_path", P("private"))));

        // Explicit single-file Symbols preserves existing behavior (like Read).
        var singleOutline = await RunSymbols(Args("file_path", secret));
        Assert.Contains($"{secret}:1-1: class SecretVault", singleOutline);
        Assert.Contains($"{secret}:1-1: method ReadMasterKey", singleOutline);
        Assert.Contains("record HiddenToken", await RunSymbols(Args("file_path", nestedSecret)));
    }
}
