using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Exercise the shared side-fork path via RequestInput while main waits for an Agent. Both sessions use the
/// real protocol client over scripted streams. Main reads a file first so the cached history includes a tool round.
/// </summary>
public sealed class ReplForkProtocolTests : IDisposable
{
    private const string Question = "Which port should I use?";
    private const string Answer = "ANSWER: use port 8080";
    private static readonly object Spawn = new { description = "configure server", prompt = "set up the server", model = "child" };
    private readonly string _root = Directory.CreateTempSubdirectory("cn-fork-protocol-").FullName;
    private string Project => Path.Combine(_root, "project");

    public ReplForkProtocolTests()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "a.txt"), "alpha\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<(ResponsesRequest Main, ResponsesRequest Fork)> RunQuestionAsync(string protocol,
        ResponsesHandler root, ResponsesHandler child)
    {
        var parent = new Profile("parent", Model: "parent-model", Endpoint: "https://example.invalid/v1", ApiKey: "fixture",
            Protocol: protocol, Effort: "high", PromptVariant: protocol == "anthropic" ? "claude" : "openai");
        var settings = new Settings(DefaultProfile: parent.Name, Profiles: [parent, parent with { Name = "child", Model = "child-model" }],
            Jev: new JevSettings(ApiKey: ""));
        await using var repl = await TestRepl.CreateAsync(Project, settings, parent,
            new OneShotTerminal(new StringWriter(), new StringWriter()), new ReplOptions
            {
                SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, p.Name == "child" ? child : root),
                ProfileName = parent.Name, SessionFolder = Path.Combine(_root, "sessions"),
                UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "xdg")
            });

        Assert.Equal(0, await repl.RunOneShotAsync("read a.txt and delegate").WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(2, child.Requests.Count);
        Assert.Equal(4, root.Requests.Count); // Read, Agent, side fork, main's continuation.
        return (root.Requests[1], root.Requests[2]);
    }

    private static void AssertSameSettings(JsonElement main, JsonElement fork, string history)
    {
        // Compare everything outside the conversation, including the system prompt, complete tool schemas and cache settings.
        (string, string)[] Settings(JsonElement body) => body.EnumerateObject().Where(p => p.Name != history)
            .Select(p => (p.Name, p.Value.GetRawText())).ToArray();

        Assert.Equal("parent-model", main.GetProperty("model").GetString());
        Assert.Contains(main.GetProperty("tools").EnumerateArray(), t => t.GetProperty("name").GetString() == "RequestInput");
        Assert.Equal(Settings(main), Settings(fork));
    }

    private static void AssertQuestion(JsonElement block, string type)
    {
        Assert.Equal(type, block.GetProperty("type").GetString());
        string text = block.GetProperty("text").GetString()!;
        Assert.StartsWith("<cn-context kind=\"question\">", text);
        Assert.Contains(Question, text);
    }

    [Fact]
    public async Task Anthropic_ForkKeepsDefaultToolChoiceAndHistory_AppendingTextToTheLastUserTurn()
    {
        static string Call(string name, object input) => AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            JsonSerializer.Serialize(new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "toolu_" + name, name, input } }, TestJson.Options),
            """{"type":"content_block_stop","index":0}""",
            AnthropicFixtures.MessageDelta("tool_use"), AnthropicFixtures.Stop);

        var root = ResponsesHandler.Streams(Call("Read", new { file_path = Path.Combine(Project, "a.txt") }),
            Call("Agent", Spawn), AnthropicFixtures.TextStream(Answer), AnthropicFixtures.TextStream("done"));
        var child = ResponsesHandler.Streams(Call("RequestInput", new { question = Question }), AnthropicFixtures.TextStream("child done"));
        var (main, fork) = await RunQuestionAsync("anthropic", root, child);

        Assert.False(main.Json().TryGetProperty("tool_choice", out _));
        Assert.False(fork.Json().TryGetProperty("tool_choice", out _));
        AssertSameSettings(main.Json(), fork.Json(), "messages");

        // Anthropic coalesces adjacent user turns: the question follows the result in the very same message.
        Assert.Equal(["user:text", "assistant:tool_use", "user:tool_result"], main.Shape());
        Assert.Equal(["user:text", "assistant:tool_use", "user:tool_result,text"], fork.Shape());
        Assert.Equal(main.Messages().Take(2).Select(m => m.GetRawText()), fork.Messages().Take(2).Select(m => m.GetRawText()));
        var result = Assert.Single(main.Blocks("tool_result"));
        Assert.Contains("alpha", result.GetProperty("content").GetString());
        Assert.Equal(result.GetRawText(), Assert.Single(fork.Blocks("tool_result")).GetRawText());
        AssertQuestion(fork.Messages()[^1].GetProperty("content")[1], "text");
        Assert.Equal("Answered on main's behalf: use port 8080", Assert.Single(child.Requests[1].Blocks("tool_result")).GetProperty("content").GetString());
    }

    [Fact]
    public async Task Responses_ForkKeepsAutoToolChoiceAndEncryptedHistory_AppendingOneUserMessage()
    {
        static string Call(string name, object input) => ResponsesFixtures.Events(ResponsesFixtures.Created,
            JsonSerializer.Serialize(new { type = "response.output_item.done", item = new { type = "function_call", call_id = "call_" + name,
                name, arguments = JsonSerializer.Serialize(input, TestJson.Options) } }, TestJson.Options), ResponsesFixtures.Completed());
        static string Text(string delta) => ResponsesFixtures.Events(ResponsesFixtures.Created,
            JsonSerializer.Serialize(new { type = "response.output_text.delta", delta }, TestJson.Options), ResponsesFixtures.Completed());

        var root = ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-1", Project), Call("Agent", Spawn), Text(Answer), Text("done"));
        var child = ResponsesHandler.Streams(Call("RequestInput", new { question = Question }), Text("child done"));
        var (main, fork) = await RunQuestionAsync("responses", root, child);

        Assert.Equal("auto", main.Json().GetProperty("tool_choice").GetString());
        Assert.Equal("auto", fork.Json().GetProperty("tool_choice").GetString());
        AssertSameSettings(main.Json(), fork.Json(), "input");
        var history = main.Input();
        var input = fork.Input();
        Assert.Equal(["message", "reasoning", "function_call", "function_call_output"], history.Select(i => i.GetProperty("type").GetString()));
        Assert.False(string.IsNullOrEmpty(history[1].GetProperty("encrypted_content").GetString()));
        Assert.Contains("alpha", history[3].GetProperty("output").GetString());
        Assert.Equal(history.Select(i => i.GetRawText()), input.SkipLast(1).Select(i => i.GetRawText()));
        Assert.Equal("message", input[^1].GetProperty("type").GetString());
        Assert.Equal("user", input[^1].GetProperty("role").GetString());
        AssertQuestion(Assert.Single(input[^1].GetProperty("content").EnumerateArray()), "input_text");
        Assert.Equal("Answered on main's behalf: use port 8080", Assert.Single(child.Requests[1].Input("function_call_output")).GetProperty("output").GetString());
    }
}
