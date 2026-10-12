using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR28 through <see cref="Program.Main"/>: a one-shot run that hands off to a fresh session by itself, in text and jsonl
/// mode, after a round over <c>context.handoffPercent</c> and past the session's starting fill or a too-long rejection,
/// and the <c>context.maxHandoffs</c> limit. The scripted model tells the sessions apart by their messages: the notes request ends with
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

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(params string[] args)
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
            int exitCode = await Program.Main(args);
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
    /// The threshold script: each request of a session's turn reads once per entry of its token list, reporting that
    /// entry as its prompt tokens, and then answers <c>Done.</c> at the last entry plus 50. The original turn's list is
    /// <paramref name="original"/> (default 100, then 600: it starts under the threshold and crosses on its second
    /// round), each fresh session's is <paramref name="fresh"/> (default 200), and the notes come back at 650. The first
    /// read of session <c>n</c> (the original is 1) has the id <c>c&lt;n&gt;</c>, a later one <c>c&lt;n&gt;.&lt;round&gt;</c>.
    /// </summary>
    private IAsyncEnumerable<ChatResponseUpdate> Threshold(Request request, long[]? original = null, long[]? fresh = null)
    {
        if (request.Kind == Kind.Notes)
        {
            return Reply(new TextContent(Notes), 650);
        }
        long[] reads = request.Kind == Kind.Original ? original ?? [100, 600] : fresh ?? [200];
        if (request.Rounds < reads.Length)
        {
            string id = request.Rounds == 0 ? $"c{request.FreshSessions + 1}" : $"c{request.FreshSessions + 1}.{request.Rounds}";
            return Reply(ReadCall(id), reads[request.Rounds]);
        }
        return Reply(new TextContent("Done."), reads[^1] + 50);
    }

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
    public async Task Threshold_WritesAnUnreviewedHandoff_ContinuesInAFreshSession_AndExits0()
    {
        WriteSettings();
        Script(request => Threshold(request));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes", "--mode", "edit");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);

        // Two original reads, notes, fresh read, fresh answer: the original's third request is never sent.
        Assert.Equal(5, _requests.Count);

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
        var freshUser = _requests[3].Single(m => m.Role == ChatRole.User).Text;
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\n" + Handoff.ContextBlock(text) + "\n" + Handoff.ContinuePrompt, freshUser);
        Assert.Equal(2, _requests[3].Count);

        // Resuming the old session shows its history plus the notes request and answer, nothing more.
        var (store, loaded) = SessionStore.Open(SessionStore.PathFor(SessionFolder, oldId));
        store.Dispose();
        var messages = loaded.Units.SelectMany(u => u.Messages).ToList();
        Assert.Equal(
            [ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant, ChatRole.Tool, ChatRole.User, ChatRole.Assistant],
            messages.Select(m => m.Role));
        Assert.Equal(Handoff.NotesPrompt, messages[5].Text);
        Assert.Equal(Notes, messages[6].Text);
    }

    [Fact]
    public async Task Jsonl_StreamsTheNotesTheHandoffAndTheFreshSessionsToolEvents()
    {
        WriteSettings();
        Script(request => Threshold(request));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes", "--output-format", "jsonl");

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal(
        [
            "start",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant",
            "handoff",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant",
            "result"
        ], Types(events));

        string oldId = events[0].GetProperty("sessionId").GetString()!;
        var handoff = events[11];
        string newId = handoff.GetProperty("to").GetString()!;
        Assert.Equal(oldId, handoff.GetProperty("from").GetString());
        Assert.NotEqual(oldId, newId);
        Assert.Equal(Relative(Assert.Single(HandoffFiles())), handoff.GetProperty("file").GetString());
        Assert.Equal(Notes, events[10].GetProperty("text").GetString());
        Assert.Equal(650, events[9].GetProperty("inputTokens").GetInt64());
        Assert.Equal("c2", events[14].GetProperty("id").GetString());
        Assert.Equal("c2", events[15].GetProperty("id").GetString());
        Assert.Equal("Done.", events[^1].GetProperty("text").GetString());
        Assert.DoesNotContain("handoff: wrote", stderr);
        Assert.Single(HandoffEvents(oldId));
        Assert.Single(HandoffEvents(newId));
    }

    [Fact]
    public async Task Jsonl_ACallInTheNotesResponse_StreamsAsNotExecuted_BeforeTheHandoff()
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

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes", "--output-format", "jsonl");

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal(
        [
            "start",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant", "toolCall", "toolResult",
            "handoff",
            "usage", "assistant", "toolCall", "toolResult",
            "usage", "assistant",
            "result"
        ], Types(events));
        Assert.Equal(Notes, events[10].GetProperty("text").GetString());
        Assert.Equal("n1", events[11].GetProperty("id").GetString());
        Assert.Equal("n1", events[12].GetProperty("id").GetString());
        Assert.Equal("notExecuted", events[12].GetProperty("outcome").GetString());
        Assert.Equal(TurnLoop.NotExecutedResult, events[12].GetProperty("result").GetString());
        Assert.Equal(Relative(Assert.Single(HandoffFiles())), events[13].GetProperty("file").GetString());
    }

    [Fact]
    public async Task Rejection_SkipsTheNotes_AndContinues()
    {
        WriteSettings(handoffPercent: null);
        Script(request => request.Kind switch
        {
            Kind.Original when request.Rounds == 0 => Reply(ReadCall("c1"), 100),
            Kind.Original => Reject(),
            Kind.Notes => throw new InvalidOperationException("no notes request expected"),
            _ => Reply(new TextContent("Done."), 100)
        });

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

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
    public async Task FullContext_SkipsTheNotes()
    {
        WriteSettings();
        Script(request => request.Kind == Kind.Notes
            ? throw new InvalidOperationException("no notes request expected")
            : Threshold(request, original: [100, 1000]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Contains("the context is too full for the model to write them", File.ReadAllText(Assert.Single(HandoffFiles())));
    }

    [Fact]
    public async Task NotesRejectedAsTooLong_SayTheContextIsTooFull()
    {
        WriteSettings();
        Script(request => request.Kind == Kind.Notes ? Reject() : Threshold(request));

        var (exitCode, _, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.EndsWith("The model's notes are missing: the context is too full for the model to write them\n",
            File.ReadAllText(Assert.Single(HandoffFiles())));
    }

    [Fact]
    public async Task Limit_AnotherCrossingInTheFreshSession_Continues_WithoutASecondFile_AndExits0()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => Threshold(request, fresh: [200, 900]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.DoesNotContain("maxHandoffs", stderr);
        Assert.DoesNotContain("Error:", stderr);
        Assert.Single(HandoffFiles());
        Assert.Equal(2, SessionIds().Length);
        // Two original reads, notes, then the fresh session's two reads and its answer, all in that session.
        Assert.Equal(6, _requests.Count);
        Assert.EndsWith(Handoff.ContinuePrompt, _requests[^1].Single(m => m.Role == ChatRole.User).Text);
    }

    [Fact]
    public async Task Limit_InJsonl_ContinuesToTheResult_WithoutASecondHandoff()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => Threshold(request, fresh: [200, 900]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes", "--output-format", "jsonl");

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Single(events, e => e.GetProperty("type").GetString() == "handoff");
        Assert.DoesNotContain("error", Types(events));
        var result = events[^1];
        Assert.Equal("result", result.GetProperty("type").GetString());
        Assert.Equal("Done.", result.GetProperty("text").GetString());
        Assert.Single(HandoffFiles());
    }

    [Fact]
    public async Task MaxHandoffsZero_ACrossingDoesNotHandOff_AndTheRunCompletes()
    {
        WriteSettings(maxHandoffs: 0);
        Script(request => Threshold(request));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.DoesNotContain("Error:", stderr);
        Assert.Empty(HandoffFiles());
        // Both reads and the answer, all in the original session.
        Assert.Equal(3, _requests.Count);
        Assert.Single(SessionIds());
    }

    [Fact]
    public async Task StartingFill_OverTheThreshold_ThatDoesNotGrow_NeverHandsOff()
    {
        WriteSettings(handoffPercent: 10);
        Script(request => Threshold(request, original: [300, 300]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Empty(HandoffFiles());
        Assert.Equal(3, _requests.Count);
        Assert.Single(SessionIds());
    }

    [Fact]
    public async Task StartingFill_OverTheThreshold_ThatGrows_HandsOffAfterThatRound()
    {
        WriteSettings(handoffPercent: 10);
        Script(request => Threshold(request, original: [300, 350, 400]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Single(HandoffFiles());
        // Two original reads, notes, fresh read, fresh answer: the original's third read is never sent.
        Assert.Equal(5, _requests.Count);
        Assert.Equal(Handoff.NotesPrompt, _requests[2][^1].Text);
    }

    [Fact]
    public async Task StartingFill_AFreshSessionOverTheThresholdAtItsStart_Continues()
    {
        WriteSettings();
        Script(request => Threshold(request, fresh: [900, 900]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        // Below the limit, yet the fresh session never grows past its starting fill, so it never hands off again.
        Assert.Single(HandoffFiles());
        Assert.Equal(6, _requests.Count);
    }

    [Fact]
    public async Task StartingFill_FreshSessionsThatStartOverTheThresholdAndGrow_HandOffUpToTheLimit_ThenContinue()
    {
        WriteSettings(maxHandoffs: 2);
        Script(request => Threshold(request, fresh: [900, 950]));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.DoesNotContain("Error:", stderr);
        Assert.Equal(2, HandoffFiles().Length);
        Assert.Equal(3, SessionIds().Length);
        // Original 2 reads, notes, first fresh 2 reads, notes, second fresh 2 reads and its answer.
        Assert.Equal(9, _requests.Count);
    }

    [Fact]
    public async Task Limit_ReachedByTheThreshold_ThenARejection_Exits1_WithTheMaxHandoffsError()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => request is { Kind: Kind.Fresh }
            ? request.Rounds == 0 ? Reply(ReadCall("c2"), 200) : Reject()
            : Threshold(request));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.Equal(1, exitCode);
        Assert.Equal("", stdout);
        Assert.Contains("Error: the run reached context.maxHandoffs (1) and cannot hand off again\n", stderr);
        Assert.Single(HandoffFiles());
    }

    [Fact]
    public async Task NoWindow_NeverHandsOffByThreshold()
    {
        WriteSettings(contextWindow: null, handoffPercent: 1);
        Script(request => request.Rounds == 0 ? Reply(ReadCall("c1"), 999_999) : Reply(new TextContent("Done."), 999_999));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Empty(HandoffFiles());
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public async Task FinalAnswerOverTheThreshold_IsDelivered_WithoutAHandoff()
    {
        WriteSettings();
        Script(_ => Reply(new TextContent("Done."), 990));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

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
    public async Task Jsonl_ARejectionAfterStreamedText_HandsOff_WithoutGluingThatText()
    {
        WriteSettings(handoffPercent: null);
        Script(request => request.Kind switch
        {
            Kind.Original when request.Rounds == 0 => Reply(ReadCall("c1"), 100),
            Kind.Original => StreamThenFail("REJECTED-PARTIAL"),
            Kind.Notes => throw new InvalidOperationException("no notes request expected"),
            _ => Reply(new TextContent("Done."), 100)
        });

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes", "--output-format", "jsonl");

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

    /// <summary>
    /// The original turn reads at 100, its starting fill, then at <paramref name="tokens"/>, and then answers; nothing
    /// else reads.
    /// </summary>
    private IAsyncEnumerable<ChatResponseUpdate> ReadTwiceUpTo(Request request, long tokens) => request switch
    {
        { Kind: Kind.Notes } => Reply(new TextContent(Notes), tokens),
        { Kind: Kind.Original, Rounds: 0 } => Reply(ReadCall("c1"), 100),
        { Kind: Kind.Original, Rounds: 1 } => Reply(ReadCall("c1.1"), tokens),
        _ => Reply(new TextContent("Done."), 100)
    };

    [Fact]
    public async Task ExactlyAtTheThreshold_DoesNotHandOff()
    {
        WriteSettings(handoffPercent: 50);
        Script(request => ReadTwiceUpTo(request, 500));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Empty(HandoffFiles());
        Assert.Equal(3, _requests.Count);
    }

    [Theory]
    [InlineData(810, true)]
    [InlineData(790, false)]
    public async Task TheDefaultHandoffPercentIs80(long tokens, bool handsOff)
    {
        WriteSettings(handoffPercent: null);
        Script(request => ReadTwiceUpTo(request, tokens));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Equal(handsOff ? 1 : 0, HandoffFiles().Length);
        Assert.Equal(handsOff ? 4 : 3, _requests.Count);
    }

    [Fact]
    public async Task ARejectionWithTheLimitReached_Exits1_WithTheMaxHandoffsError()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => request.Kind == Kind.Notes
            ? throw new InvalidOperationException("no notes request expected")
            : Reject());

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.Equal(1, exitCode);
        Assert.Equal("", stdout);
        Assert.Contains("Error: the run reached context.maxHandoffs (1) and cannot hand off again\n", stderr);
        Assert.Single(HandoffFiles());
        Assert.Equal(2, SessionIds().Length);
    }

    [Fact]
    public async Task Jsonl_ARejectionWithTheLimitReached_EndsWithTheMaxHandoffsError()
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => request.Kind == Kind.Notes
            ? throw new InvalidOperationException("no notes request expected")
            : Reject());

        var (exitCode, stdout, _) = await RunAsync("-p", "Read notes", "--output-format", "jsonl");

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
