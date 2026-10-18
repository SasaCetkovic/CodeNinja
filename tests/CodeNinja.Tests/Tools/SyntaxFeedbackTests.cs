using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Tests.CodeIntel;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// A successful Write or Edit of a supported source file gets the real syntax checker's diagnostics of the file on disk
/// appended to its result; a clean file, or a call that failed or was blocked, gets none.
/// </summary>
public sealed class SyntaxFeedbackTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-syntax-feedback-").FullName;

    // Per tool, one source with an ERROR node and one with a MISSING node, from the checker's own per-language samples.
    public static IEnumerable<object[]> MalformedCalls()
    {
        foreach (var (tool, errorIn, missingIn) in new[] { ("Write", ".cs", ".py"), ("Edit", ".ts", ".go") })
        {
            var clean = Sample(SyntaxCheckerTests.CleanSources, errorIn);
            yield return [tool, errorIn, clean, clean + "\n@@@\n", "ERROR"];
            yield return [tool, missingIn, Sample(SyntaxCheckerTests.CleanSources, missingIn),
                Sample(SyntaxCheckerTests.MissingSources, missingIn), "MISSING"];
        }
    }

    private static string Sample(TheoryData<string, string> sources, string extension) =>
        (string)sources.Single(source => (string)source[0] == extension)[1];

    public static IEnumerable<object[]> CleanCalls() =>
        from tool in new[] { "Write", "Edit" }
        from source in SyntaxCheckerTests.CleanSources
        select new object[] { tool, source[0], source[1] };

    private ToolInvoker Invoker(int budget = 10000, ModeGate? gate = null, HookRunner? hooks = null) =>
        new(_folder, "session", new ToolSettings(MaxResultChars: budget), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, gate, hooks);

    private static ToolFunction Tool(string name) => name == "Write" ? WriteTool.Create() : EditTool.Create();

    private static Dictionary<string, object?> Args(string tool, string path, string oldSource, string newSource) =>
        tool == "Write"
            ? new() { ["file_path"] = path, ["content"] = newSource }
            : new() { ["file_path"] = path, ["old_string"] = oldSource, ["new_string"] = newSource };

    private static FunctionInvocationContext Context(AIFunction tool, Dictionary<string, object?> args, string id = "edit") =>
        new()
        {
            Function = tool, Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent(id, tool.Name, args)
        };

    [Theory]
    [MemberData(nameof(MalformedCalls))]
    public async Task RealFiccNextRequestSeesEveryDiagnosticInTheSameTurn(string toolName,
        string extension, string initial, string malformed, string kind)
    {
        var path = Path.Combine(_folder, "source" + extension);
        await File.WriteAllTextAsync(path, initial);
        var tool = Tool(toolName);
        var args = Args(toolName, path, initial, malformed);
        // Wire values arrive as JsonElements and must still identify the actual mutation target.
        args = args.ToDictionary(p => p.Key, p => (object?)JsonSerializer.SerializeToElement(p.Value, TestJson.Options));
        var fake = new ScriptedChatClient();
        int request = 0;
        fake.OnGetStreamingResponse = (_, _) =>
        {
            var iteration = ++request;
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await Task.Yield();
                yield return iteration == 1
                    ? new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("edit", toolName, args)])
                    : new ChatResponseUpdate(ChatRole.Assistant, "done");
            }
            return Stream();
        };
        using var ficc = FunctionInvocation.Wrap(fake, new ToolSettings(), Invoker());
        await foreach (var _ in ficc.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "change the source")],
            new ChatOptions { Tools = [tool] })) { }

        Assert.Equal(malformed, await File.ReadAllTextAsync(path));
        Assert.Equal(2, fake.RequestsReceived.Count);
        var result = Assert.Single(fake.RequestsReceived[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        var text = Assert.IsType<string>(result.Result);
        Assert.False(text.StartsWith("error:", StringComparison.Ordinal));
        Assert.Matches($"{System.Text.RegularExpressions.Regex.Escape(path)}:[1-9][0-9]*:[1-9][0-9]*: {kind}", text);
        var diagnostics = await new SyntaxChecker().CheckAsync(path);
        Assert.NotEmpty(diagnostics);
        foreach (var d in diagnostics)
            Assert.Contains($"{path}:{d.Range.Start.Line + 1}:{d.Range.Start.Column + 1}: {d.Kind} ({d.NodeType})", text);
        Assert.Equal(diagnostics.Count, text.Split('\n').Count(line => line.StartsWith(path + ":", StringComparison.Ordinal)));
    }

    [Theory]
    [MemberData(nameof(CleanCalls))]
    public async Task ValidOrRepairedFilesHaveNoSyntaxBanner(string toolName, string extension, string clean)
    {
        var path = Path.Combine(_folder, "source" + extension);
        var broken = clean + "\n@@@\n";
        await File.WriteAllTextAsync(path, broken);
        var result = Assert.IsType<string>(await Invoker().InvokeAsync(
            Context(Tool(toolName), Args(toolName, path, broken, clean)), CancellationToken.None));
        Assert.DoesNotContain("Syntax", result);
        Assert.DoesNotContain(path + ":", result);
        Assert.False(result.StartsWith("error:", StringComparison.Ordinal));
        Assert.Equal(clean, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("schema")]
    [InlineData("gate")]
    [InlineData("hook")]
    [InlineData("rewrite-schema")]
    [InlineData("rewrite-gate")]
    [InlineData("exception")]
    [InlineData("relative")]
    public async Task FailedBlockedOrInvalidMutationsNeverRunTheChecker(string scenario)
    {
        // The file already has syntax errors, so a check of it, or of any target the call names, would add feedback.
        const string existing = "function f() { @@@";
        var path = Path.Combine(_folder, "source.js");
        await File.WriteAllTextAsync(path, existing);
        var tool = scenario == "replacement" ? EditTool.Create() : WriteTool.Create();
        var args = Args(tool.Name, path, "does not match", "@@@");
        ModeGate? gate = null;
        HookRunner? hooks = null;
        if (scenario == "schema") args.Remove("content");
        if (scenario == "relative") args["file_path"] = "source.js";
        if (scenario == "gate") gate = new ModeGate(_folder) { Mode = AgentMode.Ask };
        if (scenario == "exception") args["file_path"] = Path.Combine(path, "child.js");
        if (scenario is "hook" or "rewrite-schema" or "rewrite-gate")
        {
            if (scenario == "rewrite-gate") gate = new ModeGate(_folder, editScope: ["source.js"]) { Mode = AgentMode.Edit };
            var executor = new MockHooks((_, _) => scenario switch
            {
                "hook" => new HookProcessOutput(2, "", "blocked", false, TimeSpan.Zero),
                "rewrite-schema" => HookOutput(new { hookSpecificOutput = new { updatedInput = new { file_path = 123, content = "@@@" } } }),
                _ => HookOutput(new { hookSpecificOutput = new { updatedInput = new { file_path = Path.Combine(_folder, "outside.js"), content = "@@@" } } })
            });
            hooks = Hooks(executor, tool.Name, post: false);
        }
        // A one-character ordinary-output budget proves success detection precedes truncation.
        var result = Assert.IsType<string>(await Invoker(budget: 1, gate, hooks)
            .InvokeAsync(Context(tool, args), CancellationToken.None));
        Assert.DoesNotContain("Syntax", result);
        Assert.DoesNotContain(".js:", result);
        Assert.Equal(existing, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    public async Task HookRewriteChecksFinalDiskTargetAndFeedbackSurvivesTruncationBeforeHookContext(string toolName)
    {
        const string malformed = "// 🙂\r\nconst x = 'é🙂'; @@@;\r\nfunction f() { return 1;";
        var original = Path.Combine(_folder, "original.js");
        var target = Path.Combine(_folder, "target.js");
        const string initial = "const x = 1;";
        await File.WriteAllTextAsync(original, initial);
        await File.WriteAllTextAsync(target, initial);
        string? postResponse = null;
        string? postPath = null;
        var executor = new MockHooks((command, payload) =>
        {
            if (command == "pre") return HookOutput(new
            {
                additionalContext = "pre-context",
                hookSpecificOutput = new { updatedInput = Args(toolName, target, initial, malformed) }
            });
            using var doc = JsonDocument.Parse(payload);
            postResponse = doc.RootElement.GetProperty("tool_response").GetString();
            postPath = doc.RootElement.GetProperty("tool_input").GetProperty("file_path").GetString();
            return HookOutput(new { additionalContext = "post-context" });
        });
        var result = Assert.IsType<string>(await Invoker(budget: 1, hooks: Hooks(executor, toolName))
            .InvokeAsync(Context(Tool(toolName), Args(toolName, original, initial, "const different = 2;")), CancellationToken.None));

        Assert.Equal(initial, await File.ReadAllTextAsync(original));
        Assert.Equal(malformed, await File.ReadAllTextAsync(target));
        Assert.Equal(target, postPath);
        Assert.Contains("output truncated", result);
        var error = $"{target}:2:18: ERROR (ERROR)";
        var missing = $"{target}:3:25: MISSING (}})";
        Assert.Contains(error + "\n" + missing, result);
        Assert.DoesNotContain(original + ":", result);
        Assert.EndsWith(error + "\n" + missing + "\npre-context\npost-context", result);
        Assert.Equal(result[..result.IndexOf("\npre-context", StringComparison.Ordinal)], postResponse);
        var spill = await File.ReadAllTextAsync(Path.Combine(_folder, "session.spill", "edit.txt"));
        Assert.Contains(target, spill);
        Assert.DoesNotContain("Syntax", spill);
        Assert.DoesNotContain("context", spill);
    }

    private static HookProcessOutput HookOutput(object value) =>
        new(0, JsonSerializer.Serialize(value, TestJson.Options), "", false, TimeSpan.Zero);

    private static HookRunner Hooks(IHookProcessExecutor executor, string tool, bool post = true) => new(
        new HookSettings(
            PreToolUse: [new(Matcher: tool, Hooks: [new(Command: "pre")])],
            PostToolUse: post ? [new(Matcher: tool, Hooks: [new(Command: "post")])] : null), executor, NullLogger<HookRunner>.Instance);

    private sealed class MockHooks(Func<string, string, HookProcessOutput> run) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload,
            int? timeoutSeconds, CancellationToken cancellationToken = default) => Task.FromResult(run(command, stdinPayload));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
