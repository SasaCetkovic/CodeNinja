using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Hooks;

namespace CodeNinja.Tests.Hooks;

/// <summary>
///     The hook stdin JSON through its source-generated context, matchers compiled once (A12) and the HookResult
///     factories (B10).
/// </summary>
public sealed class HookRunnerSharedPartsTests
{
    /// <summary>The stdin text before HookJsonContext: reflection serialization of the same payload.</summary>
    private static string ReflectionStdin(string eventName, HookContext context, object? toolInput, object? toolResponse)
    {
        var payload = new HookStdinPayload(context.SessionId, context.TranscriptPath, context.Cwd,
            context.EffectivePermissionMode, eventName, context.ToolName, toolInput, toolResponse, context.Prompt,
            context.Source, context.StopHookActive, context.AgentId, context.AgentTranscriptPath, context.AgentType);
        var node = (JsonObject)JsonSerializer.SerializeToNode(payload, new JsonSerializerOptions())!;
        if (context.ExtraFields != null)
            foreach (var (k, v) in context.ExtraFields)
                if (!node.ContainsKey(k))
                    node[k] = JsonSerializer.SerializeToNode(v);

        return node.ToJsonString();
    }

    [Fact]
    public void FormatStdin_EveryField_IsByteIdenticalToReflection()
    {
        using var input = JsonDocument.Parse("""{"file_path":"/r/ü <b>.cs","n":[1,2.5,true,null]}""");
        var context = new HookContext("s-1", "/state/s-1.jsonl", "/r", "plan", "Edit", input.RootElement.Clone(),
            "result \"text\"\n", "prompt é", "startup", true, "s-1.1", "/state/s-1.1.jsonl",
            new Dictionary<string, object?> { ["extra"] = new { a = 1 }, ["session_id"] = "ignored", ["nil"] = null },
            "reviewer");

        var expected = ReflectionStdin("PostToolUse", context, input.RootElement.Clone(), "result \"text\"\n");

        Assert.Equal(expected, HookRunner.FormatStdin("PostToolUse", context));
    }

    [Fact]
    public void FormatStdin_MinimalContext_LeavesOutNullFields()
    {
        var context = new HookContext("s", "/t", "/c");

        Assert.Equal("""{"session_id":"s","transcript_path":"/t","cwd":"/c","permission_mode":"default","hook_event_name":"Stop"}""",
            HookRunner.FormatStdin("Stop", context));
    }

    [Fact]
    public void FormatStdin_JsonStringToolInput_IsEmbeddedAsJson()
    {
        var context = new HookContext("s", "/t", "/c", ToolName: "Bash", ToolInput: """ {"command":"ls"} """,
            ToolResponse: new Dictionary<string, object?> { ["ok"] = true });

        Assert.Equal(
            """{"session_id":"s","transcript_path":"/t","cwd":"/c","permission_mode":"default","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"},"tool_response":{"ok":true}}""",
            HookRunner.FormatStdin("PreToolUse", context));
    }

    [Theory]
    [InlineData("Bash|Edit", "edit", true)]
    [InlineData("Bash|Edit", "BashX", false)]
    [InlineData("mcp__.*", "mcp__git__log", true)]
    [InlineData("Ba.h", "Bash", true)]
    [InlineData("[", "[", true)]
    [InlineData("[", "Bash", false)]
    [InlineData("(Bash", "(bash", true)]
    [InlineData("*", "anything", true)]
    [InlineData(" ", "anything", true)]
    public void Matchers_KeepTheirSemantics_IncludingInvalidPatterns(string matcher, string tool, bool matches)
    {
        var entry = new HookMatcherEntry(matcher, [new HookCommandEntry(Command: "true")]);
        var runner = new HookRunner(new HookSettings(PreToolUse: [entry]));

        // Twice: the second lookup reuses the compiled matcher.
        Assert.Equal(matches, runner.ResolveMatchingHooks("PreToolUse", tool).Count == 1);
        Assert.Equal(matches, runner.ResolveMatchingHooks("PreToolUse", tool).Count == 1);
    }

    [Fact]
    public void Matchers_NullTarget_MatchesOnlyBlankOrStar()
    {
        var runner = new HookRunner(new HookSettings(SessionStart:
        [
            new HookMatcherEntry("startup", [new HookCommandEntry(Command: "a")]),
            new HookMatcherEntry("*", [new HookCommandEntry(Command: "b")])
        ]));

        Assert.Equal(["b"], runner.ResolveMatchingHooks("SessionStart", null).Select(h => h.Command));
    }

    [Fact]
    public void Factories_BuildTheResultsTheRunnerReturned()
    {
        var output = new HookProcessOutput(3, "out", "err", false, TimeSpan.FromSeconds(2));
        Assert.Equal(new HookResult("c", 3, null, "why", null, null, true, false, "error", TimeSpan.FromSeconds(2), "err", "out"),
            HookResult.Failed("c", output, "why"));

        var timedOut = output with { ExitCode = -1, TimedOut = true };
        Assert.Equal(new HookResult("c", -1, null, "err", null, null, true, true, "timeout", TimeSpan.FromSeconds(2), "err", "out"),
            HookResult.Failed("c", timedOut, "err"));

        Assert.Equal(new HookResult("c", 3, HookDecision.Deny, "r", "ctx", null, false, false, "blocked", TimeSpan.FromSeconds(2), "err", "out"),
            HookResult.Completed("c", output, "blocked", HookDecision.Deny, "r", "ctx"));
    }
}
