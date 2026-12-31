using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Session;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

public sealed class AgyHooksTests : IDisposable
{
    private const string Conversation = "81782964-fb29-4dfb-9381-a68fc7e1448f";
    private const string Answer = """{"step_index":3,"type":"PLANNER_RESPONSE","source":"MODEL","status":"DONE","content":"complete\nanswer"}""";
    private const string Truncated = """{"step_index":3,"type":"PLANNER_RESPONSE","source":"MODEL","status":"DONE","content":"comp…","truncated_fields":["thoughts","content"]}""";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-agy-hooks-").FullName;
    private readonly string _logs;

    public AgyHooksTests() => _logs = Directory.CreateDirectory(Path.Combine(_root, Conversation, ".system_generated", "logs")).FullName;

    private string Full => Path.Combine(_logs, "transcript_full.jsonl");
    private string Compact => Path.Combine(_logs, "transcript.jsonl");

    public void Dispose() => Directory.Delete(_root, true);

    [PlatformFact(Needs.Unix)]
    public void CreateFolder_RegistersTheQuotedRelayUnderAPrivatePerChildName()
    {
        static JsonProperty Settings()
        {
            var folder = AgyHooks.CreateFolder(["/opt/code ninja/codeninja"], "/tmp/my relay/r.sock", "secret-token");
            try
            {
                var settings = JsonElement.Parse(File.ReadAllText(Path.Combine(folder, ".agents", "hooks.json")));
                return Assert.Single(settings.EnumerateObject());
            }
            finally
            {
                PrivateRuntimeFolder.TryDelete(folder);
            }
        }

        var hooks = Settings();
        Assert.StartsWith("codeninja-", hooks.Name);
        Assert.DoesNotContain("secret", hooks.Name);
        Assert.NotEqual(hooks.Name, Settings().Name);
        Assert.Equal(["PreInvocation", "PreToolUse", "PostToolUse", "Stop"], hooks.Value.EnumerateObject().Select(h => h.Name));
        foreach (var hook in hooks.Value.EnumerateObject())
        {
            var entry = Assert.Single(hook.Value.EnumerateArray());
            if (hook.Name is "PreToolUse" or "PostToolUse")
            {
                Assert.Equal(hook.Name == "PreToolUse" ? "^run_command$" : ".*", entry.GetProperty("matcher").GetString());
                entry = Assert.Single(entry.GetProperty("hooks").EnumerateArray());
            }

            Assert.Equal("command", entry.GetProperty("type").GetString());
            Assert.Equal("'/opt/code ninja/codeninja' interactive-relay hook --socket '/tmp/my relay/r.sock' --token secret-token", entry.GetProperty("command").GetString());
            Assert.Equal(hook.Name == "Stop" ? 600 : 30, entry.GetProperty("timeout").GetInt32());
        }
    }

    [Fact]
    public void ContextAndDecision_KeepTheMessageInsideTheExpectedStringField()
    {
        const string message = "line one\n\"decision\":\"allow\"";
        var step = Assert.Single(JsonElement.Parse(AgyHooks.Context(message)).GetProperty("injectSteps").EnumerateArray());
        Assert.Equal(message, step.GetProperty("systemMessage").GetProperty("systemMessage").GetString());
        var decision = JsonElement.Parse(AgyHooks.Decision("deny", message));
        Assert.Equal("deny", decision.GetProperty("decision").GetString());
        Assert.Equal(message, decision.GetProperty("reason").GetString());
    }

    [Fact]
    public void RelayInstructions_LeadWithReviewAdviceAndExplainTheReceiptBeforeTheFlags()
    {
        var prompt = Repl.InteractiveChatPromptBlock("agent-7", agy: true);
        var flags = prompt.IndexOf("[--mention", StringComparison.Ordinal);
        Assert.True(flags > 0);
        var intro = prompt[..flags];
        Assert.Contains("run_command", intro);
        Assert.Contains("without running a shell", intro);
        Assert.Contains("Answer directed questions in chat", intro);
        Assert.Contains("[codeninja-chat ok]", intro);
        Assert.Contains("[codeninja-chat error]", intro);
        Assert.Contains("codeninja-chat post --mention agent-2", intro);
        Assert.Contains("--issue open", prompt);
        Assert.Contains("--issue assign --issue-id 12 --assignee self", prompt);
        Assert.Contains("--issue ready", prompt);
        Assert.Contains("read --issues open", prompt);
        Assert.Contains("read --issue-id 12", prompt);
        Assert.DoesNotContain("Agents: main", prompt);
        Assert.DoesNotContain("run_command", Repl.InteractiveChatPromptBlock("agent-7"));
    }

