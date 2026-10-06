using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR28 through <see cref="Program.Main"/>: a one-shot run that hands off to a fresh session by itself, in text and jsonl
/// mode, after a round over <c>context.handoffPercent</c> or a too-long rejection, and the <c>context.maxHandoffs</c>
/// limit. The scripted model tells the sessions apart by their messages: the notes request ends with
/// <see cref="Handoff.NotesPrompt"/>, and a fresh session's first user message carries the handoff block.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineAutoHandoffTests : IDisposable
{
    private const string Notes = "### Decisions\n- Keep it.\n\n### Dead ends\n- None.\n\n### Next steps\n- Finish.";
    private const string TooLong =
        "Provider returned HTTP 400 (Bad Request): {\"error\":{\"message\":\"This model's maximum context length is 1000 tokens\"}}";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-autohandoff-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly HermeticUserConfig _userConfig;
    private readonly List<List<ChatMessage>> _requests = [];

    public CommandLineAutoHandoffTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, "notes.txt"), "first line\n");

        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _stateHome);
        _userConfig = new HermeticUserConfig(_root);
    }

    public void Dispose()
    {
        Program.ClientFactoryOverride = null;
        Program.IsInputRedirectedOverride = null;
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        _userConfig.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);
    private string Handoffs => Path.Combine(_projectRoot, ".agents", "handoffs");
    private string NotesPath => Path.Combine(_projectRoot, "notes.txt");

    private void WriteSettings(int? contextWindow = 1000, int? handoffPercent = 50, int? maxHandoffs = null)
    {
        var context = new Dictionary<string, object>();
        if (handoffPercent is int percent) context["handoffPercent"] = percent;
        if (maxHandoffs is int max) context["maxHandoffs"] = max;
        var profile = new Dictionary<string, object>
        {
            ["modelId"] = "mock-model",
            ["provider"] = new { endpoint = "https://mock.example.com", apiKey = "mock-key" }
        };
        if (contextWindow is int window) profile["contextWindow"] = window;
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), JsonSerializer.Serialize(new
        {
            defaultProfile = "mock",
            profiles = new Dictionary<string, object> { ["mock"] = profile },
            context
        }));
    }

    private static (int ExitCode, string Stdout, string Stderr) Run(params string[] args)
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Program.IsInputRedirectedOverride = () => false;
        try
        {
            int exitCode = Program.Main(args);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Program.IsInputRedirectedOverride = null;
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    private sealed class ScriptedClient(
        Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => handler(messages);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Which request the model answers, and how many rounds of its session's turn are done.</summary>
    private enum Kind { Original, Notes, Fresh }

    private sealed record Request(Kind Kind, int Rounds, int FreshSessions);

    /// <summary>Installs a model that records each request and answers it through <paramref name="answer"/>.</summary>
    private void Script(Func<Request, IAsyncEnumerable<ChatResponseUpdate>> answer)
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient(messages =>
        {
            var list = messages.ToList();
            lock (_requests) _requests.Add(list);
            var users = list.Where(m => m.Role == ChatRole.User).ToList();
            bool fresh = users[0].Text.Contains("<cn-context kind=\"handoff\">", StringComparison.Ordinal);
            var kind = users[^1].Text == Handoff.NotesPrompt ? Kind.Notes : fresh ? Kind.Fresh : Kind.Original;
            int rounds = list.SkipWhile(m => m != users[^1]).Count(m => m.Role == ChatRole.Tool);
            int freshSessions = list.Count(m => m.Role == ChatRole.User && m.Text.Contains(Handoff.ContinuePrompt));
            return answer(new Request(kind, rounds, freshSessions));
        });
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(AIContent content, long? promptTokens)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [content] };
        if (promptTokens is long tokens)
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails { InputTokenCount = tokens, OutputTokenCount = 5 })]
            };
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reject()
    {
        await Task.Yield();
        throw new HttpRequestException(TooLong);
#pragma warning disable CS0162 // An iterator needs a yield.
        yield break;
#pragma warning restore CS0162
    }

    private FunctionCallContent ReadCall(string id) =>
        new(id, "Read", new Dictionary<string, object?> { ["file_path"] = NotesPath });

    /// <summary>
    /// The threshold script: the original turn reads at <paramref name="originalTokens"/>, the notes come back, and each
    /// fresh session reads once at <paramref name="freshTokens"/> and then answers <c>Done.</c>.
    /// </summary>
    private IAsyncEnumerable<ChatResponseUpdate> Threshold(Request request, long originalTokens = 600, long freshTokens = 200) =>
        request switch
        {
            { Kind: Kind.Notes } => Reply(new TextContent(Notes), 650),
            { Kind: Kind.Original } => Reply(ReadCall("c1"), originalTokens),
            { Rounds: 0 } => Reply(ReadCall($"c{request.FreshSessions + 1}"), freshTokens),
            _ => Reply(new TextContent("Done."), freshTokens + 50)
        };

    private string[] HandoffFiles() =>
        Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs).Order(StringComparer.Ordinal).ToArray() : [];

    private string Relative(string path) => Path.GetRelativePath(_projectRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    private string[] SessionIds() => Directory.GetFiles(SessionFolder, "*.jsonl")
        .Where(path => !path.EndsWith(".log.jsonl", StringComparison.Ordinal))
        .Select(Path.GetFileNameWithoutExtension).ToArray()!;

    private static List<JsonElement> FileLines(string path) =>
        File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    private List<JsonElement> HandoffEvents(string sessionId) =>
        FileLines(SessionStore.PathFor(SessionFolder, sessionId))
            .Where(l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "handoff").ToList();

    private static JsonElement[] Events(string stdout) =>
        stdout.TrimEnd('\n').Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static string[] Types(JsonElement[] events) => events.Select(e => e.GetProperty("type").GetString()!).ToArray();

    [Fact]
    public void Threshold_WritesAnUnreviewedHandoff_ContinuesInAFreshSession_AndExits0()
    {
        WriteSettings();
        Script(request => Threshold(request));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes", "--mode", "edit");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);

        // Original read, notes, fresh read, fresh answer: the original's second request is never sent.
        Assert.Equal(4, _requests.Count);

        string file = Assert.Single(HandoffFiles());
        string relative = Relative(file);
        string text = File.ReadAllText(file);
        Assert.Matches(@"^---\nsourceSession: [0-9a-f-]{36}\ncreated: [0-9TZ:-]+\nreviewed: false\n---\n", text);
        Assert.Contains("## Original task\n\nRead notes\n", text);
        Assert.EndsWith("## Notes\n\n" + Notes + "\n", text);

        // Both session files hold the same link.
        var ids = SessionIds();
        Assert.Equal(2, ids.Length);
        string oldId = text.Split('\n')[1]["sourceSession: ".Length..];
        string newId = Assert.Single(ids, id => id != oldId);
        foreach (var e in new[] { Assert.Single(HandoffEvents(oldId)), Assert.Single(HandoffEvents(newId)) })
        {
            Assert.Equal(oldId, e.GetProperty("from").GetString());
            Assert.Equal(newId, e.GetProperty("to").GetString());
            Assert.Equal(relative, e.GetProperty("file").GetString());
        }
        Assert.Contains($"handoff: wrote {relative}; continuing in session {newId}\n", stderr);

        // The fresh session's first user message: the mode block, the handoff block and the continue prompt.
        var freshUser = _requests[2].Single(m => m.Role == ChatRole.User).Text;
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\n" + Handoff.ContextBlock(text) + "\n" + Handoff.ContinuePrompt, freshUser);
        Assert.Equal(2, _requests[2].Count);

        // Resuming the old session shows its history plus the notes request and answer, nothing more.
        var (store, loaded) = SessionStore.Open(SessionStore.PathFor(SessionFolder, oldId));
        store.Dispose();
        var messages = loaded.Units.SelectMany(u => u.Messages).ToList();
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.User, ChatRole.Assistant],
            messages.Select(m => m.Role));
        Assert.Equal(Handoff.NotesPrompt, messages[3].Text);
        Assert.Equal(Notes, messages[4].Text);
    }

    [Fact]
    public void Jsonl_StreamsTheNotesTheHandoffAndTheFreshSessionsToolEvents()
    {
        WriteSettings();
        Script(request => Threshold(request));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes", "--output-format", "jsonl");

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal(
        [
            "start",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant",
            "handoff",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant",
            "result"
        ], Types(events));

        string oldId = events[0].GetProperty("sessionId").GetString()!;
        var handoff = events[7];
        string newId = handoff.GetProperty("to").GetString()!;
        Assert.Equal(oldId, handoff.GetProperty("from").GetString());
        Assert.NotEqual(oldId, newId);
        Assert.Equal(Relative(Assert.Single(HandoffFiles())), handoff.GetProperty("file").GetString());
        Assert.Equal(Notes, events[6].GetProperty("text").GetString());
        Assert.Equal(650, events[5].GetProperty("inputTokens").GetInt64());
        Assert.Equal("c2", events[10].GetProperty("id").GetString());
        Assert.Equal("c2", events[11].GetProperty("id").GetString());
        Assert.Equal("Done.", events[^1].GetProperty("text").GetString());
        Assert.DoesNotContain("handoff: wrote", stderr);
        Assert.Single(HandoffEvents(oldId));
        Assert.Single(HandoffEvents(newId));
    }

    [Fact]
    public void Jsonl_ACallInTheNotesResponse_StreamsAsNotExecuted_BeforeTheHandoff()
    {
        static async IAsyncEnumerable<ChatResponseUpdate> NotesWithCall(FunctionCallContent call)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(Notes)] };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [call, new UsageContent(new UsageDetails { InputTokenCount = 650, OutputTokenCount = 5 })]
            };
        }

        WriteSettings();
        Script(request => request.Kind == Kind.Notes ? NotesWithCall(ReadCall("n1")) : Threshold(request));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes", "--output-format", "jsonl");

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal(
        [
            "start",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant", "toolCall", "toolResult",
            "handoff",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant",
            "result"
        ], Types(events));
        Assert.Equal(Notes, events[6].GetProperty("text").GetString());
        Assert.Equal("n1", events[7].GetProperty("id").GetString());
        Assert.Equal("n1", events[8].GetProperty("id").GetString());
        Assert.Equal("notExecuted", events[8].GetProperty("outcome").GetString());
        Assert.Equal(TurnLoop.NotExecutedResult, events[8].GetProperty("result").GetString());
        Assert.Equal(Relative(Assert.Single(HandoffFiles())), events[9].GetProperty("file").GetString());
    }

    [Fact]
    public void Rejection_SkipsTheNotes_AndContinues()
    {
        WriteSettings(handoffPercent: null);
        Script(request => request.Kind switch
        {
            Kind.Original when request.Rounds == 0 => Reply(ReadCall("c1"), 100),
            Kind.Original => Reject(),
            Kind.Notes => throw new InvalidOperationException("no notes request expected"),
            _ => Reply(new TextContent("Done."), 100)
        });

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Equal(3, _requests.Count);
        Assert.Contains("Error: " + TooLong, stderr);
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("reviewed: false\n", text);
        Assert.EndsWith("## Notes\n\nThe model's notes are missing: the context is too full for the model to write them\n", text);
        Assert.Contains("handoff: wrote .agents/handoffs/", stderr);
    }

    [Fact]
    public void FullContext_SkipsTheNotes()
    {
        WriteSettings();
        Script(request => request.Kind == Kind.Notes
            ? throw new InvalidOperationException("no notes request expected")
            : Threshold(request, originalTokens: 1000));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Contains("the context is too full for the model to write them", File.ReadAllText(Assert.Single(HandoffFiles())));
    }

    [Fact]
    public void NotesRejectedAsTooLong_SayTheContextIsTooFull()
    {
        WriteSettings();
        Script(request => request.Kind == Kind.Notes ? Reject() : Threshold(request));

        var (exitCode, _, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.EndsWith("The model's notes are missing: the context is too full for the model to write them\n",
            File.ReadAllText(Assert.Single(HandoffFiles())));
    }

    [Fact]
    public void Limit_AnotherCrossingInTheFreshSession_Exits1_WithoutASecondFile()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => Threshold(request, freshTokens: 900));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.Equal(1, exitCode);
        Assert.Equal("", stdout);
        Assert.Contains("Error: the run reached context.maxHandoffs (1) and cannot hand off again\n", stderr);
        Assert.Single(HandoffFiles());
        // Original read, notes, the fresh session's read; nothing after it.
        Assert.Equal(3, _requests.Count);
    }

    [Fact]
    public void Limit_InJsonl_EndsWithAnErrorEvent()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => Threshold(request, freshTokens: 900));

        var (exitCode, stdout, _) = Run("-p", "Read notes", "--output-format", "jsonl");

        Assert.Equal(1, exitCode);
        var events = Events(stdout);
        Assert.Single(events, e => e.GetProperty("type").GetString() == "handoff");
        var error = events[^1];
        Assert.Equal("error", error.GetProperty("type").GetString());
        Assert.Equal("the run reached context.maxHandoffs (1) and cannot hand off again", error.GetProperty("message").GetString());
        Assert.False(error.GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public void MaxHandoffsZero_TheFirstCrossingExits1_WithoutAFile()
    {
        WriteSettings(maxHandoffs: 0);
        Script(request => Threshold(request));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.Equal(1, exitCode);
        Assert.Equal("", stdout);
        Assert.Contains("Error: the run reached context.maxHandoffs (0) and cannot hand off again\n", stderr);
        Assert.Empty(HandoffFiles());
        Assert.Single(_requests);
        Assert.Single(SessionIds());
    }

    [Fact]
    public void NoWindow_NeverHandsOffByThreshold()
    {
        WriteSettings(contextWindow: null, handoffPercent: 1);
        Script(request => request.Rounds == 0 ? Reply(ReadCall("c1"), 999_999) : Reply(new TextContent("Done."), 999_999));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Empty(HandoffFiles());
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public void FinalAnswerOverTheThreshold_IsDelivered_WithoutAHandoff()
    {
        WriteSettings();
        Script(_ => Reply(new TextContent("Done."), 990));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Empty(HandoffFiles());
        Assert.Single(_requests);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamThenFail(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };
        throw new CodeNinja.Providers.TurnFailureException("stream failed: context_length_exceeded");
    }

    [Fact]
    public void Jsonl_ARejectionAfterStreamedText_HandsOff_WithoutGluingThatText()
    {
        WriteSettings(handoffPercent: null);
        Script(request => request.Kind switch
        {
            Kind.Original when request.Rounds == 0 => Reply(ReadCall("c1"), 100),
            Kind.Original => StreamThenFail("REJECTED-PARTIAL"),
            Kind.Notes => throw new InvalidOperationException("no notes request expected"),
            _ => Reply(new TextContent("Done."), 100)
        });

        var (exitCode, stdout, stderr) = Run("-p", "Read notes", "--output-format", "jsonl");

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        string[] types = Types(events);
        int handoff = Array.IndexOf(types, "handoff");
        Assert.True(handoff > 0, stdout);
        Assert.DoesNotContain("error", types);
        Assert.Equal("result", types[^1]);
        var freshAssistant = events.Skip(handoff).First(e => e.GetProperty("type").GetString() == "assistant");
        Assert.Equal("Done.", freshAssistant.GetProperty("text").GetString());
        Assert.DoesNotContain("REJECTED-PARTIAL", stdout);
    }

    /// <summary>The original turn reads at <paramref name="tokens"/> and then answers; nothing else reads.</summary>
    private IAsyncEnumerable<ChatResponseUpdate> ReadOnceAt(Request request, long tokens) => request switch
    {
        { Kind: Kind.Notes } => Reply(new TextContent(Notes), tokens),
        { Kind: Kind.Original, Rounds: 0 } => Reply(ReadCall("c1"), tokens),
        _ => Reply(new TextContent("Done."), 100)
    };

    [Fact]
    public void ExactlyAtTheThreshold_DoesNotHandOff()
    {
        WriteSettings(handoffPercent: 50);
        Script(request => ReadOnceAt(request, 500));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Empty(HandoffFiles());
        Assert.Equal(2, _requests.Count);
    }

    [Theory]
    [InlineData(810, true)]
    [InlineData(790, false)]
    public void TheDefaultHandoffPercentIs80(long tokens, bool handsOff)
    {
        WriteSettings(handoffPercent: null);
        Script(request => ReadOnceAt(request, tokens));

        var (exitCode, stdout, stderr) = Run("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Equal(handsOff ? 1 : 0, HandoffFiles().Length);
        Assert.Equal(handsOff ? 3 : 2, _requests.Count);
    }

    [Fact]
    public void Jsonl_ARejectionWithTheLimitReached_EndsWithTheMaxHandoffsError()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => request.Kind == Kind.Notes
            ? throw new InvalidOperationException("no notes request expected")
            : Reject());

        var (exitCode, stdout, _) = Run("-p", "Read notes", "--output-format", "jsonl");

        Assert.Equal(1, exitCode);
        var events = Events(stdout);
        Assert.Single(events, e => e.GetProperty("type").GetString() == "handoff");
        Assert.Single(HandoffFiles());
        var error = events[^1];
        Assert.Equal("error", error.GetProperty("type").GetString());
        Assert.Equal("the run reached context.maxHandoffs (1) and cannot hand off again", error.GetProperty("message").GetString());
        Assert.False(error.GetProperty("cancelled").GetBoolean());
        Assert.Single(events, e => e.GetProperty("type").GetString() == "error");
    }
}
