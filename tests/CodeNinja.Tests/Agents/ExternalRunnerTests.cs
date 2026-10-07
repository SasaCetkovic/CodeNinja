using System.Diagnostics;
using System.Runtime.Versioning;
using CodeNinja.Agents;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// <see cref="ExternalRunner"/> against fake <c>claude</c>/<c>agy</c> scripts; the real CLIs are never started.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ExternalRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-runner-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A bash script that records its arguments (one per line) and runs <paramref name="body"/>.</summary>
    private string Fake(string body)
    {
        string path = Path.Combine(_root, "fake-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, $"#!/usr/bin/env bash\nprintf '%s\\n' \"$@\" > '{_root}/args'\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private ExternalRunRequest Request(string runner, string executable, bool edit = false, string? resumeId = null) =>
        new(runner, executable, "task", edit, _root, ResumeId: resumeId);

    [Fact]
    public void ClaudeArguments_MapModesModelEffortBodyAndResume()
    {
        Assert.Equal(["-p", "task", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan"],
            ExternalRunner.Arguments(Request("claude", "x")));
        Assert.Equal(["-p", "task", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions",
                "--append-system-prompt", "BODY", "--resume", "s1", "--model", "haiku", "--effort", "low"],
            ExternalRunner.Arguments(Request("claude", "x", edit: true, resumeId: "s1") with
                { Model = "haiku", Effort = "low", SystemPrompt = "BODY" }));
    }

    [Fact]
    public void AgyArguments_MapModes_PrependTheBodyOnlyToTheFirstRun_AndResumeAConversation()
    {
        Assert.Equal(["-p", "BODY\n\ntask", "--output-format", "stream-json", "--mode", "plan"],
            ExternalRunner.Arguments(Request("agy", "x") with { SystemPrompt = "BODY" }));
        Assert.Equal(["-p", "task", "--output-format", "stream-json", "--dangerously-skip-permissions", "--conversation", "c1",
                "--model", "gemini"],
            ExternalRunner.Arguments(Request("agy", "x", edit: true, resumeId: "c1") with { SystemPrompt = "BODY", Model = "gemini" }));
    }

    [Fact]
    public void PromptStartingWithADash_IsNotReadAsAnOption() =>
        Assert.Equal(" - item", ExternalRunner.Arguments(Request("claude", "x") with { Prompt = "- item" })[1]);

    [Fact]
    public async Task Claude_CountsToolUseBlocks_AndReturnsTheResultWithItsSession()
    {
        string fake = Fake("""
            echo '{"type":"system","subtype":"init","session_id":"s1"}'
            echo 'not json'
            echo '{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read"},{"type":"tool_use","name":"Grep"}]}}'
            echo '{"type":"assistant","message":{"content":[{"type":"text","text":"done"}]}}'
            echo '{"type":"result","subtype":"success","is_error":false,"result":"the answer","session_id":"s1"}'
            """);
        int calls = 0;

        var result = await ExternalRunner.RunAsync(Request("claude", fake), () => calls++, CancellationToken.None);

        Assert.Equal(new ExternalRunResult(true, "the answer", "s1"), result);
        Assert.Equal(2, calls);
        Assert.Equal("task", File.ReadAllLines(Path.Combine(_root, "args"))[1]);
    }

    [Fact]
    public async Task Agy_CountsDoneToolSteps_AndReturnsTheResponse()
    {
        string fake = Fake("""
            echo '{"event":"init","conversation_id":"c1"}'
            echo '{"event":"step_update","step_update":{"state":"DONE","step_type":"user_input"}}'
            echo '{"event":"step_update","step_update":{"state":"ACTIVE","step_type":"tool"}}'
            echo '{"event":"step_update","step_update":{"state":"DONE","step_type":"tool"}}'
            echo '{"event":"step_update","step_update":{"state":"DONE","step_type":"agent_response","text_delta":"x"}}'
            echo '{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"OK\n"}}'
            """);
        int calls = 0;

        var result = await ExternalRunner.RunAsync(Request("agy", fake), () => calls++, CancellationToken.None);

        Assert.Equal(new ExternalRunResult(true, "OK\n", "c1"), result);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("claude", """{"type":"result","subtype":"success","is_error":true,"result":"API Error: 529\nmore"}""", "API Error: 529")]
    [InlineData("claude", """{"type":"result","subtype":"error_max_turns","is_error":false}""", "claude reported status error_max_turns")]
    [InlineData("agy", """{"event":"result","result":{"status":"FAILED","response":""}}""", "agy reported status FAILED")]
    [InlineData("claude", """{"type":"result","subtype":"success","is_error":true,"result":""}""", "claude reported an error")]
    public async Task AReportedFailure_IsAFailedResultWithItsFirstLine(string runner, string line, string expected)
    {
        string fake = Fake($"echo '{line}'");

        var result = await ExternalRunner.RunAsync(Request(runner, fake), () => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public async Task AnExitWithoutAResult_NamesTheExitCodeAndTheLastStderrLine()
    {
        string fake = Fake("echo 'first problem' >&2\necho 'not signed in' >&2\nexit 3");

        var result = await ExternalRunner.RunAsync(Request("agy", fake), () => { }, CancellationToken.None);

        Assert.Equal(new ExternalRunResult(false, "agy exited with code 3: not signed in", null), result);
    }

    [Fact]
    public async Task ABinaryThatCannotStart_IsAFailedResult()
    {
        var result = await ExternalRunner.RunAsync(Request("claude", Path.Combine(_root, "removed")), () => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.StartsWith("claude could not start: ", result.Text);
    }

    [Fact]
    public async Task Cancellation_KillsTheProcessTree()
    {
        string pidFile = Path.Combine(_root, "child.pid");
        string fake = Fake($"sleep 60 & echo $! > '{pidFile}'\nwait");
        using var cts = new CancellationTokenSource();

        var run = ExternalRunner.RunAsync(Request("claude", fake), () => { }, cts.Token);
        for (int i = 0; i < 100 && !File.Exists(pidFile); i++) await Task.Delay(50);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));
        int pid = int.Parse(File.ReadAllText(pidFile).Trim());
        bool alive = true;
        for (int i = 0; i < 50 && alive; i++)
        {
            try { alive = !Process.GetProcessById(pid).HasExited; }
            catch (ArgumentException) { alive = false; }
            if (alive) await Task.Delay(100);
        }
        Assert.False(alive);
    }

    [Fact]
    public void FindOnPath_FindsOnlyExecutableFiles()
    {
        string folder = Path.Combine(_root, "bin");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plain"), "");
        string path = "." + Path.PathSeparator + Path.Combine(_root, "missing-folder") + Path.PathSeparator + folder;

        Assert.Null(ExternalRunner.FindOnPath("plain", path));
        Assert.Null(ExternalRunner.FindOnPath("missing", path));
        File.SetUnixFileMode(Path.Combine(folder, "plain"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Equal(Path.Combine(folder, "plain"), ExternalRunner.FindOnPath("plain", path));
    }
}
