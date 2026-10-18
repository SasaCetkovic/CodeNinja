using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// A free-form value of a type no metadata covers becomes its text during a REPL turn, which goes on, and the session
/// log records the type in one <c>serialization-fallback</c> line per type, however often it falls back.
/// </summary>
public sealed class ReplSerializationFallbackTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-fallback-repl-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Settings Settings() => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"))
        },
        Jev: new JevSettings(ApiKey: ""));

    private Task<Repl> CreateAsync(TextReader input, Func<IChatClient>? client = null)
    {
        Directory.CreateDirectory(Project);
        var settings = Settings();
        return TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new ConsoleTerminal(input, new StringWriter(), new StringWriter()),
            new ReplOptions
            {
                ClientFactory = _ => client?.Invoke() ?? new OpaqueCallThenAnswer(),
                SessionFolder = Sessions,
                UserHomeOverride = Path.Combine(_root, "home"),
                XdgConfigHomeOverride = Path.Combine(_root, "config")
            });
    }

    /// <summary>The <c>serialization-fallback</c> lines of a session's diagnostics log.</summary>
    private List<JsonElement> FallbackLines(string sessionId)
    {
        string log = Path.Combine(Sessions, sessionId + ".log.jsonl");
        return File.ReadLines(log).Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(l => l.GetProperty("kind").GetString() == "serialization-fallback")
            .ToList();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpaqueCallArguments_AreTheirTextInTheSessionFile_AndTheLogRecordsTheTypeOnce(bool oneShot)
    {
        using var fallback = TestJson.ExpectTextFallback();
        await using (var repl = await CreateAsync(new StringReader("first\nsecond\n/exit\n")))
        {
            Assert.Equal(0, oneShot ? await repl.RunOneShotAsync("first") : await repl.RunAsync());
        }

        // Every turn answered, each after its call's error result.
        int turns = oneShot ? 1 : 2;
        string session = SessionFiles.Single(Sessions);
        var transcript = SessionFiles.Transcript(session);
        Assert.Equal(turns, transcript.Count(m => m.Role == ChatRole.Assistant && m.Text == "done"));
        Assert.Equal(turns, transcript.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Count(r => r.Result?.ToString()?.StartsWith("error: invalid arguments for Read: argument 'first' has no JSON form", StringComparison.Ordinal) == true));

        // Two opaque arguments in each turn: one line for the type, its fields after ts, session and kind.
        var line = Assert.Single(FallbackLines(SessionFiles.IdOf(session)));
        Assert.Equal(["ts", "session", "kind", "type"], line.EnumerateObject().Select(p => p.Name));
        Assert.Equal(typeof(TestJson.Opaque).FullName, line.GetProperty("type").GetString());

        // The calls are stored with each opaque value as its text, in place.
        var calls = transcript.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        Assert.Equal(turns, calls.Count);
        Assert.All(calls, call =>
        {
            Assert.Equal("a.txt", ((JsonElement)call.Arguments!["file_path"]!).GetString());
            Assert.Equal("opaque value", ((JsonElement)call.Arguments!["first"]!).GetString());
            Assert.Equal("opaque value", ((JsonElement)call.Arguments!["second"]!).GetString());
        });
    }

    [Fact]
    public async Task ResumingAnotherSessionAndBack_LogsTheTypeOncePerSessionLog()
    {
        using var fallback = TestJson.ExpectTextFallback();

        // Another session, with no fallback in it.
        await using (var earlier = await CreateAsync(new StringReader("plain\n/exit\n")))
        {
            Assert.Equal(0, await earlier.RunAsync());
        }

        string other = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        string? first = null;
        var input = new LazyInput(
            () => "go",
            () => $"/resume {other}",
            () => "go",
            () => $"/resume {first = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != other)}",
            () => "go",
            () => "/exit");
        await using (var repl = await CreateAsync(input))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        // Two turns fell back in the first session, before the switch and after coming back, and one in the other; the
        // first session's log has its line from before the switch only.
        Assert.NotNull(first);
        int Calls(string id) => SessionFiles.Transcript(Path.Combine(Sessions, id + ".jsonl"))
            .SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count();
        Assert.Equal(2, Calls(first));
        Assert.Equal(1, Calls(other));
        Assert.Equal(typeof(TestJson.Opaque).FullName, Assert.Single(FallbackLines(first)).GetProperty("type").GetString());
        Assert.Equal(typeof(TestJson.Opaque).FullName, Assert.Single(FallbackLines(other)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task AFallbackInAChild_IsLoggedInTheParentsLog_AndNotTheChilds()
    {
        using var fallback = TestJson.ExpectTextFallback();
        await using (var repl = await CreateAsync(new StringReader(""), () => new DelegateThenOpaqueCall()))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string parent = SessionFiles.IdOf(SessionFiles.All(Sessions).Single(f => !Path.GetFileName(f).Contains(".1.", StringComparison.Ordinal)));
        Assert.Equal(typeof(TestJson.Opaque).FullName, Assert.Single(FallbackLines(parent)).GetProperty("type").GetString());
        Assert.True(File.Exists(Path.Combine(Sessions, parent + ".1.log.jsonl")));
        Assert.Empty(FallbackLines(parent + ".1"));
    }

    /// <summary>
    /// The parent delegates <c>child-task</c> to a sub-agent and answers <c>done</c> once its result is in; the child
    /// (whose prompt is <c>child-task</c>) calls <c>Read</c> with opaque arguments, then answers <c>done</c>.
    /// </summary>
    private sealed class DelegateThenOpaqueCall : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var last = messages.Last();
            if (last.Role == ChatRole.Tool)
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")] };
                yield break;
            }

            var call = last.Text.Contains("child-task", StringComparison.Ordinal)
                ? new FunctionCallContent("call_" + Guid.NewGuid().ToString("N"), "Read", new Dictionary<string, object?>
                {
                    ["file_path"] = "a.txt", ["first"] = new TestJson.Opaque()
                })
                : new FunctionCallContent("call_" + Guid.NewGuid().ToString("N"), "Agent", new Dictionary<string, object?>
                {
                    ["description"] = "delegate", ["prompt"] = "child-task"
                });

            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [call] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Input lines computed when they are read, so a line can name a session that exists only by then.</summary>
    private sealed class LazyInput(params Func<string>[] lines) : TextReader
    {
        private readonly Queue<Func<string>> _lines = new(lines);

        public override string? ReadLine() => _lines.TryDequeue(out var line) ? line() : null;
    }

    /// <summary>
    /// Calls <c>Read</c> with two opaque arguments, then answers <c>done</c> once the call's result is in; answers
    /// <c>plain</c> with <c>done</c> straight away.
    /// </summary>
    private sealed class OpaqueCallThenAnswer : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (messages.Last().Role == ChatRole.Tool || messages.Last().Text.Contains("plain", StringComparison.Ordinal))
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")] };
                yield break;
            }

            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new FunctionCallContent("call_" + Guid.NewGuid().ToString("N"), "Read", new Dictionary<string, object?>
                    {
                        ["file_path"] = "a.txt", ["first"] = new TestJson.Opaque(), ["second"] = new TestJson.Opaque()
                    })
                ]
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
