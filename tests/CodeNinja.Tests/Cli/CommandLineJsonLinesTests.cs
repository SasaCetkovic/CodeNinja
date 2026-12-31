using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>--output-format jsonl</c> through <see cref="ProgramHarness"/>: the story 12.1 I/O matrix (a tool run, a provider
/// failure, a canceled turn, hooks, gated and cut-off calls, resume, pre-start errors), with every stdout line parsed as
/// JSON.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineJsonLinesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-jsonl-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineJsonLinesTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        WriteSettings();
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

    private string NotesPath => Path.Combine(_projectRoot, "notes.txt");
    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);

    /// <summary>The project settings: a <c>mock</c> profile with <paramref name="profileExtra"/>, then <paramref name="extra"/>.</summary>
    private void WriteSettings(string extra = "", string profileExtra = "") =>
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), $$"""
        {
            "defaultProfile": "mock",
            "providers": { "mock": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" } },
            "profiles": [
                { "name": "mock", "type": "main", "provider": "mock", "model": "mock-model"{{profileExtra}} }
            ]{{extra}}
        }
        """);

    /// <summary>Runs Main with the model answering through <paramref name="script"/>; without one, a request fails the test.</summary>
    private Task<ProgramHarness.Result> RunAsync(string[] args,
        Func<IEnumerable<ChatMessage>, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? script = null,
        CancellationToken cancellationToken = default) =>
        ProgramHarness.RunAsync(args,
            clientFactory: _ => new ScriptedClient(script ?? ((_, _) => throw new InvalidOperationException("not called"))),
            cancellationToken: cancellationToken, stateHome: _stateHome);

    /// <summary>Every stdout line, each parsed as one JSON object with a <c>type</c>; stdout ends with a line break.</summary>
    private static JsonElement[] Events(string stdout)
    {
        Assert.EndsWith("\n", stdout);
        return stdout[..^1].Split('\n').Select(line =>
        {
            var element = JsonDocument.Parse(line).RootElement.Clone();
            Assert.Equal(JsonValueKind.Object, element.ValueKind);
            Assert.Equal(JsonValueKind.String, element.GetProperty("type").ValueKind);
            return element;
        }).ToArray();
    }

    private static string[] Types(JsonElement[] events) => events.Select(e => e.GetProperty("type").GetString()!).ToArray();

    private sealed class ScriptedClient(
        Func<IEnumerable<ChatMessage>, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => handler(messages, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CallThenAnswer(IEnumerable<ChatMessage> messages,
        FunctionCallContent call, string answer)
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool))
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("I should look.")] };
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [call] };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                FinishReason = ChatFinishReason.ToolCalls,
                Contents = [new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 7 })]
            };
            yield break;
        }
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(answer)] };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };
    }

    private FunctionCallContent ReadCall() =>
        new("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = NotesPath });

    private sealed class RedirectedStreams(TextWriter console, Stream pipe) : IStandardStreams
    {
        public TextReader In => TextReader.Null;
        public TextWriter Out => console;
        public TextWriter Error => Console.Error;
        public bool IsInputRedirected => false;
        public bool IsOutputRedirected => true;
        public Stream OpenStandardInput() => throw new NotSupportedException();
        public Stream OpenStandardOutput() => pipe;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedirectedJsonlUsesBomlessUtf8RegardlessOfConsoleEncoding(bool resume)
    {
        if (resume) Assert.Equal(0, (await RunAsync(["-p", "first"], (_, _) => Answer("ok"))).ExitCode);
        const string answer = "café 日本語";
        using var encoded = new MemoryStream();
        using var legacy = new StreamWriter(encoded, Encoding.Latin1);
        using var pipe = new MemoryStream();
        var run = await ProgramHarness.RunAsync([.. resume ? ["--resume"] : Array.Empty<string>(), "-p", "hello", "--output-format", "jsonl"],
            clientFactory: _ => new ScriptedClient((_, _) => Answer(answer)), stateHome: _stateHome,
            configureServices: services => services.AddSingleton<IStandardStreams>(new RedirectedStreams(legacy, pipe)));

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Empty(run.Stdout);
        Assert.Empty(encoded.ToArray());
        Assert.False(pipe.CanWrite);
        var bytes = pipe.ToArray();
        Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var events = Events(new UTF8Encoding(false, true).GetString(bytes));
        Assert.Equal("assistant", events[^2].GetProperty("type").GetString());
        Assert.Equal(answer, events[^2].GetProperty("text").GetString());
        Assert.Equal("result", events[^1].GetProperty("type").GetString());
        Assert.Equal(answer, events[^1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task HappyPathWithATool_StreamsEveryEventInOrder_Exit0()
    {
        var (exitCode, stdout, stderr) = await RunAsync(["-p", "read notes", "--output-format", "jsonl"],
            (m, _) => CallThenAnswer(m, ReadCall(), "The first line is 'first line'."));

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        // A response's assistant event comes before its calls' events.
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "assistant", "result"], Types(events));

        string sessionId = events[0].GetProperty("sessionId").GetString()!;
        Assert.Equal(SessionFiles.IdOf(SessionFiles.Single(SessionFolder)), sessionId);
        Assert.Equal(1, events[0].GetProperty("schemaVersion").GetInt32());
        Assert.Equal("mock", events[0].GetProperty("profile").GetString());
        Assert.Equal("ask", events[0].GetProperty("mode").GetString());

        // This client supplies no metadata. The stream and the usage ledger still know the requested profile's model.
        Assert.Equal("mock-model", events[1].GetProperty("model").GetString());
        Assert.Equal("ok", events[1].GetProperty("outcome").GetString());
        Assert.Equal("tool_calls", events[1].GetProperty("finishReason").GetString());
        Assert.Equal(100, events[1].GetProperty("inputTokens").GetInt64());
        Assert.Equal(7, events[1].GetProperty("outputTokens").GetInt64());

        Assert.Equal("", events[2].GetProperty("text").GetString());
        Assert.Equal("I should look.", events[2].GetProperty("reasoning").GetString());

        Assert.Equal("call_1", events[3].GetProperty("id").GetString());
        Assert.Equal("Read", events[3].GetProperty("name").GetString());
        Assert.Equal(NotesPath, events[3].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("call_1", events[4].GetProperty("id").GetString());
        Assert.Equal("succeeded", events[4].GetProperty("outcome").GetString());
        Assert.Contains("first line", events[4].GetProperty("result").GetString());
        Assert.Equal("The first line is 'first line'.", events[6].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, events[6].GetProperty("reasoning").ValueKind);
        Assert.Equal("The first line is 'first line'.", events[7].GetProperty("text").GetString());
        Assert.All(events, e => Assert.False(e.TryGetProperty("agentId", out _)));

        // stderr is unchanged by the format: the tool line still goes there.
        Assert.Contains("Read", stderr);
    }

    // Text is the default format, so no flag and `text` print the same bytes; jsonl changes stdout only.
    [Fact]
    public async Task TextModeWithOrWithoutTheFlag_IsByteIdentical_AndJsonlStderrMatchesIt()
    {
        Func<IEnumerable<ChatMessage>, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> script =
            (m, _) => CallThenAnswer(m, ReadCall(), "done");

        var noFlag = await RunAsync(["-p", "read notes"], script);
        var text = await RunAsync(["-p", "read notes", "--output-format", "text"], script);
        var jsonl = await RunAsync(["-p", "read notes", "--output-format", "jsonl"], script);

        Assert.True(noFlag.ExitCode == 0, noFlag.Stderr);
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(0, jsonl.ExitCode);
        Assert.Equal("done\n", noFlag.Stdout);
        Assert.Equal(noFlag.Stdout, text.Stdout);
        Assert.Equal(noFlag.Stderr, text.Stderr);
        Assert.Equal(noFlag.Stderr, jsonl.Stderr);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Throw(string message)
    {
        await Task.Yield();
        throw new HttpRequestException(message);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task ProviderFailure_EndsWithError_AfterAFailedUsage_Exit1()
    {
        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", "jsonl"], (_, _) => Throw("Provider connection lost"));

        Assert.Equal(1, exitCode);
        Assert.Contains("Provider connection lost", stderr);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal("error", Types(events)[^1]);
        Assert.Single(events, e => e.GetProperty("type").GetString() == "error");
        var usage = Assert.Single(events, e => e.GetProperty("type").GetString() == "usage");
        Assert.Equal("error", usage.GetProperty("outcome").GetString());
        Assert.Equal("Provider connection lost", events[^1].GetProperty("message").GetString());
        Assert.False(events[^1].GetProperty("canceled").GetBoolean());
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CancelDuringTurn(CancellationTokenSource cts,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("partial")] };
        cts.Cancel();
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    [Fact]
    public async Task CanceledTurn_LastLineIsCanceledError_Exit1()
    {
        using var cts = new CancellationTokenSource();

        var (exitCode, stdout, _) = await RunAsync(["-p", "x", "--output-format", "jsonl"], (_, ct) => CancelDuringTurn(cts, ct), cts.Token);

        Assert.Equal(1, exitCode);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal("error", Types(events)[^1]);
        Assert.True(events[^1].GetProperty("canceled").GetBoolean());
        Assert.DoesNotContain("result", Types(events));
    }

    [Fact]
    public async Task CanceledDuringAHook_ExceptionEscapingTheRun_StillEndsWithCanceledError_Exit1()
    {
        string marker = Path.Combine(_root, "hook-started").Replace(Path.DirectorySeparatorChar, '/');
        WriteSettings($$"""
        ,
            "hooks": {
                "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "touch '{{marker}}'; sleep 30" } ] } ]
            }
        """);
        using var cts = new CancellationTokenSource();
        // Ctrl+C while the hook runs: the cancellation escapes RunOneShotAsync as an exception.
        _ = Task.Run(async () =>
        {
            while (!File.Exists(marker))
            {
                await Task.Delay(20);
            }
            cts.Cancel();
        });

        var (exitCode, stdout, _) = await RunAsync(["-p", "x", "--output-format", "jsonl"], cancellationToken: cts.Token);

        Assert.Equal(1, exitCode);
        var events = Events(stdout);
        Assert.Equal(["start", "error"], Types(events));
        Assert.True(events[1].GetProperty("canceled").GetBoolean());
    }

    [Fact]
    public async Task PromptHookBlock_WritesStartThenError_ReasonAlsoOnStderr_Exit1()
    {
        WriteSettings("""
        ,
            "hooks": {
                "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "echo 'No prompts today' >&2; exit 2" } ] } ]
            }
        """);

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", "jsonl"]);

        Assert.Equal(1, exitCode);
        Assert.Contains("No prompts today", stderr);
        var events = Events(stdout);
        Assert.Equal(["start", "error"], Types(events));
        Assert.Contains("No prompts today", events[1].GetProperty("message").GetString());
        Assert.False(events[1].GetProperty("canceled").GetBoolean());
    }

    [Fact]
    public async Task BlockingStopHook_ContinuationAppearsAsAnotherTurn_ResultIsItsAnswer_Exit0()
    {
        string marker = Path.Combine(_root, "stop-blocked").Replace(Path.DirectorySeparatorChar, '/');
        WriteSettings($$"""
        ,
            "hooks": {
                "Stop": [ { "hooks": [ { "type": "command",
                    "command": "if [ -e '{{marker}}' ]; then exit 0; fi; touch '{{marker}}'; echo 'Count the lines too.' >&2; exit 2" } ] } ]
            }
        """);

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "read notes", "--output-format", "jsonl"], (m, _) =>
            m.Any(message => message.Role == ChatRole.User && message.Text.Contains("Count the lines too.", StringComparison.Ordinal))
                ? Answer("It has one line.")
                : CallThenAnswer(m, ReadCall(), "The first line is 'first line'."));

        Assert.True(exitCode == 0, stderr);
        Assert.True(File.Exists(marker));
        var events = Events(stdout);
        // No marker event and no second start: the continuation is one more root turn after the stopped turn's answer.
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "assistant", "usage", "assistant", "result"],
            Types(events));
        Assert.Equal("The first line is 'first line'.", events[6].GetProperty("text").GetString());
        Assert.Equal("It has one line.", events[8].GetProperty("text").GetString());
        Assert.Equal("It has one line.", events[9].GetProperty("text").GetString());
        // The hook's reason is the continuation's user prompt, which the stream never carries.
        Assert.DoesNotContain("Count the lines too.", stdout);
        Assert.All(events, e => Assert.False(e.TryGetProperty("agentId", out _)));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> RepeatThenAnswer(IEnumerable<ChatMessage> messages,
        Func<int, FunctionCallContent> call, int repeats, string answer)
    {
        await Task.Yield();
        int done = messages.Count(m => m.Role == ChatRole.Tool);
        yield return done < repeats
            ? new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.ToolCalls, Contents = [call(done + 1)] }
            : new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(answer)] };
    }

    // The model calls `tool` `calls` times with the same arguments, then answers. A Write in ask mode is blocked by the
    // gate; a second identical Read past loopLimit 1 is stopped as a repeat; a call that comes back from the last allowed
    // request (sent without tools, and with no repairs) is committed as not executed. Each still streams its toolCall
    // before its toolResult, and the run ends with its result.
    [Theory]
    [InlineData("Write", 1, "", "", "blockedByGate")]
    [InlineData("Read", 2, "", """, "loopLimit": 1""", "stoppedRepeated")]
    [InlineData("Read", 2, """, "tools": { "maxIterations": 1, "maxRepairs": 0 }""", "", "notExecuted")]
    public async Task ACallThatDoesNotRun_StreamsToolCallThenToolResultWithItsOutcome_Exit0(
        string tool, int calls, string extra, string profileExtra, string outcome)
    {
        WriteSettings(extra, profileExtra);
        string file = Path.Combine(_projectRoot, "out.txt");
        var arguments = tool == "Write"
            ? new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "hi\n" }
            : new Dictionary<string, object?> { ["file_path"] = NotesPath };

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "go", "--output-format", "jsonl"],
            (m, _) => RepeatThenAnswer(m, n => new FunctionCallContent($"call_{n}", tool, arguments), calls, "done"));

        Assert.True(exitCode == 0, stderr);
        Assert.False(File.Exists(file));
        var events = Events(stdout);
        string id = $"call_{calls}";
        var call = events.Last(e => e.GetProperty("type").GetString() == "toolCall");
        var result = events.Last(e => e.GetProperty("type").GetString() == "toolResult");
        Assert.Equal(id, call.GetProperty("id").GetString());
        Assert.Equal(id, result.GetProperty("id").GetString());
        Assert.True(Array.IndexOf(events, call) < Array.IndexOf(events, result));
        Assert.Equal(outcome, result.GetProperty("outcome").GetString());
        Assert.Equal("result", Types(events)[^1]);
    }

    [Fact]
    public async Task Resume_WithJsonl_StartsWithTheResumedSessionInAsk_EndsWithResult()
    {
        var first = await RunAsync(["-p", "read notes", "--mode", "edit"], (m, _) => CallThenAnswer(m, ReadCall(), "first"));
        Assert.True(first.ExitCode == 0, first.Stderr);
        string id = SessionFiles.IdOf(SessionFiles.Single(SessionFolder));

        var (exitCode, stdout, stderr) = await RunAsync(["--resume", id, "-p", "again", "--output-format", "jsonl"],
            (_, _) => Answer("resumed answer"));

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal(id, events[0].GetProperty("sessionId").GetString());
        Assert.Equal("ask", events[0].GetProperty("mode").GetString());
        Assert.Equal("result", Types(events)[^1]);
        Assert.Equal("resumed answer", events[^1].GetProperty("text").GetString());
    }

    // A missing prompt, an unknown format and an unknown resume id fail before the start event: exit 2, stdout empty.
    // The format value itself is accepted in any case. `stdout` is the expected text, or "jsonl" for an event stream.
    [Theory]
    [InlineData("", 2, "--output-format", "jsonl")]
    [InlineData("", 2, "-p", "x", "--output-format", "xml")]
    [InlineData("", 2, "-p", "x", "--output-format", "")]
    [InlineData("", 2, "--resume", "no-such-session", "-p", "x", "--output-format", "jsonl")]
    [InlineData("jsonl", 0, "-p", "x", "--output-format", "JSONL")]
    [InlineData("done\n", 0, "-p", "x", "--output-format", "Text")]
    public async Task PreStartErrors_Exit2_WithStdoutEmpty_AndTheFormatValueIsCaseInsensitive(string stdout, int exitCode, params string[] args)
    {
        var result = await RunAsync(args, (_, _) => Answer("done"));

        Assert.True(result.ExitCode == exitCode, result.Stderr);
        if (stdout == "jsonl")
        {
            var types = Types(Events(result.Stdout));
            Assert.Equal("start", types[0]);
            Assert.Equal("result", types[^1]);
        }
        else
        {
            Assert.Equal(stdout, result.Stdout);
        }
        if (exitCode != 0) Assert.NotEqual("", result.Stderr);
    }
}
