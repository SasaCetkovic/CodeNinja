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

public sealed class SyntaxFeedbackTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-syntax-feedback-").FullName;

    public static IEnumerable<object[]> MalformedCalls()
    {
        foreach (var tool in new[] { "Write", "Edit" })
        {
            foreach (var source in SyntaxCheckerTests.CleanSources)
                yield return [tool, source[0], source[1], (string)source[1] + "\n@@@\n", "ERROR"];
            foreach (var source in SyntaxCheckerTests.MissingSources)
            {
                var clean = SyntaxCheckerTests.CleanSources.Single(s => (string)s[0] == (string)source[0])[1];
                yield return [tool, source[0], clean, source[1], "MISSING"];
            }
        }
    }

    public static IEnumerable<object[]> CleanCalls() =>
        from tool in new[] { "Write", "Edit" }
        from source in SyntaxCheckerTests.CleanSources
        select new object[] { tool, source[0], source[1] };

    private ToolInvoker Invoker(ISyntaxChecker? checker = null, int budget = 10000,
        ModeGate? gate = null, HookRunner? hooks = null) =>
        new(_folder, "session", new ToolSettings(MaxResultChars: budget), gate, hooks, syntaxChecker: checker);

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
        args = args.ToDictionary(p => p.Key, p => (object?)JsonSerializer.SerializeToElement(p.Value));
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
        Assert.Contains("Syntax check (one-based line/column; columns count UTF-16 code units):", text);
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
        var checker = new RecordingChecker();
        var result = Assert.IsType<string>(await Invoker(checker).InvokeAsync(
            Context(Tool(toolName), Args(toolName, path, broken, clean)), CancellationToken.None));
        Assert.DoesNotContain("Syntax", result);
        Assert.False(result.StartsWith("error:", StringComparison.Ordinal));
        Assert.Equal(clean, await File.ReadAllTextAsync(path));
        Assert.Equal([path], checker.CheckedPaths);
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    public async Task UnsupportedFilesAreNotChecked(string toolName)
    {
        var path = Path.Combine(_folder, "source.txt");
        await File.WriteAllTextAsync(path, "original");
        var checker = new RecordingChecker();
        var result = Assert.IsType<string>(await Invoker(checker).InvokeAsync(
            Context(Tool(toolName), Args(toolName, path, "original", "@@@")), CancellationToken.None));
        Assert.DoesNotContain("Syntax", result);
        Assert.Empty(checker.CheckedPaths);
        Assert.Equal("@@@", await File.ReadAllTextAsync(path));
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
        var path = Path.Combine(_folder, "source.js");
        await File.WriteAllTextAsync(path, "function f() {}");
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
        var checker = new RecordingChecker();
        // A one-character ordinary-output budget proves success detection precedes truncation.
        var result = Assert.IsType<string>(await Invoker(checker, budget: 1, gate, hooks)
            .InvokeAsync(Context(tool, args), CancellationToken.None));
        Assert.DoesNotContain("Syntax", result);
        Assert.Empty(checker.CheckedPaths);
        Assert.Equal(0, checker.SupportChecks);
        Assert.Equal("function f() {}", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("Read", "read")]
    [InlineData("Other", "write")]
    [InlineData("write", "write")]
    [InlineData("Write", "read")]
    public async Task UnrelatedToolsNeverCheckSyntax(string name, string access)
    {
        var tool = new ToolFunction(name, "test", """{"type":"object"}""", access,
            (_, _) => Task.FromResult("ok"), ["file_path"]);
        var checker = new RecordingChecker();
        var result = await Invoker(checker).InvokeAsync(Context(tool,
            new() { ["file_path"] = Path.Combine(_folder, "file.js") }), CancellationToken.None);
        Assert.Equal("ok", result);
        Assert.Equal(0, checker.SupportChecks);
        Assert.Empty(checker.CheckedPaths);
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
        var checker = new RecordingChecker();
        var result = Assert.IsType<string>(await Invoker(checker, budget: 1, hooks: Hooks(executor, toolName))
            .InvokeAsync(Context(Tool(toolName), Args(toolName, original, initial, "const different = 2;")), CancellationToken.None));

        Assert.Equal(initial, await File.ReadAllTextAsync(original));
        Assert.Equal(malformed, await File.ReadAllTextAsync(target));
        Assert.Equal([target], checker.CheckedPaths);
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

    [Fact]
    public async Task FullNestedDiagnosticsSurviveTheSmallestOrdinaryOutputBudget()
    {
        var path = Path.Combine(_folder, "nested.js");
        var result = Assert.IsType<string>(await Invoker(budget: 1).InvokeAsync(Context(WriteTool.Create(),
            Args("Write", path, "", "function outer() { @@@ function inner() { ??? }")), CancellationToken.None));
        Assert.EndsWith(string.Join('\n', new[]
        {
            $"{path}:1:20: ERROR (ERROR)",
            $"{path}:1:42: ERROR (ERROR)",
            $"{path}:1:42: MISSING (identifier)",
            $"{path}:1:45: ERROR (ERROR)",
            $"{path}:1:48: MISSING (}})"
        }), result);
    }

    [Theory]
    [InlineData("Write", "read")]
    [InlineData("Edit", "read")]
    [InlineData("Write", "native")]
    [InlineData("Edit", "native")]
    public async Task CheckerReadAndNativeFaultsPreserveSuccessfulMutationOutput(string toolName, string fault)
    {
        var path = Path.Combine(_folder, "source.js");
        await File.WriteAllTextAsync(path, "const x = 1;");
        ISyntaxChecker checker;
        if (fault == "native")
            checker = new SyntaxChecker(new LanguageRegistry([
                new LanguageDefinition("Broken", "does-not-exist", [".js"], "missing-query-resource")
            ]));
        else
            checker = new RecordingChecker(async p =>
            {
                Assert.Equal("@@@", await File.ReadAllTextAsync(p));
                File.Delete(p);
                return await new SyntaxChecker().CheckAsync(p);
            });
        var result = Assert.IsType<string>(await Invoker(checker).InvokeAsync(Context(Tool(toolName),
            Args(toolName, path, "const x = 1;", "@@@")), CancellationToken.None));
        Assert.StartsWith(toolName == "Write" ? $"The file {path} has been updated successfully." : $"The file {path} has been updated (1 replacement).", result);
        Assert.Contains($"\nSyntax-check warning for {path}:", result);
        if (fault == "native")
        {
            Assert.Contains("native grammar loading", result);
            Assert.Equal("@@@", await File.ReadAllTextAsync(path));
        }
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    public async Task ACancellationDuringTheSyntaxCheckCancelsTheCall_WithoutASyntaxWarning(string toolName)
    {
        var path = Path.Combine(_folder, "source.js");
        await File.WriteAllTextAsync(path, "const x = 1;");
        using var cts = new CancellationTokenSource();
        // The turn is cancelled while the completed mutation is being checked.
        var checker = new RecordingChecker(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        var result = Assert.IsType<string>(await Invoker(checker).InvokeAsync(Context(Tool(toolName),
            Args(toolName, path, "const x = 1;", "const y = 2;")), cts.Token));

        Assert.Equal("error: cancelled", result);
        Assert.DoesNotContain("Syntax-check warning", result);
        Assert.Equal([path], checker.CheckedPaths);
    }

    [Fact]
    public async Task SequencerOwnsTheCallUntilDiskCheckAndFeedbackAreComplete()
    {
        var path = Path.Combine(_folder, "source.js");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedSources = new List<string>();
        var checker = new RecordingChecker(async p =>
        {
            checkedSources.Add(await File.ReadAllTextAsync(p));
            if (checkedSources.Count == 1)
            {
                entered.SetResult();
                await release.Task;
            }
            return await new SyntaxChecker().CheckAsync(p);
        });
        var invoker = Invoker(checker);
        var first = invoker.InvokeAsync(Context(WriteTool.Create(), Args("Write", path, "", "@@@"), "first"), CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = invoker.InvokeAsync(Context(WriteTool.Create(), Args("Write", path, "", "const x = 1;"), "second"), CancellationToken.None).AsTask();
        try
        {
            Assert.False(second.IsCompleted);
            Assert.Equal("@@@", await File.ReadAllTextAsync(path));
        }
        finally { release.SetResult(); }
        Assert.Contains("ERROR", Assert.IsType<string>(await first.WaitAsync(TimeSpan.FromSeconds(10))));
        Assert.DoesNotContain("Syntax", Assert.IsType<string>(await second.WaitAsync(TimeSpan.FromSeconds(10))));
        Assert.Equal(new[] { "@@@", "const x = 1;" }, checkedSources);
    }

    [Fact]
    public async Task SuccessfulPlanWriteStillRaisesPlanWrittenAfterSyntaxFeedback()
    {
        var path = Path.Combine(_folder, ".agents", "plans", "plan.js");
        var gate = new ModeGate(_folder) { Mode = AgentMode.Plan };
        var invoker = Invoker(budget: 1, gate: gate);
        string? written = null;
        invoker.PlanWritten += p => written = p;
        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(WriteTool.Create(),
            Args("Write", path, "", "@@@")), CancellationToken.None));
        Assert.Contains("ERROR", result);
        Assert.Equal(path, written);
    }

    [Fact]
    public async Task FailedPlanEditNeverRaisesPlanWrittenEvenWhenErrorPrefixIsTruncated()
    {
        var path = Path.Combine(_folder, ".agents", "plans", "plan.js");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string initial = "const x = 1;";
        await File.WriteAllTextAsync(path, initial);
        var checker = new RecordingChecker();
        var gate = new ModeGate(_folder) { Mode = AgentMode.Plan };
        var invoker = Invoker(checker, budget: 1, gate: gate);
        bool planWritten = false;
        invoker.PlanWritten += _ => planWritten = true;

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(EditTool.Create(),
            Args("Edit", path, "does not match", "@@@")), CancellationToken.None));

        Assert.StartsWith("e\n[output truncated:", result);
        Assert.StartsWith("error:", await File.ReadAllTextAsync(Path.Combine(_folder, "session.spill", "edit.txt")));
        Assert.False(planWritten);
        Assert.Equal(initial, await File.ReadAllTextAsync(path));
        Assert.Equal(0, checker.SupportChecks);
        Assert.Empty(checker.CheckedPaths);
        Assert.DoesNotContain("Syntax", result);
    }

    private static HookProcessOutput HookOutput(object value) =>
        new(0, JsonSerializer.Serialize(value), "", false, TimeSpan.Zero);

    private static HookRunner Hooks(IHookProcessExecutor executor, string tool, bool post = true) => new(
        new HookSettings(
            PreToolUse: [new(Matcher: tool, Hooks: [new(Command: "pre")])],
            PostToolUse: post ? [new(Matcher: tool, Hooks: [new(Command: "post")])] : null), executor);

    private sealed class MockHooks(Func<string, string, HookProcessOutput> run) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload,
            int? timeoutSeconds, CancellationToken cancellationToken = default) => Task.FromResult(run(command, stdinPayload));
    }

    private sealed class RecordingChecker(Func<string, Task<IReadOnlyList<SyntaxDiagnostic>>>? check = null) : ISyntaxChecker
    {
        private readonly SyntaxChecker _inner = new();
        public List<string> CheckedPaths { get; } = [];
        public int SupportChecks { get; private set; }
        public bool SupportsPath(string filePath)
        {
            SupportChecks++;
            return _inner.SupportsPath(filePath);
        }
        public Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath, CancellationToken cancellationToken = default)
        {
            CheckedPaths.Add(filePath);
            return check != null ? check(filePath) : _inner.CheckAsync(filePath, cancellationToken);
        }
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