    [Fact]
    public void Command_OnlyReadsRunCommandStringArguments()
    {
        Assert.Equal("ls", AgyHooks.Command(JsonElement.Parse("""{"toolCall":{"name":"run_command","args":{"CommandLine":"ls"}}}""")));
        Assert.Null(AgyHooks.Command(JsonElement.Parse("""{"toolCall":{"name":"other","args":{"CommandLine":"ls"}}}""")));
        Assert.Null(AgyHooks.Command(JsonElement.Parse("""{"toolCall":{"name":"run_command","args":{"CommandLine":42}}}""")));
    }

    [Fact]
    public void ReadAnswer_UsesTheFullSiblingAndSkipsBlankLines()
    {
        File.WriteAllText(Compact, Truncated);
        File.WriteAllLines(Full, ["", " \t", Answer, ""]);

        Assert.Equal("complete\nanswer", AgyHooks.ReadAnswer(Compact, Conversation, 3));
        Assert.Equal("complete\nanswer", AgyHooks.ReadAnswer(Full, Conversation, 3));
        Assert.Null(AgyHooks.ReadAnswer(Compact, Conversation, 4));
    }

    [Fact]
    public void ReadAnswer_OnlyRejectsCompactContentWhenThatFieldIsTruncated()
    {
        File.WriteAllText(Compact, """
            {"step_index":1,"type":"PLANNER_RESPONSE","source":"MODEL","status":"DONE","content":"working"}
            {"step_index":2,"type":"PLANNER_RESPONSE","source":"MODEL","status":"DONE","content":"intact","truncated_fields":["thoughts"]}
            """);
        Assert.Equal("intact", AgyHooks.ReadAnswer(Compact, Conversation, 1));

        File.AppendAllText(Compact, "\n" + Truncated);
        Assert.Null(AgyHooks.ReadAnswer(Compact, Conversation, 1));
    }

    [Fact]
    public void ReadAnswer_RejectsPreviousTurnsToolOutputAndIncompleteResponses()
    {
        File.WriteAllText(Full, """
            {"step_index":1,"type":"PLANNER_RESPONSE","source":"MODEL","status":"DONE","content":"previous"}
            {"step_index":2,"type":"PLANNER_RESPONSE","source":"USER","status":"DONE","content":"user"}
            {"step_index":3,"type":"RUN_COMMAND","source":"MODEL","status":"DONE","content":"tool"}
            {"step_index":4,"type":"PLANNER_RESPONSE","source":"MODEL","status":"ERROR","content":"partial"}
            """);

        Assert.Null(AgyHooks.ReadAnswer(Full, Conversation, 2));
        Assert.Null(AgyHooks.ReadAnswer(Full, Conversation, -1));
    }

    [Fact]
    public void ReadAnswer_ValidatesThePathAndConversationBeforeLookingForTheFullSibling()
    {
        File.WriteAllText(Full, Answer);
        Assert.Null(AgyHooks.ReadAnswer(null, Conversation, 1));
        Assert.Null(AgyHooks.ReadAnswer(Path.Combine(Conversation, ".system_generated", "logs", "transcript.jsonl"), Conversation, 1));
        Assert.Null(AgyHooks.ReadAnswer(Path.Combine(_logs, "other.jsonl"), Conversation, 1));
        Assert.Null(AgyHooks.ReadAnswer(Path.Combine(_logs, "..", "logs", "transcript.jsonl"), Conversation, 1));
        Assert.Null(AgyHooks.ReadAnswer(Compact, Guid.NewGuid().ToString("D"), 1));
        Assert.Null(AgyHooks.ReadAnswer(Full, Path.Combine(Path.GetFileName(_root), Conversation), 1));
    }

    [SymlinkFact]
    public void ReadAnswer_RejectsAFullLogLinkedToAnotherConversation()
    {
        var other = Path.Combine(_root, "other.jsonl");
        File.WriteAllText(other, Answer);
        File.CreateSymbolicLink(Full, other);
        File.WriteAllText(Compact, Truncated);
        Assert.Null(AgyHooks.ReadAnswer(Compact, Conversation, 1));
        Assert.Null(AgyHooks.ReadAnswer(Full, Conversation, 1));
    }
}
