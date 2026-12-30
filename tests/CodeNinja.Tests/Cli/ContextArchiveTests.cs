using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class ContextArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-archive-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private string Project => Path.Combine(_root, "project");
    private string User => Path.Combine(_root, "user");
    private string Sessions => SessionPaths.GetSessionFolder(Project, Path.Combine(User, "state"));
    private string Transcript => SessionFiles.Single(Sessions);
    private string Sidecar => Path.ChangeExtension(Transcript, ".context");
    private string Target => Path.Combine(Project, "a.txt");
    private const string Secret = "tail-is-original-not-reread";
    private const string List = "list-1";

    public ContextArchiveTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(User, "config", "codeninja"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        File.WriteAllText(Target, string.Concat(Enumerable.Repeat(new string('a', 1000) + "\n", 10)) + Secret);
        Configure();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _previous);
        Directory.Delete(_root, recursive: true);
    }

    private void Configure(string context = "{\"archive\":true}", string protocol = "chat-completions") =>
        File.WriteAllText(Path.Combine(User, "config", "codeninja", "settings.json"), $$$"""
            {
              "context":{{{context}}}, "defaultProfile":"first", "jev":{"apiKey":""}, "tools":{"maxResultChars":16000},
              "providers":{"fixture":{"endpoint":"https://invalid.example/v1","apiKey":"fixture-key","protocol":"{{{protocol}}}"}},
              "profiles":[{"name":"first","type":"main","provider":"fixture","model":"a","contextWindow":100000},
                           {"name":"second","type":"main","provider":"fixture","model":"b","contextWindow":100000}]
            }
            """);

    private async Task<ProgramHarness.Result> RunAsync(ResponsesHandler handler, string[] lines, params string[] args)
    {
        var run = await ProgramHarness.RunAsync(args, [..lines, "/exit"], p => Repl.CreateDefaultClient(p, new HashSet<string>(), handler), userRoot: User);
        Assert.True(run.ExitCode == 0, run.Stderr);
        return run;
    }

    private static string Sse(string chunk) => $"data: {chunk}\n\ndata: [DONE]\n\n";
    private static string Answer() => Sse(FakeChatSse.Text("done"));
    private static string Context(object args, string id) => Sse(FakeChatSse.ToolCall("Context", args, id, "tool_calls"));
    private string Read() => Sse(FakeChatSse.ToolCall("Read", new { file_path = Target }, "source", "tool_calls"));
    private static string Tool(ResponsesRequest request, string callId) => request.Messages().Single(m =>
        m.TryGetProperty("tool_call_id", out var key) && key.GetString() == callId).GetProperty("content").GetString()!;
    private static string ListedId(ResponsesRequest request, int index = 0) =>
        JsonElement.Parse(Tool(request, List)).GetProperty("results")[index].GetProperty("id").GetString()!;

    private ResponsesHandler ArchiveRequest()
    {
        var handler = ResponsesHandler.Streams(Read(), Context(new { operation = "list" }, List));
        handler.Enqueue(() => ResponsesHandler.Sse(Context(new { operation = "archive", id = ListedId(handler.Requests[^1]) }, "archive-1")));
        return handler;
    }

    [Fact]
    public async Task ArchiveShrinksNextRequestWithoutChangingPrefixOrCanonicalRecord_ResumeReadsOnlyStoredPage_ResetAndOptOut()
    {
        // Snapshot the canonical bytes between runs. On Windows the session has an exclusive file lock.
        using var handler = ResponsesHandler.Streams(Read(), Context(new { operation = "list" }, List), Answer());
        await RunAsync(handler, ["read and list"]);
        var session = SessionFiles.IdOf(Transcript);
        var before = File.ReadAllBytes(Transcript);
        handler.Enqueue(() => ResponsesHandler.Sse(Context(new { operation = "archive", id = ListedId(handler.Requests[^1]) }, "archive-1")));
        handler.Enqueue(() =>
        {
            Assert.False(File.Exists(Sidecar));
            return ResponsesHandler.Sse(Answer());
        });
        var run = await RunAsync(handler, ["set aside", "/context"], "--resume", session);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.Equal(5, handler.Requests.Count);
        var full = handler.Requests[3];
        var compact = handler.Requests[4];
        var list = Tool(full, List);
        var id = ListedId(full);
        var text = Tool(full, "source");
        Assert.Contains(Secret, text);
        Assert.DoesNotContain(Secret, list);
        Assert.True(list.Length < 512);
        Assert.Contains($"0 active chars, {text.Length} archived chars", run.Stdout);
        Assert.StartsWith($"[archived {id};", Tool(compact, "source"));
        Assert.DoesNotContain(Secret, compact.Body);
        Assert.True(Encoding.UTF8.GetByteCount(compact.Body) + 8500 < Encoding.UTF8.GetByteCount(full.Body));
        Assert.Equal(full.Json().GetProperty("tools").GetRawText(), compact.Json().GetProperty("tools").GetRawText());
        Assert.Equal(full.Messages().Take(3).Select(m => m.GetRawText()), compact.Messages().Take(3).Select(m => m.GetRawText()));
        Assert.Equal(SHA256.HashData(before), SHA256.HashData(File.ReadAllBytes(Transcript).AsSpan(0, before.Length)));
        Assert.Contains(Secret, File.ReadAllText(Transcript));
        Assert.DoesNotContain(Secret, File.ReadAllText(Sidecar));
        Assert.Contains(id, File.ReadAllText(Sidecar));
        Assert.Equal(1, JsonElement.Parse(File.ReadAllText(Sidecar)).GetProperty("version").GetInt32());

        File.WriteAllText(Target, "replacement");
        handler.Enqueue(() => ResponsesHandler.Sse(Context(new { operation = "recall", id, offset = text.Length - 100 }, "recall-1")));
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        await RunAsync(handler, ["/profile second", "what was the tail?"], "--resume", session);
        Assert.Equal(Tool(compact, "source"), Tool(handler.Requests[^2], "source"));
        var page = JsonElement.Parse(Tool(handler.Requests[^1], "recall-1"));
        Assert.Equal(text[^100..], page.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextOffset").ValueKind);

        Configure("{\"archive\":false}");
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        await RunAsync(handler, ["disabled"], "--resume", session);
        Assert.Equal(text, Tool(handler.Requests[^1], "source"));
        Assert.DoesNotContain("\"name\":\"Context\"", handler.Requests[^1].Json().GetProperty("tools").GetRawText());
        Configure();
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        var reset = await RunAsync(handler, ["enabled", "/context reset", "after reset"], "--resume", session);
        Assert.Contains("full history restored", reset.Stdout);
        Assert.Equal(Tool(compact, "source"), Tool(handler.Requests[^2], "source"));
        Assert.Equal(text, Tool(handler.Requests[^1], "source"));
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        await RunAsync(handler, ["still full"], "--resume", session);
        Assert.Equal(text, Tool(handler.Requests[^1], "source"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("future")]
    [InlineData("foreign")]
    public async Task LostOrInvalidProjectionCannotRewriteOrSuppressConversation(string damage)
    {
        using var handler = ArchiveRequest();
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        await RunAsync(handler, ["inspect"]);
        var original = File.ReadAllBytes(Transcript);
        var session = SessionFiles.IdOf(Transcript);
        var saved = File.ReadAllText(Sidecar);
        if (damage == "missing")
        {
            File.Delete(Sidecar);
        }
        else
        {
            File.WriteAllText(Sidecar, damage switch
            {
                "truncated" => saved[..^2],
                "future" => saved.Replace("\"version\":1", "\"version\":9"),
                _ => saved.Replace(session, "not-this-session")
            });
        }
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        var run = await RunAsync(handler, ["again"], "--resume", session);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.Contains(Secret, Tool(handler.Requests[^1], "source"));
        Assert.Equal(original, File.ReadAllBytes(Transcript)[..original.Length]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedProjectionRollsBackOnceWithoutRepeatingCommand(bool rejectAgain)
    {
        var log = Path.Combine(Project, "count.txt");
        var action = OperatingSystem.IsWindows()
            ? ("Write", (object)new { file_path = log, content = "x" }, "side-effect")
            : (Shells.ToolName(null), (object)new { command = "printf x >> count.txt" }, "side-effect");
        using var handler = ResponsesHandler.Streams(Read(), Context(new { operation = "list" }, List));
        handler.Enqueue(() => ResponsesHandler.Sse(Sse(FakeChatSse.ToolCalls(
            ("Context", new { operation = "archive", id = ListedId(handler.Requests[^1]) }, "archive-1"),
            action))));
        handler.Enqueue(() =>
        {
            Assert.Equal("x", File.ReadAllText(log));
            File.AppendAllText(log, "y");
            return ResponsesHandler.Status(400, "invalid new tool_result");
        });
        handler.Enqueue(() => rejectAgain ? ResponsesHandler.Status(422, "invalid tool_result") : ResponsesHandler.Sse(Answer()));
        var run = await RunAsync(handler, ["inspect"], "--mode", "edit");
        Assert.Equal(5, handler.Requests.Count);
        var usage = SessionFiles.Lines(Path.ChangeExtension(Transcript, ".usage"));
        Assert.Equal(["turn", "turn", "turn", "turn", "repair"], usage.Select(entry => entry.GetProperty("purpose").GetString()));
        Assert.Contains("retrying once with the last accepted view", run.Stderr);
        Assert.Equal(rejectAgain, run.Stderr.Contains("Provider rejected both context views", StringComparison.Ordinal));
        Assert.StartsWith("[archived ", Tool(handler.Requests[3], "source"));
        Assert.Contains(Secret, Tool(handler.Requests[4], "source"));
        Assert.Equal("xy", File.ReadAllText(log));
        Assert.Single(SessionFiles.Transcript(Transcript).SelectMany(m => m.Contents).OfType<FunctionCallContent>(), c => c.Name == action.Item1);
        Assert.False(File.Exists(Sidecar));
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        await RunAsync(handler, ["resume"], "--resume", SessionFiles.IdOf(Transcript));
        Assert.Equal("xy", File.ReadAllText(log));
        Assert.Contains(Secret, Tool(handler.Requests[^1], "source"));
    }

    [Fact]
    public async Task LaterRejectionRestoresTheLastAcceptedSetNotTheCompleteTranscript()
    {
        using var handler = ArchiveRequest();
        handler.Enqueue(() => ResponsesHandler.Sse(Sse(FakeChatSse.ToolCall("Read", new { file_path = Target }, "second", "tool_calls"))));
        handler.Enqueue(() => ResponsesHandler.Sse(Context(new { operation = "list" }, "list-2")));
        handler.Enqueue(() =>
        {
            var results = JsonElement.Parse(Tool(handler.Requests[^1], "list-2")).GetProperty("results");
            Assert.False(results[0].GetProperty("archived").GetBoolean());
            Assert.True(results[1].GetProperty("archived").GetBoolean());
            return ResponsesHandler.Sse(Context(new { operation = "archive", id = results[0].GetProperty("id").GetString() }, "archive-2"));
        });
        handler.Enqueue(() => ResponsesHandler.Status(400, "invalid function_call_output"));
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        var run = await RunAsync(handler, ["inspect"]);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.Equal(8, handler.Requests.Count);
        Assert.StartsWith("[archived ", Tool(handler.Requests[^2], "second"));
        Assert.Contains(Secret, Tool(handler.Requests[^1], "second"));
        Assert.Equal(Tool(handler.Requests[3], "source"), Tool(handler.Requests[^1], "source"));
        Assert.Equal(1, JsonElement.Parse(File.ReadAllText(Sidecar)).GetProperty("archived").GetArrayLength());
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        await RunAsync(handler, ["resume"], "--resume", SessionFiles.IdOf(Transcript));
        Assert.StartsWith("[archived ", Tool(handler.Requests[^1], "source"));
        Assert.Contains(Secret, Tool(handler.Requests[^1], "second"));
    }

    [Fact]
    public async Task ActualForkReindexesOnlyTheSelectedPrefixAndRejectsFutureParentId()
    {
        var later = Path.Combine(Project, "later.txt");
        File.WriteAllText(later, new string('b', 1000) + "future-private-text");
        using var handler = ResponsesHandler.Streams(Read(), Answer(),
            Sse(FakeChatSse.ToolCall("Read", new { file_path = later }, "future", "tool_calls")), Context(new { operation = "list" }, List), Answer());
        handler.Enqueue(() => ResponsesHandler.Sse(Context(new { operation = "recall", id = ListedId(handler.Requests[4]) }, "bad-lookup")));
        handler.Enqueue(() => ResponsesHandler.Sse(Context(new { operation = "list" }, "fork-list")));
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        var run = await RunAsync(handler, ["first", "second", "/fork 1", "check the fork"]);
        Assert.Contains("Forked through turn 1", run.Stdout);
        Assert.Equal(8, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(5), r => Assert.DoesNotContain("future-private-text", r.Body));
        Assert.StartsWith("error: unknown result ID", Tool(handler.Requests[^1], "bad-lookup"));
        var only = Assert.Single(JsonElement.Parse(Tool(handler.Requests[^1], "fork-list")).GetProperty("results").EnumerateArray());
        Assert.NotEqual(ListedId(handler.Requests[4], 1), only.GetProperty("id").GetString());
        Assert.Contains(Secret, Tool(handler.Requests[^1], "source"));
    }

    [Fact]
    public async Task AFailedMetadataWriteKeepsTheOriginalAndCannotInterruptTheTurn()
    {
        using var handler = ArchiveRequest();
        handler.Enqueue(() =>
        {
            Directory.CreateDirectory(Sidecar);
            return ResponsesHandler.Sse(Answer());
        });
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        var run = await RunAsync(handler, ["inspect", "again"]);
        Assert.Contains("Cannot save context archive metadata", run.Stderr);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.StartsWith("[archived ", Tool(handler.Requests[^2], "source"));
        Assert.Contains(Secret, Tool(handler.Requests[^1], "source"));
        Assert.Contains(Secret, File.ReadAllText(Transcript));
        Assert.Empty(Directory.GetFiles(Sessions, "*.tmp"));
    }

    [Theory]
    [InlineData(401, "invalid account")]
    [InlineData(400, "unsupported parameter")]
    [InlineData(400, "the selected model was archived")]
    public async Task NonProjectionErrorsAreNotRetried(int status, string error)
    {
        using var handler = ArchiveRequest();
        handler.Enqueue(() => ResponsesHandler.Status(status, error));
        var run = await RunAsync(handler, ["inspect"]);
        Assert.Contains(error, run.Stderr);
        Assert.DoesNotContain("retrying once", run.Stderr);
        Assert.Equal(4, handler.Requests.Count);
        Assert.False(File.Exists(Sidecar));
    }

    [Fact]
    public async Task DefaultsAndExplicitOffDoNotChangeRequestsOrToolSet()
    {
        async Task<string[]> Capture(string context)
        {
            Configure(context);
            using var handler = ResponsesHandler.Streams(Read(), Answer());
            await RunAsync(handler, ["inspect"]);
            Assert.Equal(2, handler.Requests.Count);
            Assert.All(handler.Requests, r => Assert.DoesNotContain("\"name\":\"Context\"", r.Body));
            Assert.DoesNotContain("cn.toolBodies", File.ReadAllText(SessionFiles.Latest(Sessions)));
            return handler.Requests.Select(r => r.Body).ToArray();
        }
        Assert.Equal(await Capture("{}"), await Capture("{\"archive\":false}"));
    }

    [Theory]
    [InlineData("anthropic", false)]
    [InlineData("responses", false)]
    [InlineData("anthropic", true)]
    [InlineData("responses", true)]
    public async Task ProtocolReplayRetainsSignedReasoningMeterAndMatchingCallResults(string protocol, bool rejected)
    {
        Configure("{\"archive\":true,\"modelMeter\":true}", protocol);
        var anthropic = protocol == "anthropic";
        string Stream(string name) => anthropic ? AnthropicFixtures.Read(name, Project) : ResponsesFixtures.Read(name, Project);
        string ContextStream(string call, object args) => anthropic
            ? AnthropicFixtures.Events(AnthropicFixtures.Start,
                TestJson.Serialize(new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = call, name = "Context", input = args } }),
                """{"type":"content_block_stop","index":0}""", AnthropicFixtures.MessageDelta("tool_use"), AnthropicFixtures.Stop)
            : ResponsesFixtures.Events(ResponsesFixtures.Created,
                TestJson.Serialize(new { type = "response.output_item.done", output_index = 0, item = new
                {
                    type = "function_call", id = "fc_" + call, call_id = call, name = "Context", arguments = TestJson.Serialize(args)
                }}), ResponsesFixtures.Completed());
        string[] Results(ResponsesRequest request) => anthropic
            ? request.Blocks("tool_result").Select(i => i.GetProperty("content").GetString()!).ToArray()
            : request.Input("function_call_output").Select(i => i.GetProperty("output").GetString()!).ToArray();

        using var handler = ResponsesHandler.Streams(Stream("tool-loop-1"), ContextStream("list", new { operation = "list" }));
        handler.Enqueue(() =>
        {
            var id = JsonElement.Parse(Results(handler.Requests[^1])[1]).GetProperty("results")[0].GetProperty("id").GetString();
            return ResponsesHandler.Sse(ContextStream("archive", new { operation = "archive", id }));
        });
        if (rejected)
        {
            handler.Enqueue(() => ResponsesHandler.Sse(anthropic
                ? AnthropicFixtures.Events("""{"type":"error","error":{"type":"invalid_request_error","message":"invalid tool_result"}}""")
                : ResponsesFixtures.Events("""{"type":"response.failed","response":{"error":{"type":"invalid_request_error","code":"invalid_value","message":"invalid function_call_output"}}}""")));
        }
        handler.Enqueue(() => ResponsesHandler.Sse(Stream("answer")));
        var run = await RunAsync(handler, ["inspect file"]);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.Equal(rejected ? 5 : 4, handler.Requests.Count);
        Assert.StartsWith("[archived ", Results(handler.Requests[3])[0]);
        Assert.DoesNotContain(Secret, handler.Requests[3].Body);
        var request = handler.Requests[^1];
        Assert.Equal(3, Results(request).Length);
        Assert.Equal(rejected, Results(request)[0].Contains(Secret, StringComparison.Ordinal));
        Assert.Equal(!rejected, File.Exists(Sidecar));
        var textBlocks = anthropic ? request.Blocks("text") : request.Input("message").SelectMany(m => m.GetProperty("content").EnumerateArray());
        Assert.Equal(3, textBlocks.Count(i => i.GetProperty("text").GetString()!.StartsWith("<runtime-usage round=", StringComparison.Ordinal)));
        if (anthropic)
        {
            Assert.Equal(request.Blocks("tool_use").Select(i => i.GetProperty("id").GetString()),
                request.Blocks("tool_result").Select(i => i.GetProperty("tool_use_id").GetString()));
            Assert.True(JsonElement.DeepEquals(Assert.Single(AnthropicFixtures.ThinkingBlocks(Stream("tool-loop-1"))), Assert.Single(request.Blocks("thinking"))));
        }
        else
        {
            Assert.Equal(request.Input("function_call").Select(i => i.GetProperty("call_id").GetString()),
                request.Input("function_call_output").Select(i => i.GetProperty("call_id").GetString()));
            Assert.Equal(Assert.Single(handler.Requests[1].Input("reasoning")).GetRawText(), Assert.Single(request.Input("reasoning")).GetRawText());
        }
        handler.Enqueue(() => ResponsesHandler.Sse(Stream("answer")));
        await RunAsync(handler, ["resume"], "--resume", SessionFiles.IdOf(Transcript));
        Assert.Equal(Results(request), Results(handler.Requests[^1]));
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("fresh")]
    public async Task OnlyTheRootCanInvokeContext(string context)
    {
        var summon = Sse(FakeChatSse.ToolCall("Agent", new { description = "delegate", prompt = "inspect", model = "second", context }, "spawn", "tool_calls"));
        using var handler = ResponsesHandler.Streams(summon, Answer(), Answer());
        var run = await RunAsync(handler, ["delegate"]);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("\"name\":\"Context\"", handler.Requests[0].Json().GetProperty("tools").GetRawText());
        Assert.DoesNotContain("\"name\":\"Context\"", handler.Requests[1].Json().GetProperty("tools").GetRawText());
        Assert.Contains("\"name\":\"Context\"", handler.Requests[2].Json().GetProperty("tools").GetRawText());
    }

    [Fact]
    public async Task GoalCheckUsesTheAcceptedRequestView()
    {
        using var handler = ArchiveRequest();
        handler.Enqueue(() => ResponsesHandler.Sse(Answer()));
        handler.Enqueue(() => ResponsesHandler.Sse(Sse(FakeChatSse.Text("""{"verdict":"met","reason":"inspected"}"""))));
        await RunAsync(handler, ["/goal inspect file"]);
        Assert.Equal(5, handler.Requests.Count);
        Assert.StartsWith("[archived ", Tool(handler.Requests[^1], "source"));
        Assert.DoesNotContain(Secret, handler.Requests[^1].Body);
    }

    [Theory]
    [InlineData("--restricted")]
    [InlineData("--harness", "lean")]
    public async Task NarrowedStartupCannotAddContext(params string[] args)
    {
        using var handler = ResponsesHandler.Streams(Answer());
        await RunAsync(handler, ["inspect"], args);
        Assert.DoesNotContain("\"name\":\"Context\"", Assert.Single(handler.Requests).Body);
    }
}
