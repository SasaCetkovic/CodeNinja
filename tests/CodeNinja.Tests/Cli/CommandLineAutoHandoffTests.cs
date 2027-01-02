using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR28 through <see cref="ProgramHarness"/>: a one-shot run that hands off to a fresh session by itself, in text and
/// jsonl mode, after a round over <c>context.handoffPercent</c> and past the session's starting fill or a too-long
/// rejection, and the <c>context.maxHandoffs</c> limit. The scripted model tells the sessions apart by their messages:
/// the notes request ends with <see cref="Handoff.NotesPrompt"/>, and a fresh session's first user message carries the
/// handoff block.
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
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly List<List<ChatMessage>> _requests = [];
    private Func<Request, IAsyncEnumerable<ChatResponseUpdate>> _answer = _ => throw new InvalidOperationException("no script");

    public CommandLineAutoHandoffTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, "notes.txt"), "first line\n");

        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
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
            ["name"] = "mock",
            ["type"] = "main",
            ["provider"] = "mock",
            ["model"] = "mock-model"
        };
        if (contextWindow is int window) profile["contextWindow"] = window;
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), JsonSerializer.Serialize(new
        {
            defaultProfile = "mock",
            providers = new { mock = new { endpoint = "https://mock.example.com", apiKey = "mock-key" } },
            profiles = new[] { profile },
            context
        }, TestJson.Options));
    }

    private Task<ProgramHarness.Result> RunAsync(params string[] args) =>
        ProgramHarness.RunAsync(args, clientFactory: _ => new ScriptedClient(Answer), stateHome: _stateHome);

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

    /// <summary>Makes the model record each request and answer it through <paramref name="answer"/>.</summary>
    private void Script(Func<Request, IAsyncEnumerable<ChatResponseUpdate>> answer) => _answer = answer;

    private IAsyncEnumerable<ChatResponseUpdate> Answer(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        lock (_requests) _requests.Add(list);
        var users = list.Where(m => m.Role == ChatRole.User).ToList();
        bool fresh = users[0].Text.Contains("<cn-context kind=\"handoff\">", StringComparison.Ordinal);
        var kind = users[^1].Text == Handoff.NotesPrompt ? Kind.Notes : fresh ? Kind.Fresh : Kind.Original;
        int rounds = list.SkipWhile(m => m != users[^1]).Count(m => m.Role == ChatRole.Tool);
        int freshSessions = list.Count(m => m.Role == ChatRole.User && m.Text.Contains(Handoff.ContinuePrompt));
        return _answer(new Request(kind, rounds, freshSessions));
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
    /// entry as its prompt tokens, and then answers <c>Done.</c> at the last entry plus 50 (an empty list answers at
    /// once, at 990). The original turn's list is <paramref name="original"/> (default 100, then 600: it starts under
    /// the threshold and crosses on its second round), each fresh session's is <paramref name="fresh"/> (default 200),
    /// and the notes come back at 650. The first read of session <c>n</c> (the original is 1) has the id
    /// <c>c&lt;n&gt;</c>, a later one <c>c&lt;n&gt;.&lt;round&gt;</c>.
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
        return Reply(new TextContent("Done."), reads.Length == 0 ? 990 : reads[^1] + 50);
    }

    private string[] HandoffFiles() =>
        Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs).Order(StringComparer.Ordinal).ToArray() : [];

    private string Relative(string path) => Path.GetRelativePath(_projectRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    private string[] SessionIds() => SessionFiles.All(SessionFolder).Select(SessionFiles.IdOf).ToArray();

    private IReadOnlyList<JsonElement> HandoffEvents(string sessionId) =>
        SessionFiles.Events(Path.Combine(SessionFolder, sessionId + ".jsonl"), "handoff");

    private static JsonElement[] Events(string stdout) =>
        stdout.TrimEnd('\n').Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static string[] Types(JsonElement[] events) => events.Select(e => e.GetProperty("type").GetString()!).ToArray();

    [Fact]
    public async Task SystemPromptSurvivesNotesAndAutomaticContinuationWithoutBeingStored()
    {
        WriteSettings();
        Script(request => Threshold(request));
        const string system = "literal-override-only";
        var run = await RunAsync("-p", "Read notes", "--system-prompt", system);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(5, _requests.Count);
        Assert.All(_requests, messages => Assert.Equal(system, Assert.Single(messages, m => m.Role == ChatRole.System).Text));
        Assert.DoesNotContain(system, File.ReadAllText(Assert.Single(HandoffFiles())));
        Assert.All(SessionFiles.All(SessionFolder), path => Assert.DoesNotContain(system, File.ReadAllText(path)));
    }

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
        Assert.Contains("\nRead notes\n", text);
        Assert.EndsWith(Notes + "\n", text);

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
        Assert.Contains(relative, stderr);
        Assert.Contains(newId, stderr);

        // The fresh session starts on one user message: the edit mode block, then the handoff file's text.
        var freshUser = Assert.Single(_requests[3], m => m.Role == ChatRole.User).Text;
        Assert.StartsWith(AgentMode.Edit.ContextBlock(), freshUser);
        Assert.Contains(Notes, freshUser);
        Assert.Equal(2, _requests[3].Count);

        // Resuming the old session shows its history plus the notes request and answer, nothing more.
        var messages = SessionFiles.Transcript(Path.Combine(SessionFolder, oldId + ".jsonl"));
        Assert.Equal(
            [ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant, ChatRole.Tool, ChatRole.User, ChatRole.Assistant],
            messages.Select(m => m.Role));
        Assert.Equal(Notes, messages[6].Text);
    }

    // The notes response here also carries a call: it streams as not executed, before the handoff event.
    [Fact]
    public async Task Jsonl_StreamsTheNotesTheHandoffAndTheFreshSessionsToolEvents()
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

        string oldId = events[0].GetProperty("sessionId").GetString()!;
        Assert.Equal(650, events[9].GetProperty("inputTokens").GetInt64());
        Assert.Equal("handoff", events[9].GetProperty("purpose").GetString());
        Assert.Equal(oldId, events[9].GetProperty("sessionId").GetString());
        Assert.Equal(3, SessionFiles.Lines(Path.Combine(SessionFolder, oldId + ".usage")).Count);
        Assert.Equal(2, SessionFiles.Lines(Path.Combine(SessionFolder, events[14].GetProperty("sessionId").GetString() + ".usage")).Count);
        Assert.Equal(Notes, events[10].GetProperty("text").GetString());
        Assert.Equal("n1", events[11].GetProperty("id").GetString());
        Assert.Equal("n1", events[12].GetProperty("id").GetString());
        Assert.Equal("notExecuted", events[12].GetProperty("outcome").GetString());
        var handoff = events[13];
        string newId = handoff.GetProperty("to").GetString()!;
        Assert.Equal(oldId, handoff.GetProperty("from").GetString());
        Assert.NotEqual(oldId, newId);
        Assert.Equal(Relative(Assert.Single(HandoffFiles())), handoff.GetProperty("file").GetString());
        Assert.Equal("c2", events[16].GetProperty("id").GetString());
        Assert.Equal("c2", events[17].GetProperty("id").GetString());
        Assert.Equal("Done.", events[^1].GetProperty("text").GetString());
        Assert.DoesNotContain(newId, stderr);
        Assert.Single(HandoffEvents(oldId));
        Assert.Single(HandoffEvents(newId));
    }

    // A too-long rejection, or a context already full at the crossing, leaves no room for the notes request: the run
    // hands off without it, and the file says the notes are missing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectionOrFullContext_HandsOffWithoutTheNotesRequest(bool rejection)
    {
        WriteSettings(handoffPercent: rejection ? null : 50);
        Script(request => request.Kind switch
        {
            Kind.Notes => throw new InvalidOperationException("no notes request expected"),
            Kind.Original when rejection && request.Rounds == 0 => Reply(ReadCall("c1"), 100),
            Kind.Original when rejection => Reject(),
            _ when rejection => Reply(new TextContent("Done."), 100),
            _ => Threshold(request, original: [100, 1000])
        });

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.DoesNotContain(_requests, request => request[^1].Text == Handoff.NotesPrompt);
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("reviewed: false\n", text);
        Assert.DoesNotContain(Notes, text);
        Assert.Contains("missing", text);
        Assert.Equal(2, SessionIds().Length);
    }

    // A session's starting fill (its first report) may already be over the threshold: only a later round that grows past
    // it hands off, in the original and in each fresh session up to maxHandoffs. A final answer over the threshold is
    // always delivered.
    [Theory]
    [InlineData(10, null, new long[] { 300, 300 }, new long[] { 200 }, 0, 3)]
    [InlineData(10, null, new long[] { 300, 350, 400 }, new long[] { 200 }, 1, 5)]
    [InlineData(50, null, new long[] { 100, 600 }, new long[] { 900, 900 }, 1, 6)]
    [InlineData(50, 2, new long[] { 100, 600 }, new long[] { 900, 950 }, 2, 9)]
    [InlineData(50, null, new long[0], new long[] { 200 }, 0, 1)]
    public async Task StartingFill_OverTheThreshold_HandsOffOnlyOnceTheFillGrows_AndTheFinalAnswerIsDelivered(
        int handoffPercent, int? maxHandoffs, long[] original, long[] fresh, int handoffs, int requests)
    {
        WriteSettings(handoffPercent: handoffPercent, maxHandoffs: maxHandoffs);
        Script(request => Threshold(request, original, fresh));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.Equal(handoffs, HandoffFiles().Length);
        Assert.Equal(handoffs + 1, SessionIds().Length);
        Assert.Equal(requests, _requests.Count);
    }

    // Past maxHandoffs, here 1 or 0, a crossing continues in the session it happens in: no new file or session.
    [Theory]
    [InlineData(1, new long[] { 200, 900 }, 1, 6)]
    [InlineData(0, new long[] { 200 }, 0, 3)]
    public async Task Limit_ACrossingPastMaxHandoffs_ContinuesInTheSession_AndExits0(int maxHandoffs, long[] fresh, int handoffs, int requests)
    {
        WriteSettings(maxHandoffs: maxHandoffs);
        Script(request => Threshold(request, fresh: fresh));

        var (exitCode, stdout, stderr) = await RunAsync("-p", "Read notes");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Done.\n", stdout);
        Assert.DoesNotContain("maxHandoffs", stderr);
        Assert.DoesNotContain("Error:", stderr);
        Assert.Equal(handoffs, HandoffFiles().Length);
        Assert.Equal(handoffs + 1, SessionIds().Length);
        Assert.Equal(requests, _requests.Count);
    }

    // A rejection once maxHandoffs (1) is used up, reached by an earlier rejection or by the threshold, cannot hand off
    // again: exit 1 with the maxHandoffs error, on stderr in text mode and as the stream's last event in jsonl.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ARejectionWithTheLimitReached_Exits1_WithTheMaxHandoffsError(bool byThreshold, bool jsonl)
    {
        WriteSettings(maxHandoffs: 1);
        Script(request => (byThreshold, request) switch
        {
            (true, { Kind: Kind.Fresh, Rounds: 0 }) => Reply(ReadCall("c2"), 200),
            (true, { Kind: Kind.Fresh }) => Reject(),
            (true, _) => Threshold(request),
            (false, { Kind: Kind.Notes }) => throw new InvalidOperationException("no notes request expected"),
            _ => Reject()
        });

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "Read notes", .. jsonl ? ["--output-format", "jsonl"] : Array.Empty<string>()]);

        Assert.Equal(1, exitCode);
        Assert.Single(HandoffFiles());
        Assert.Equal(2, SessionIds().Length);
        if (jsonl)
        {
            var events = Events(stdout);
            Assert.Single(events, e => e.GetProperty("type").GetString() == "handoff");
            var error = Assert.Single(events, e => e.GetProperty("type").GetString() == "error");
            Assert.Equal("error", Types(events)[^1]);
            Assert.Contains("context.maxHandoffs", error.GetProperty("message").GetString());
            Assert.False(error.GetProperty("canceled").GetBoolean());
        }
        else
        {
            Assert.Equal("", stdout);
            Assert.Contains("context.maxHandoffs", stderr);
        }
    }
}
