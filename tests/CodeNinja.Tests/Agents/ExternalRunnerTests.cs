using System.Diagnostics;
using CodeNinja.Agents;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// <see cref="ExternalRunner"/> against fake <c>claude</c>/<c>agy</c>/<c>codex</c>/<c>opencode</c> scripts; the real CLIs
/// are never started. The codex and opencode fakes replay output captured from the real CLIs (one-word prompts, a tool
/// call, an unknown model), pinned under <c>Agents/Fixtures</c>.
/// </summary>
public sealed class ExternalRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-runner-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ArgsFile => Path.Combine(_root, "args");

    /// <summary>A bash script that records its arguments (NUL-separated) and runs <paramref name="body"/>.</summary>
    private string Fake(string body)
    {
        string path = Path.Combine(_root, "fake-" + Guid.NewGuid().ToString("N"));
        return TestScripts.WriteExecutable(path, $"#!/usr/bin/env bash\nprintf '%s\\0' \"$@\" > {ShellQuote.Quote(ArgsFile)}\n{body}\n");
    }

    private ExternalRunRequest Request(string runner, string executable, bool edit = false, string? resumeId = null) =>
        new(runner, executable, "task", edit, _root, ResumeId: resumeId);

    private const string Denied = "CronCreate,CronDelete,CronList,ScheduleWakeup,RemoteTrigger,EnterWorktree,ExitWorktree";

    [Theory]
    [InlineData("claude", false, null, null, null, null, "task",
        new[] { "-p", "task", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan", "--disallowed-tools", Denied })]
    [InlineData("claude", true, "s1", "haiku", "low", "BODY", "task",
        new[] { "-p", "task", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions",
            "--append-system-prompt", "BODY", "--disallowed-tools", Denied, "--resume", "s1", "--model", "haiku", "--effort", "low" })]
    [InlineData("agy", false, null, null, null, "BODY", "task",
        new[] { "-p", "BODY\n\ntask", "--output-format", "stream-json", "--mode", "plan" })]
    [InlineData("agy", true, "c1", "gemini", null, "BODY", "task",
        new[] { "-p", "task", "--output-format", "stream-json", "--dangerously-skip-permissions", "--conversation", "c1",
            "--model", "gemini" })]
    [InlineData("claude", false, null, null, null, null, "- item",
        new[] { "-p", " - item", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan", "--disallowed-tools", Denied })]
    [InlineData("claude", true, null, "O'Brien", null, "A \"quote\" & $HOME\nC:\\two words\\", "*",
        new[] { "-p", "*", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions",
            "--append-system-prompt", "A \"quote\" & $HOME\nC:\\two words\\", "--disallowed-tools", Denied, "--model", "O'Brien" })]
    public async Task Arguments_MapModesModelEffortBodyAndResume(string runner, bool edit, string? resumeId, string? model,
        string? effort, string? body, string prompt, string[] expected)
    {
        var request = Request(runner, Fake("exit 0"), edit, resumeId) with
            { Model = model, Effort = effort, SystemPrompt = body, Prompt = prompt };

        await ExternalRunner.RunAsync(request, () => { }, CancellationToken.None);

        Assert.Equal(expected, File.ReadAllText(ArgsFile).Split('\0')[..^1]);
    }

    /// <summary>
    /// claude gets the type's allow-list as one <c>--tools</c> argument (names verbatim, in order, without MCP names and
    /// names that hold a <c>,</c> or whitespace), the fixed deny list on every run, plus <c>mcp__*</c> when the list names
    /// no MCP tool, and the session's <c>--name</c>, in the documented order.
    /// </summary>
    [Theory]
    [InlineData(null, null, false, new[] { "--disallowed-tools", Denied })]
    [InlineData(new[] { "Read", "Grep" }, null, false, new[] { "--tools", "Read,Grep", "--disallowed-tools", Denied + ",mcp__*" })]
    [InlineData(new string[0], null, false, new[] { "--tools", "", "--disallowed-tools", Denied + ",mcp__*" })]
    [InlineData(new[] { "Read", "mcp__tavily__search" }, null, false, new[] { "--tools", "Read", "--disallowed-tools", Denied })]
    [InlineData(new[] { "Read", "Bash(git *)", "a,b", "Tab\tbed", "Edit" }, null, false,
        new[] { "--tools", "Read,Edit", "--disallowed-tools", Denied + ",mcp__*" })]
    [InlineData(new[] { "Grep", "Read" }, "CodeNinja s.1: look", false,
        new[] { "--name", "CodeNinja s.1: look", "--tools", "Grep,Read", "--disallowed-tools", Denied + ",mcp__*" })]
    [InlineData(new[] { "Read" }, "CodeNinja s.1: look", true,
        new[] { "--append-system-prompt", "BODY", "--name", "CodeNinja s.1: look", "--tools", "Read", "--disallowed-tools",
            Denied + ",mcp__*", "--resume", "s1", "--model", "haiku", "--effort", "low" })]
    public async Task ClaudeArguments_PassTheAllowListTheDenyListAndTheSessionName(string[]? tools, string? name, bool full,
        string[] expectedAfterMode)
    {
        var request = Request("claude", Fake("exit 0"), resumeId: full ? "s1" : null) with { Tools = tools, SessionName = name };
        if (full)
        {
            request = request with { Model = "haiku", Effort = "low", SystemPrompt = "BODY" };
        }

        await ExternalRunner.RunAsync(request, () => { }, CancellationToken.None);

        Assert.Equal(["-p", "task", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan", .. expectedAfterMode],
            File.ReadAllText(ArgsFile).Split('\0')[..^1]);
    }

    /// <summary>In edit mode the allow-list and the deny list follow the no-approval flag as in plan mode.</summary>
    [Fact]
    public async Task ClaudeArguments_InEditMode_PassTheAllowListAndTheDenyList()
    {
        var request = Request("claude", Fake("exit 0"), edit: true) with { Tools = ["Read"] };

        await ExternalRunner.RunAsync(request, () => { }, CancellationToken.None);

        Assert.Equal(["-p", "task", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions",
            "--tools", "Read", "--disallowed-tools", Denied + ",mcp__*"], File.ReadAllText(ArgsFile).Split('\0')[..^1]);
    }

    /// <summary>agy, codex and opencode ignore the allow-list and the session name: their arguments do not change.</summary>
    [Theory]
    [InlineData("agy")]
    [InlineData("codex")]
    [InlineData("opencode")]
    public async Task OtherRunners_IgnoreTheAllowListAndTheSessionName(string runner)
    {
        var plain = Request(runner, Fake("exit 0"), resumeId: "s1") with { Model = "m", SystemPrompt = "BODY" };
        await ExternalRunner.RunAsync(plain, () => { }, CancellationToken.None);
        string expected = File.ReadAllText(ArgsFile);

        await ExternalRunner.RunAsync(plain with { Tools = ["Read"], SessionName = "CodeNinja s.1: d" }, () => { }, CancellationToken.None);

        Assert.Equal(expected, File.ReadAllText(ArgsFile));
    }

    [Fact]
    public void StreamParser_DoesNotCopyLargeToolEventsAndRetainsOnlyTheResultText()
    {
        var parser = new ExternalRunner.StreamParser("codex");
        var line = $$$"""{"type":"item.completed","item":{"type":"command_execution","output":"{{{new string('x', 128_000)}}}"}}""";
        parser.Read("""{"type":"thread.started","thread_id":"s1"}""");
        parser.Read(line); // Warm JsonDocument's pooled buffers.
        int calls = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; ++i) calls += parser.Read(line);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(16, calls);
        Assert.True(allocated < 1_000_000, $"Allocated {allocated:N0} bytes for 16 tool events.");
        parser.Read("""{"type":"item.completed","item":{"type":"agent_message","text":"done"}}""");
        parser.Read("""{"type":"turn.completed"}""");
        Assert.Equal(new ExternalRunResult(true, "done", "s1"), parser.Finish(0));
    }

    [Theory]
    [InlineData("claude", """
        echo '{"type":"system","subtype":"init","session_id":"s1"}'
        echo 'not json'
        echo '{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read"},{"type":"tool_use","name":"Grep"}]}}'
        echo '{"type":"assistant","message":{"content":[{"type":"text","text":"done"}]}}'
        echo '{"type":"result","subtype":"success","is_error":false,"result":"the answer","session_id":"s1"}'
        """, 2, "the answer", "s1")]
    [InlineData("agy", """
        echo '{"event":"init","conversation_id":"c1"}'
        echo '{"event":"step_update","step_update":{"state":"DONE","step_type":"user_input"}}'
        echo '{"event":"step_update","step_update":{"state":"ACTIVE","step_type":"tool"}}'
        echo '{"event":"step_update","step_update":{"state":"DONE","step_type":"tool"}}'
        echo '{"event":"step_update","step_update":{"state":"DONE","step_type":"agent_response","text_delta":"x"}}'
        echo '{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"OK\n"}}'
        """, 1, "OK\n", "c1")]
    public async Task Success_CountsToolCalls_AndReturnsTheResultWithItsSession(string runner, string script, int toolCalls,
        string text, string session)
    {
        int calls = 0;

        var result = await ExternalRunner.RunAsync(Request(runner, Fake(script)), () => calls++, CancellationToken.None);

        Assert.Equal(new ExternalRunResult(true, text, session), result);
        Assert.Equal(toolCalls, calls);
    }

    /// <summary><paramref name="relayed"/> is the CLI's own text the failure carries; null where the text is CodeNinja's.</summary>
    [Theory]
    [InlineData("claude", """echo '{"type":"result","subtype":"success","is_error":true,"result":"API Error: 529\nmore"}'""", "API Error: 529")]
    [InlineData("claude", """echo '{"type":"result","subtype":"error_max_turns","is_error":false}'""", "error_max_turns")]
    [InlineData("agy", """echo '{"event":"result","result":{"status":"FAILED","response":""}}'""", "FAILED")]
    [InlineData("claude", """echo '{"type":"result","subtype":"success","is_error":true,"result":""}'""", null)]
    [InlineData("agy", "echo 'first problem' >&2\necho 'not signed in' >&2\nexit 3", "not signed in")]
    [InlineData("claude", null, null)]
    public async Task AReportedFailure_IsAFailedResult_NotAnException(string runner, string? script, string? relayed)
    {
        string executable = script is null ? Path.Combine(_root, "removed") : Fake(script);

        var result = await ExternalRunner.RunAsync(Request(runner, executable), () => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Text);
        Assert.DoesNotContain("\n", result.Text);
        if (relayed is not null) Assert.Contains(relayed, result.Text);
    }

    [Fact]
    public async Task Cancellation_KillsTheProcessTree()
    {
        string pidFile = Path.Combine(_root, "child.pid");
        // MSYS PIDs aren't Win32 PIDs. Keep the child in Bash (no MSYS exec),
        // and publish its native PID atomically before canceling the tree.
        string child = OperatingSystem.IsWindows()
            ? "coproc { read -r -t 60; }; cat /proc/$COPROC_PID/winpid > child.tmp"
            : "sleep 60 & echo $! > child.tmp";
        string fake = Fake($"{child}\nmv child.tmp child.pid\nwait");
        using var cts = new CancellationTokenSource();

        var run = ExternalRunner.RunAsync(Request("claude", fake), () => { }, cts.Token);
        Process? descendant = null;
        try
        {
            for (int i = 0; i < 100 && !File.Exists(pidFile); i++) await Task.Delay(50);
            descendant = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile).Trim()));
            Assert.False(descendant.HasExited);
        }
        finally
        {
            using (descendant)
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));
                if (descendant is not null) await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    /// <summary>The pinned output of a real <paramref name="runner"/> run: <c>success</c>, <c>tools</c>, <c>failure</c> or <c>resume</c>.</summary>
    internal static string Fixture(string runner, string kind) =>
        Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", runner, kind + ".jsonl");

    /// <summary>A fake that replays the <paramref name="kind"/> fixture of <paramref name="runner"/> and exits as the real CLI did.</summary>
    private string Replay(string runner, string kind) => Fake($"cat {ShellQuote.Quote(Fixture(runner, kind))}\nexit {(kind == "failure" ? 1 : 0)}");

    [Theory]
    [InlineData("codex", false, null, null, null, null, "task",
        new[] { "exec", "--json", "--skip-git-repo-check", "-c", "sandbox_mode=\"read-only\"", "task" })]
    [InlineData("codex", true, null, "gpt-x", "high", "BODY", "task",
        new[] { "exec", "--json", "--skip-git-repo-check", "-m", "gpt-x", "-c", "model_reasoning_effort=high",
            "--dangerously-bypass-approvals-and-sandbox", "BODY\n\ntask" })]
    [InlineData("codex", false, "t1", "gpt-x", "low", "BODY", "add tests",
        new[] { "exec", "resume", "t1", "--json", "--skip-git-repo-check", "-m", "gpt-x", "-c", "model_reasoning_effort=low",
            "-c", "sandbox_mode=\"read-only\"", "add tests" })]
    [InlineData("codex", false, null, null, "high", null, "- item",
        new[] { "exec", "--json", "--skip-git-repo-check", "-c", "model_reasoning_effort=high", "-c", "sandbox_mode=\"read-only\"", " - item" })]
    [InlineData("opencode", false, null, null, null, null, "task",
        new[] { "run", "--format", "json", "--agent", "plan", "task" })]
    [InlineData("opencode", true, null, "fireworks-ai/x", "high", "BODY", "task",
        new[] { "run", "--format", "json", "--model=fireworks-ai/x#high", "--auto", "BODY\n\ntask" })]
    [InlineData("opencode", false, null, "fireworks-ai/x", null, null, "task",
        new[] { "run", "--format", "json", "--model=fireworks-ai/x", "--agent", "plan", "task" })]
    [InlineData("opencode", false, null, null, "high", null, "task",
        new[] { "run", "--format", "json", "--agent", "plan", "task" })]
    [InlineData("opencode", false, null, "--auto", null, null, "task",
        new[] { "run", "--format", "json", "--model=--auto", "--agent", "plan", "task" })]
    [InlineData("opencode", true, "ses_1", "fireworks-ai/x", "high", "BODY", "- fix it",
        new[] { "run", "--format", "json", "--session", "ses_1", "--model=fireworks-ai/x#high", "--auto", " - fix it" })]
    public async Task CodexAndOpencodeArguments_MapModesModelEffortBodyAndContinuation(string runner, bool edit, string? resumeId,
        string? model, string? effort, string? body, string prompt, string[] expected)
    {
        var request = Request(runner, Fake("exit 0"), edit, resumeId) with
            { Model = model, Effort = effort, SystemPrompt = body, Prompt = prompt };

        await ExternalRunner.RunAsync(request, () => { }, CancellationToken.None);

        Assert.Equal(expected, File.ReadAllText(ArgsFile).Split('\0')[..^1]);
    }

    /// <summary>
    /// The captured runs: the answer is the last <c>agent_message</c> (codex) or the text of the last message with text
    /// (opencode); a finished tool item is one call, and codex's earlier <c>item.started</c> is not.
    /// </summary>
    [Theory]
    [InlineData("codex", "success", 0, "Hi! What would you like to work on?", "01a15f6c-a882-79d2-87a6-57720b3320e6")]
    [InlineData("codex", "tools", 1, "`note.txt` contains:\n\n```text\nhello\n```", "01a15f6c-dc46-7760-b882-d69b8a96b474")]
    [InlineData("codex", "resume", 0, "Bye!", "01a15f6c-a882-79d2-87a6-57720b3320e6")]
    [InlineData("opencode", "success", 0,
        "Hi! I'm in Plan mode, so I can explore and discuss but won't modify any files yet.\n\nWhat would you like to work on?",
        "ses_ea0927d7dffeLIRWOoFB56RP77")]
    [InlineData("opencode", "tools", 2,
        "`note.txt` contains a single line:\n\n```\nhello\n```\n\nIt's at `/tmp/cn-fixtures/work/note.txt`. Nothing else in it. Want me to do something with it?",
        "ses_ea09261c3ffeHIcr4QGBLHS50x")]
    [InlineData("opencode", "resume", 0, "Goodbye! Feel free to come back whenever you'd like to plan something. 👋",
        "ses_ea0927d7dffeLIRWOoFB56RP77")]
    public async Task CapturedSuccess_CountsFinishedToolItems_AndReturnsTheLastAnswerWithItsSession(string runner, string kind,
        int toolCalls, string text, string session)
    {
        int calls = 0;

        var result = await ExternalRunner.RunAsync(Request(runner, Replay(runner, kind)), () => calls++, CancellationToken.None);

        Assert.Equal(new ExternalRunResult(true, text, session), result);
        Assert.Equal(toolCalls, calls);
    }

    /// <summary>
    /// The captured unknown-model runs: codex's <c>turn.failed</c> message (its warning item is no tool call), and
    /// opencode's <c>error</c> event, each as one line.
    /// </summary>
    [Theory]
    [InlineData("codex", "The 'no-such-model' model is not supported when using Codex with a ChatGPT account.",
        "01a15f6d-1588-79a0-9fa6-bd0727552131")]
    [InlineData("opencode", "Model unavailable: fireworks-ai/no-such-model", "ses_ea0923f51ffeddAKnNSPj3uYLJ")]
    public async Task CapturedUnknownModel_IsAFailedResult_WithTheCliMessage_AndNoToolCall(string runner, string relayed, string session)
    {
        int calls = 0;

        var result = await ExternalRunner.RunAsync(Request(runner, Replay(runner, "failure")), () => calls++, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains(relayed, result.Text);
        Assert.DoesNotContain("\n", result.Text);
        Assert.Equal(session, result.SessionId);
        Assert.Equal(0, calls);
    }

    /// <summary>The outcomes the captures do not show: a stream that ends without an answer is a failure, never a success.</summary>
    [Theory]
    [InlineData("codex", """
        echo '{"type":"thread.started","thread_id":"t1"}'
        echo '{"type":"error","message":"stream disconnected before completion"}'
        exit 1
        """, "stream disconnected before completion")]
    [InlineData("codex", """
        echo '{"type":"thread.started","thread_id":"t1"}'
        echo '{"type":"item.completed","item":{"id":"item_0","type":"reasoning","text":"thinking"}}'
        echo '{"type":"turn.completed","usage":{}}'
        """, "codex reported")]
    [InlineData("opencode", """
        echo '{"type":"step_start","sessionID":"s1","part":{"messageID":"m1","type":"step-start"}}'
        exit 0
        """, "opencode reported")]
    [InlineData("opencode", """
        echo '{"type":"text","sessionID":"s1","part":{"id":"p1","messageID":"m1","type":"text","text":"partial"}}'
        echo 'session lost' >&2
        exit 2
        """, "opencode exited with code 2: session lost")]
    public async Task NoAnswer_IsAFailedResult_NotAnException(string runner, string script, string relayed)
    {
        var result = await ExternalRunner.RunAsync(Request(runner, Fake(script)), () => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains(relayed, result.Text);
        Assert.DoesNotContain("\n", result.Text);
    }

    [Theory]
    [InlineData("claude", """{"type":"result","session_id":"s1","subtype":"success"}""")]
    [InlineData("agy", """{"event":"result","result":{"conversation_id":"s1","status":"SUCCESS","response":" \n"}}""")]
    [InlineData("codex", """
        {"type":"thread.started","thread_id":"s1"}
        {"type":"item.completed","item":{"type":"agent_message","text":""}}
        {"type":"turn.completed"}
        """)]
    [InlineData("opencode", """
        {"type":"text","sessionID":"s1","part":{"id":"a","messageID":"m1","text":"draft"}}
        {"type":"text","sessionID":"s1","part":{"id":"a","messageID":"m1","text":""}}
        """)]
    [InlineData("opencode", """
        {"type":"text","sessionID":"s1","part":{"id":"a","messageID":"m1","text":"draft"}}
        {"type":"text","sessionID":"s1","part":{"id":"b","messageID":"m2","text":""}}
        """)]
    public void SuccessfulCompletion_WithoutFinalText_FailsAndKeepsTheSession(string runner, string events)
    {
        var parser = new ExternalRunner.StreamParser(runner);
        foreach (var line in events.Split('\n'))
        {
            parser.Read(line);
        }

        Assert.Equal(new ExternalRunResult(false, $"{runner} reported no answer", "s1"), parser.Finish(0));
    }

    [Fact]
    public async Task Opencode_ConcatenatesTheLastMessagesTextParts_AndAPartReportedAgainReplacesItsText()
    {
        string script = """
            echo '{"type":"text","sessionID":"s1","part":{"id":"a","messageID":"m1","type":"text","text":"earlier message"}}'
            echo '{"type":"tool_use","sessionID":"s1","part":{"messageID":"m1","type":"tool","state":{"status":"error"}}}'
            echo '{"type":"tool_use","sessionID":"s1","part":{"messageID":"m1","type":"tool","state":{"status":"running"}}}'
            echo '{"type":"text","sessionID":"s1","part":{"id":"b","messageID":"m2","type":"text","text":"one "}}'
            echo '{"type":"text","sessionID":"s1","part":{"id":"c","messageID":"m2","type":"text","text":"two"}}'
            echo '{"type":"text","sessionID":"s1","part":{"id":"b","messageID":"m2","type":"text","text":"ONE "}}'
            """;
        int calls = 0;

        var result = await ExternalRunner.RunAsync(Request("opencode", Fake(script)), () => calls++, CancellationToken.None);

        Assert.Equal(new ExternalRunResult(true, "ONE two", "s1"), result);
        // A failed tool call is a call; one still running is not.
        Assert.Equal(1, calls);
    }

    /// <summary>
    /// An interactive claude child's arguments: the print-mode flags without <c>-p</c>, <c>--output-format</c>,
    /// <c>--verbose</c> or the prompt, behind <c>--session-id</c> (or <c>--resume</c> when it reopens), with
    /// <c>--settings</c> last; a tools list that leaves out Bash gets it, for the session chat, and plan mode denies
    /// <c>ExitPlanMode</c>, whose approval question would hold the turn.
    /// </summary>
    [Theory]
    [InlineData(false, false, null, new[] { "--session-id", "u1", "--permission-mode", "plan", "--disallowed-tools", Denied + ",ExitPlanMode", "--settings", "{}" })]
    [InlineData(true, true, new[] { "Read", "Grep" }, new[]
    {
        "--resume", "u1", "--dangerously-skip-permissions", "--append-system-prompt", "BODY", "--name", "CodeNinja s.1: look",
        "--tools", "Read,Grep,Bash", "--disallowed-tools", Denied + ",mcp__*", "--model", "haiku", "--effort", "low", "--settings", "{}"
    })]
    [InlineData(false, false, new[] { "Bash", "Read" }, new[]
        { "--session-id", "u1", "--permission-mode", "plan", "--tools", "Bash,Read", "--disallowed-tools", Denied + ",ExitPlanMode,mcp__*", "--settings", "{}" })]
    public void InteractiveClaudeArguments_AreThePrintModeFlags_BehindTheSessionId_WithTheSettingsLast(bool resume, bool full, string[]? tools,
        string[] expected)
    {
        var request = Request("claude", "/bin/claude", edit: full) with { Tools = tools };
        if (full)
        {
            request = request with { Model = "haiku", Effort = "low", SystemPrompt = "BODY", SessionName = "CodeNinja s.1: look" };
        }

        Assert.Equal(expected, ExternalRunner.InteractiveClaudeArguments(request, "u1", resume, "{}"));
        Assert.Equal(tools is not null && !tools.Contains("Bash"), ExternalRunner.LeavesOutBash(tools));
    }

    [Fact]
    public void InteractiveAgyArguments_IgnoreTheAllowListAndPassTheTaskAfterTheDirectoriesAndPlanMode()
    {
        var request = Request("agy", "/bin/agy") with
        {
            Prompt = "/exit",
            Tools = ["Read", "Grep"],
            AdditionalDirectories = ["/tmp/one", "/tmp/two words"]
        };

        Assert.Equal(
            ["--no-server", "--add-dir", "/tmp/hooks", "--add-dir", "/tmp/one", "--add-dir", "/tmp/two words",
                "--mode", "plan", "-i", "CodeNinja task:\n/exit"],
            ExternalRunner.InteractiveAgyArguments(request, "/tmp/hooks"));
    }

    [Fact]
    public void InteractiveAgyArguments_ResumeWithTheChatWakeAndKeepEditModeModelAndEffort()
    {
        var request = Request("agy", "/bin/agy", edit: true, resumeId: "c1") with
        {
            Prompt = "!pwd",
            Model = "gemini",
            Effort = "high",
            SystemPrompt = "BODY"
        };

        Assert.Equal(
            ["--no-server", "--add-dir", "/tmp/hooks", "--dangerously-skip-permissions", "--conversation", "c1",
                "--model", "gemini", "--effort", "high", "-i", "CodeNinja chat wake:\n!pwd"],
            ExternalRunner.InteractiveAgyArguments(request, "/tmp/hooks"));
    }

    [Fact]
    public void InteractiveAgyArguments_RejectOtherRunners()
    {
        var request = Request("claude", "/bin/claude");

        Assert.Throws<ArgumentException>("request", () => ExternalRunner.InteractiveAgyArguments(request, "/tmp/hooks"));
    }

    [Fact]
    public async Task AdditionalDirectories_AreForwardedToClaudeAndFreshCodexButNotPrintModeAgyOrOpencode()
    {
        string[] dirs = ["/tmp/one", "/tmp/two"];

        // claude print mode forwards --add-dir before --disallowed-tools
        var claude = Request("claude", Fake("exit 0"), edit: true) with { AdditionalDirectories = dirs };
        await ExternalRunner.RunAsync(claude, () => { }, CancellationToken.None);
        Assert.Equal(
            ["-p", "task", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions",
                "--add-dir", "/tmp/one", "--add-dir", "/tmp/two", "--disallowed-tools", Denied],
            File.ReadAllText(ArgsFile).Split('\0')[..^1]);

        // interactive claude also forwards --add-dir before --disallowed-tools
        Assert.Equal(
            ["--session-id", "u1", "--dangerously-skip-permissions",
                "--add-dir", "/tmp/one", "--add-dir", "/tmp/two", "--disallowed-tools", Denied, "--settings", "{}"],
            ExternalRunner.InteractiveClaudeArguments(claude, "u1", resume: false, "{}"));

        // codex fresh run forwards --add-dir; codex exec resume does not accept --add-dir
        var codexFresh = Request("codex", Fake("exit 0"), edit: true) with { AdditionalDirectories = dirs };
        await ExternalRunner.RunAsync(codexFresh, () => { }, CancellationToken.None);
        Assert.Equal(
            ["exec", "--json", "--skip-git-repo-check", "--add-dir", "/tmp/one", "--add-dir", "/tmp/two",
                "--dangerously-bypass-approvals-and-sandbox", "task"],
            File.ReadAllText(ArgsFile).Split('\0')[..^1]);

        var codexResume = codexFresh with { ResumeId = "thread-1" };
        await ExternalRunner.RunAsync(codexResume, () => { }, CancellationToken.None);
        Assert.Equal(
            ["exec", "resume", "thread-1", "--json", "--skip-git-repo-check",
                "--dangerously-bypass-approvals-and-sandbox", "task"],
            File.ReadAllText(ArgsFile).Split('\0')[..^1]);

        // agy -p and opencode ignore AdditionalDirectories
        foreach (string runner in new[] { "agy", "opencode" })
        {
            var plain = Request(runner, Fake("exit 0"), edit: true);
            await ExternalRunner.RunAsync(plain, () => { }, CancellationToken.None);
            string expected = File.ReadAllText(ArgsFile);
            await ExternalRunner.RunAsync(plain with { AdditionalDirectories = dirs }, () => { }, CancellationToken.None);
            Assert.Equal(expected, File.ReadAllText(ArgsFile));
        }
    }
}
