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

    private string ArgsFile => Path.Combine(_root, "args");

    /// <summary>A bash script that records its arguments (NUL-separated) and runs <paramref name="body"/>.</summary>
    private string Fake(string body)
    {
        string path = Path.Combine(_root, "fake-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, $"#!/usr/bin/env bash\nprintf '%s\\0' \"$@\" > '{ArgsFile}'\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private ExternalRunRequest Request(string runner, string executable, bool edit = false, string? resumeId = null) =>
        new(runner, executable, "task", edit, _root, ResumeId: resumeId);

    [Theory]
    [InlineData("claude", false, null, null, null, null, "task",
        new[] { "-p", "task", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan" })]
    [InlineData("claude", true, "s1", "haiku", "low", "BODY", "task",
        new[] { "-p", "task", "--output-format", "stream-json", "--verbose", "--dangerously-skip-permissions",
            "--append-system-prompt", "BODY", "--resume", "s1", "--model", "haiku", "--effort", "low" })]
    [InlineData("agy", false, null, null, null, "BODY", "task",
        new[] { "-p", "BODY\n\ntask", "--output-format", "stream-json", "--mode", "plan" })]
    [InlineData("agy", true, "c1", "gemini", null, "BODY", "task",
        new[] { "-p", "task", "--output-format", "stream-json", "--dangerously-skip-permissions", "--conversation", "c1",
            "--model", "gemini" })]
    [InlineData("claude", false, null, null, null, null, "- item",
        new[] { "-p", " - item", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan" })]
    public async Task Arguments_MapModesModelEffortBodyAndResume(string runner, bool edit, string? resumeId, string? model,
        string? effort, string? body, string prompt, string[] expected)
    {
        var request = Request(runner, Fake("exit 0"), edit, resumeId) with
            { Model = model, Effort = effort, SystemPrompt = body, Prompt = prompt };

        await ExternalRunner.RunAsync(request, () => { }, CancellationToken.None);

        Assert.Equal(expected, File.ReadAllText(ArgsFile).Split('\0')[..^1]);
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
}
