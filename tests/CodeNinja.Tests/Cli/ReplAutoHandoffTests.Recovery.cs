using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplAutoHandoffTests
{
    private const string Chat = Profile.ChatCompletionsProtocol;
    private const string Responses = Profile.ResponsesProtocol;
    private const string Anthropic = Profile.AnthropicProtocol;
    private string Marker => Path.Combine(Project, "marker.txt");

    private static string ChatStream(params string[] chunks) => string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";

    // Same script through all three real SSE parsers and the full FICC -> repair -> diagnostics pipeline.
    private string Stream(string protocol, string kind)
    {
        var input = new { file_path = Marker, content = "committed" };
        return (protocol, kind) switch
        {
            (_, "marker") => Stream(protocol, "reasoning").Replace("private thought", "<tool_call>private thought", StringComparison.Ordinal),
            (Chat, "doneOnly") => ChatStream(),
            (Chat, "write") => ChatStream(ToolCall("saved", "Write", input), Usage(10)),
            (Chat, "placeholder") => ChatStream("""{"choices":[{"delta":{"refusal":""}}]}""", ToolCall("saved", "Write", input)),
            (Chat, "max_tokens" or "max_output_tokens" or "model_context_window_exceeded" or "REFUSAL") =>
                ChatStream(FakeChatSse.ToolCall("Write", input, "partial", kind)),
            (Chat, "child") => ChatStream(ToolCall("child", "Agent", new { description = "delegate", prompt = "inspect" })),
            (Responses, "write") => ResponsesFixtures.Events(ResponsesFixtures.Created,
                TestJson.Serialize(new { type = "response.output_item.done", item = new { type = "function_call", call_id = "saved", name = "Write", arguments = TestJson.Serialize(input) } }),
                ResponsesFixtures.Completed()),
            (Anthropic, "write") => AnthropicFixtures.Events(AnthropicFixtures.Start,
                TestJson.Serialize(new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "saved", name = "Write", input } }),
                """{"type":"content_block_stop","index":0}""", AnthropicFixtures.MessageDelta("tool_use"), AnthropicFixtures.Stop),
            (Chat, "reasoning") => ChatStream(FakeChatSse.Reasoning("private thought"), """{"choices":[{"finish_reason":"stop"}]}""", Usage(10)),
            (Responses, "reasoning") => ResponsesFixtures.Events(ResponsesFixtures.Created,
                """{"type":"response.reasoning_summary_text.delta","delta":"private thought"}""",
                """{"type":"response.output_item.done","item":{"type":"reasoning","encrypted_content":"private proof"}}""", ResponsesFixtures.Completed()),
            (Anthropic, "reasoning") => AnthropicFixtures.Events(AnthropicFixtures.Start,
                """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"private thought"}}""",
                """{"type":"content_block_stop","index":0}""", AnthropicFixtures.MessageDelta("end_turn"), AnthropicFixtures.Stop),
            (Chat, "overflow") => ChatStream("""{"error":{"code":"context_length_exceeded","message":"body-private"}}"""),
            (Responses, "overflow") => ResponsesFixtures.Events("""{"type":"response.failed","response":{"error":{"code":"context_length_exceeded","message":"body-private"}}}"""),
            (Responses, "invalidPrompt") => ResponsesFixtures.Events(ResponsesFixtures.Created, ResponsesFixtures.InvalidPrompt),
            (Anthropic, "overflow") => AnthropicFixtures.Events("""{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: body-private"}}"""),
            (Chat, "refusal") => ChatStream("""{"choices":[{"delta":{"refusal":"no"}}]}""", """{"choices":[{"finish_reason":"stop"}]}"""),
            (Responses, "refusal") => ResponsesFixtures.Events("""{"type":"response.refusal.delta","delta":"no"}""", ResponsesFixtures.Completed()),
            (Responses, "refusalItem") => ResponsesFixtures.Events("""{"type":"response.output_item.done","item":{"type":"message","content":[{"type":"refusal","refusal":"no"}]}}""", ResponsesFixtures.Completed()),
            (Responses, "refusalTerminal") => ResponsesFixtures.Events("""{"type":"response.completed","response":{"output":[{"type":"message","content":[{"type":"refusal","refusal":"no"}]}]}}"""),
            (Anthropic, "refusal") => AnthropicFixtures.TextStream("", "refusal"),
            (Chat, "filter") => ChatStream("""{"choices":[{"finish_reason":"content_filter"}]}"""),
            (Responses, "filter") => ResponsesFixtures.Events("""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"content_filter"}}}"""),
            (Chat, "length") => ChatStream("""{"choices":[{"finish_reason":"length"}]}"""),
            (Responses, "length") => ResponsesFixtures.Events("""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"}}}"""),
            (Anthropic, "length") => AnthropicFixtures.TextStream("", "max_tokens"),
            (Chat, "eof") => "data: " + FakeChatSse.Reasoning("private thought") + "\n\n",
            (Responses, "eof") => ResponsesFixtures.Events(ResponsesFixtures.Created),
            (Anthropic, "eof") => AnthropicFixtures.Events(AnthropicFixtures.Start),
            (Chat, _) => ChatStream(Content(kind), """{"choices":[{"finish_reason":"stop"}]}""", Usage(10)),
            (Responses, _) => ResponsesFixtures.Events(ResponsesFixtures.Created, TestJson.Serialize(new { type = "response.output_text.delta", delta = kind }), ResponsesFixtures.Completed()),
            (Anthropic, _) => AnthropicFixtures.TextStream(kind),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }

    private async Task<(int Exit, JsonElement[] Events, ResponsesHandler Handler, int Writes)> RunScript(string protocol, params string[] script)
    {
        var handler = ResponsesHandler.Streams(script.Select(kind => Stream(protocol, kind)).ToArray());
        var profile = new Profile("test", Model: "m", Protocol: protocol, Endpoint: "https://example.invalid/v1", ApiKey: "fixture",
            PromptVariant: protocol == Anthropic ? "claude" : "openai");
        var hook = new HookSettings(PostToolUse: [new HookMatcherEntry(Matcher: "Write", Hooks: [new HookCommandEntry(Command: "count")])]);
        var settings = new Settings(DefaultProfile: profile.Name, Profiles: [profile], Hooks: hook, Jev: new JevSettings(ApiKey: ""));
        var counter = new StopOnceHooks();
        var jsonLines = new JsonLinesOutput(_stdout);
        var terminal = new OneShotTerminal(_stdout, _stderr, jsonLines: jsonLines);
        await using var repl = await TestRepl.CreateAsync(Project, settings, profile, terminal, new ReplOptions
        {
            ProfileName = profile.Name, InitialMode = AgentMode.Edit, SessionFolder = Sessions,
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler),
            UserHomeOverride = _user.Home, XdgConfigHomeOverride = _user.ConfigHome, HookExecutor = counter, JsonLines = jsonLines
        });
        var exit = await repl.RunOneShotAsync("Save marker once");
        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        return (exit, events, handler, counter.Payloads.Count);
    }

    private static string? Type(JsonElement line) => line.GetProperty("type").GetString();

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Anthropic)]
    public async Task EmptyStopsAfterWrite_RetryOnlyThePendingRequest_CountUsageAndCommitOneAnswer(string protocol)
    {
        var (exit, events, handler, writes) = await RunScript(protocol, "write", " \n", "reasoning", "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(1, writes);
        Assert.Equal("committed", File.ReadAllText(Marker));
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), r => Assert.Equal(handler.Requests[1].Body, r.Body));
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "usage", "usage", "assistant", "result"], events.Select(Type));
        Assert.Equal(["turn", "turn", "repair", "repair"], events.Where(e => Type(e) == "usage").Select(e => e.GetProperty("purpose").GetString()));
        Assert.Equal("Done", events[^1].GetProperty("text").GetString());
        Assert.DoesNotContain("private thought", _stdout.ToString());
        var session = SessionFiles.Single(Sessions);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant], SessionFiles.Transcript(session).Select(m => m.Role));
        Assert.DoesNotContain("private thought", LockedFile.Read(session));
        Assert.DoesNotContain("private proof", LockedFile.Read(session));
        var log = Path.Combine(Sessions, SessionFiles.IdOf(session) + ".log.jsonl");
        var recovery = SessionFiles.Lines(log).Where(e => e.GetProperty("kind").GetString() == "recovery");
        Assert.Equal(["retry", "retry", "accepted"], recovery.Select(e => e.GetProperty("disposition").GetString()));
        Assert.DoesNotContain("private thought", LockedFile.Read(log));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Anthropic)]
    public async Task ToolCallAfterEmptyStop_ExecutesOnceAndSubsequentHistoryExcludesRejectedReasoning(string protocol)
    {
        var (exit, events, handler, writes) = await RunScript(protocol, "reasoning", "write", "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(1, writes);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.DoesNotContain("private thought", handler.Requests[^1].Body);
        Assert.DoesNotContain("private proof", handler.Requests[^1].Body);
        Assert.Contains("saved", handler.Requests[^1].Body);
        Assert.Equal(["start", "usage", "usage", "assistant", "toolCall", "toolResult", "usage", "assistant", "result"], events.Select(Type));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Anthropic)]
    public async Task EmptyFinalReplyAfterWrite_ExhaustsWithAnErrorInsteadOfReturningToolRound(string protocol)
    {
        var (exit, events, handler, writes) = await RunScript(protocol, "write", "reasoning", "", " \n");
        Assert.Equal(1, exit);
        Assert.Equal(1, writes);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "usage", "usage", "error"], events.Select(Type));
        Assert.Contains("empty reply", events[^1].GetProperty("message").GetString());
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], SessionFiles.Transcript(SessionFiles.Single(Sessions)).Select(m => m.Role));
        Assert.Empty(HandoffFiles());
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Anthropic)]
    public async Task OverflowAfterWrite_PreservesTheCompletedRoundWithoutReplayingItOrAskingForNotes(string protocol)
    {
        var (exit, events, handler, writes) = await RunScript(protocol, "write", "overflow", "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(1, writes);
        Assert.Equal("committed", File.ReadAllText(Marker));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("Save marker once", handler.Requests[^1].Body);
        Assert.Contains(Handoff.NotesTooFull, File.ReadAllText(Assert.Single(HandoffFiles())));
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "handoff", "usage", "assistant", "result"], events.Select(Type));
        Assert.Equal("error", events[5].GetProperty("outcome").GetString());
        var id = events[0].GetProperty("sessionId").GetString();
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], SessionFiles.Transcript(Path.Combine(Sessions, id + ".jsonl")).Select(m => m.Role));
        var log = LockedFile.Read(Path.Combine(Sessions, id + ".log.jsonl"));
        Assert.Contains("contextOverflow", log);
        Assert.DoesNotContain("body-private", log);
        Assert.DoesNotContain("body-private", _stdout.ToString());
        Assert.DoesNotContain("body-private", _stderr.ToString());
    }

    [Theory]
    [InlineData(Chat, "system")]
    [InlineData(Responses, "developer")]
    [InlineData(Anthropic, "user")]
    public async Task ToolMarkerAfterWrite_AddsOnlyTemporaryNativeCallGuidanceWithoutReplayingTheTool(string protocol, string role)
    {
        var (exit, events, handler, writes) = await RunScript(protocol, "write", "marker", "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(1, writes);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(["turn", "turn", "repair"], events.Where(e => Type(e) == "usage").Select(e => e.GetProperty("purpose").GetString()));

        // The entire original request survives, including the completed call and result. Anthropic
        // merges the text into the same user message, after the tool_result block.
        var retry = JsonNode.Parse(handler.Requests[2].Body)!;
        var messages = retry[protocol == Responses ? "input" : "messages"]!.AsArray();
        Assert.Equal(role, messages[^1]!["role"]!.GetValue<string>());
        var items = protocol == Anthropic ? messages[^1]!["content"]!.AsArray() : messages;
        var hint = items[^1]!.ToJsonString();
        Assert.Contains("native tool-calling interface", hint);
        Assert.DoesNotContain("private thought", hint);
        items.RemoveAt(items.Count - 1);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(handler.Requests[1].Body), retry));
        var session = SessionFiles.Single(Sessions);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant], SessionFiles.Transcript(session).Select(m => m.Role));
        Assert.DoesNotContain("native tool-calling interface", LockedFile.Read(session));
    }

    [Theory]
    [InlineData("marker", "invalidPrompt")]
    [InlineData("invalidPrompt", "marker")]
    public async Task ResponsesToolGuidanceAndSafetyScope_SurviveEachOther(string first, string second)
    {
        var (exit, _, handler, _) = await RunScript(Responses, first, second, "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(3, handler.Requests.Count);
        var original = handler.Requests[0].Input();
        var retry = handler.Requests[2].Input();
        Assert.Equal(original.Select(i => i.GetRawText()), retry.SkipLast(2).Select(i => i.GetRawText()));
        Assert.All(retry.TakeLast(2), item => Assert.Equal("developer", item.GetProperty("role").GetString()));
        Assert.Contains("only with permissible work", handler.Requests[2].Body);
        Assert.Contains("native tool-calling interface", handler.Requests[2].Body);
    }

    [Fact]
    public async Task InvalidPromptAfterWrite_AddsOnlyTemporarySafetyGuidanceWithoutReplayingTheTool()
    {
        var (exit, events, handler, writes) = await RunScript(Responses, "write", "invalidPrompt", "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(1, writes);
        Assert.Equal(3, handler.Requests.Count);
        var rejected = handler.Requests[1];
        var repair = handler.Requests[2];
        Assert.Equal(rejected.Json().GetProperty("instructions").GetString(), repair.Json().GetProperty("instructions").GetString());
        Assert.Contains("Save marker once", rejected.Body);
        Assert.Single(rejected.Input("function_call_output"));
        Assert.Equal(rejected.Input().Select(i => i.GetRawText()), repair.Input().SkipLast(1).Select(i => i.GetRawText()));
        var hint = repair.Input()[^1];
        Assert.Equal("developer", hint.GetProperty("role").GetString());
        var text = hint.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("Skip any disallowed parts", text);
        Assert.Contains("only with permissible work", text);
        Assert.Contains("safe alternatives", text);
        Assert.DoesNotContain("advice-on-prompting", repair.Body);
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "usage", "assistant", "result"], events.Select(Type));
        Assert.Equal("error", events[5].GetProperty("outcome").GetString());
        Assert.Equal("turn", events[5].GetProperty("purpose").GetString());
        Assert.Equal("repair", events[6].GetProperty("purpose").GetString());
        Assert.Equal("Done", events[^1].GetProperty("text").GetString());
        var session = SessionFiles.Single(Sessions);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant], SessionFiles.Transcript(session).Select(m => m.Role));
        Assert.DoesNotContain("Skip any disallowed parts", LockedFile.Read(session));
        Assert.Empty(HandoffFiles());
    }

    [Fact]
    public async Task RepeatedInvalidPrompt_ReportsBothAttemptsWithoutAnAnswerOrHandoff()
    {
        var (exit, events, handler, writes) = await RunScript(Responses, "invalidPrompt", "invalidPrompt", "write");
        Assert.Equal(1, exit);
        Assert.Equal(0, writes);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(["start", "usage", "usage", "error"], events.Select(Type));
        var usage = events.Where(e => Type(e) == "usage");
        Assert.Equal(["turn", "repair"], usage.Select(e => e.GetProperty("purpose").GetString()));
        Assert.All(usage, e => Assert.Equal("error", e.GetProperty("outcome").GetString()));
        Assert.Contains("invalid_prompt", events[^1].GetProperty("message").GetString());
        Assert.DoesNotContain("advice-on-prompting", _stdout.ToString());
        Assert.Empty(HandoffFiles());

        var session = SessionFiles.Single(Sessions);
        var log = Path.Combine(Sessions, SessionFiles.IdOf(session) + ".log.jsonl");
        var recovery = SessionFiles.Lines(log).Where(e => e.GetProperty("kind").GetString() == "recovery");
        Assert.All(recovery, e => Assert.Equal("invalidPrompt", e.GetProperty("cause").GetString()));
        Assert.Equal(["retry", "failed"], recovery.Select(e => e.GetProperty("disposition").GetString()));
    }

    [Fact]
    public async Task DoneOnlyThenToolCall_FollowUpHasOnlyTheAcceptedAssistantMessage()
    {
        var (exit, events, handler, writes) = await RunScript(Chat, "doneOnly", "write", "Done");
        Assert.True(exit == 0, _stderr.ToString());
        Assert.Equal(1, writes);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        var messages = handler.Requests[^1].Messages();
        Assert.Equal(["system", "user", "assistant", "tool"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("saved", messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("saved", messages[3].GetProperty("tool_call_id").GetString());
        Assert.Equal(["turn", "repair", "turn"], events.Where(e => Type(e) == "usage").Select(e => e.GetProperty("purpose").GetString()));
    }

    [Fact]
    public async Task EmptyRefusalPlaceholderDoesNotSuppressAnOrdinaryToolCall()
    {
        var (exit, _, handler, writes) = await RunScript(Chat, "placeholder", "Done");
        Assert.Equal(0, exit);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("max_output_tokens")]
    [InlineData("model_context_window_exceeded")]
    [InlineData("REFUSAL")]
    public async Task ChatGatewayPartialWriteNeverExecutesEvenWithCompleteArguments(string reason)
    {
        var (exit, events, handler, writes) = await RunScript(Chat, reason);
        Assert.Equal(1, exit);
        Assert.Single(handler.Requests);
        Assert.Equal(["start", "usage", "error"], events.Select(Type));
        Assert.Equal(0, writes);
        Assert.False(File.Exists(Marker));
        Assert.Empty(HandoffFiles());
    }

    [Fact]
    public async Task OverflowInChildDoesNotForwardTheRejectedBodyOrTriggerRootHandoff()
    {
        var (exit, _, handler, _) = await RunScript(Chat, "child", "overflow", "Done");
        Assert.Equal(0, exit);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("context_length_exceeded", handler.Requests[^1].Body);
        Assert.DoesNotContain("body-private", handler.Requests[^1].Body);
        Assert.DoesNotContain("body-private", _stdout.ToString());
        Assert.DoesNotContain("body-private", _stderr.ToString());
        Assert.Empty(HandoffFiles());
    }

    [Theory]
    [InlineData(Chat, "refusal")]
    [InlineData(Responses, "refusal")]
    [InlineData(Responses, "refusalItem")]
    [InlineData(Responses, "refusalTerminal")]
    [InlineData(Anthropic, "refusal")]
    [InlineData(Chat, "filter")]
    [InlineData(Responses, "filter")]
    [InlineData(Chat, "length")]
    [InlineData(Responses, "length")]
    [InlineData(Anthropic, "length")]
    [InlineData(Chat, "eof")]
    [InlineData(Responses, "eof")]
    [InlineData(Anthropic, "eof")]
    public async Task NonNormalStopWithoutText_NeverRetriesOrCommitsAnAnswer(string protocol, string stop)
    {
        var (exit, events, handler, _) = await RunScript(protocol, stop);
        Assert.Equal(1, exit);
        Assert.Single(handler.Requests);
        Assert.Equal(["start", "usage", "error"], events.Select(Type));
        var expected = stop switch { "eof" => "terminal", "length" => "truncated", _ => "refused or filtered" };
        Assert.Contains(expected, events[^1].GetProperty("message").GetString());
        Assert.Equal(ChatRole.User, Assert.Single(SessionFiles.Transcript(SessionFiles.Single(Sessions))).Role);
    }
}
