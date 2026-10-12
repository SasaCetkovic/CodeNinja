using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>--output-format jsonl</c> through <see cref="Program.Main"/>: every row of the story 12.1 I/O matrix, with every
/// stdout line parsed as JSON.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineJsonLinesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-jsonl-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly HermeticUserConfig _userConfig;

    public CommandLineJsonLinesTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        WriteSettings("");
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

    private string NotesPath => Path.Combine(_projectRoot, "notes.txt");

    private void WriteSettings(string extra) =>
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), $$"""
        {
            "defaultProfile": "mock",
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" }
                }
            }{{extra}}
        }
        """);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalRedirect = Program.IsInputRedirectedOverride;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Program.IsInputRedirectedOverride = () => false;
        try
        {
            int exitCode = await Program.Main(args, cancellationToken);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Program.IsInputRedirectedOverride = originalRedirect;
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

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

    private FunctionCallContent ReadCall() =>
        new("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = NotesPath });

    [Fact]
    public async Task HappyPathWithATool_StreamsEveryEventInOrder_Exit0()
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => CallThenAnswer(m, ReadCall(), "The first line is 'first line'."));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "read notes", "--output-format", "jsonl"]);

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        // A response's assistant event comes before its calls' events.
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "assistant", "result"], Types(events));

        string sessionId = events[0].GetProperty("sessionId").GetString()!;
        Assert.Equal(Path.GetFileNameWithoutExtension(SessionStore.FindLatest(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), null)), sessionId);
        Assert.Equal(1, events[0].GetProperty("schemaVersion").GetInt32());
        Assert.Equal("mock", events[0].GetProperty("profile").GetString());
        Assert.Equal("ask", events[0].GetProperty("mode").GetString());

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

    [Fact]
    public async Task TextMode_WithoutFlagOrWithText_IsByteIdentical()
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => CallThenAnswer(m, ReadCall(), "done"));

        var noFlag = await RunAsync(["-p", "read notes"]);
        var text = await RunAsync(["-p", "read notes", "--output-format", "text"]);

        Assert.Equal(0, noFlag.ExitCode);
        Assert.Equal(0, text.ExitCode);
        Assert.Equal("done\n", noFlag.Stdout);
        Assert.Equal(noFlag.Stdout, text.Stdout);
        Assert.Equal(noFlag.Stderr, text.Stderr);
    }

    [Fact]
    public async Task JsonlRun_StderrMatchesTextMode()
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => CallThenAnswer(m, ReadCall(), "done"));

        var text = await RunAsync(["-p", "read notes"]);
        var jsonl = await RunAsync(["-p", "read notes", "--output-format", "jsonl"]);

        Assert.Equal(text.ExitCode, jsonl.ExitCode);
        Assert.Equal(text.Stderr, jsonl.Stderr);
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
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => Throw("Provider connection lost"));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", "jsonl"]);

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Provider connection lost", stderr);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal("error", Types(events)[^1]);
        Assert.Single(events, e => e.GetProperty("type").GetString() == "error");
        var usage = Assert.Single(events, e => e.GetProperty("type").GetString() == "usage");
        Assert.Equal("error", usage.GetProperty("outcome").GetString());
        Assert.Equal("Provider connection lost", events[^1].GetProperty("message").GetString());
        Assert.False(events[^1].GetProperty("cancelled").GetBoolean());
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
    public async Task CancelledTurn_LastLineIsCancelledError_Exit1()
    {
        using var cts = new CancellationTokenSource();
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, ct) => CancelDuringTurn(cts, ct));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", "jsonl"], cts.Token);

        Assert.Equal(1, exitCode);
        Assert.Contains("Turn cancelled.", stderr);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal("error", Types(events)[^1]);
        Assert.True(events[^1].GetProperty("cancelled").GetBoolean());
        Assert.DoesNotContain("result", Types(events));
    }

    [Fact]
    public async Task CancelledDuringAHook_ExceptionEscapingTheRun_StillEndsWithCancelledError_Exit1()
    {
        string marker = Path.Combine(_root, "hook-started");
        WriteSettings($$"""
        ,
            "hooks": {
                "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "touch '{{marker}}'; sleep 30" } ] } ]
            }
        """);
        using var cts = new CancellationTokenSource();
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => throw new InvalidOperationException("not called"));
        // Ctrl+C while the hook runs: the cancellation escapes RunOneShotAsync as an exception.
        _ = Task.Run(async () =>
        {
            while (!File.Exists(marker))
            {
                await Task.Delay(20);
            }
            cts.Cancel();
        });

        var (exitCode, stdout, _) = await RunAsync(["-p", "x", "--output-format", "jsonl"], cts.Token);

        Assert.Equal(1, exitCode);
        var events = Events(stdout);
        Assert.Equal(["start", "error"], Types(events));
        Assert.True(events[1].GetProperty("cancelled").GetBoolean());
        Assert.Equal("Turn cancelled.", events[1].GetProperty("message").GetString());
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
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => throw new InvalidOperationException("not called"));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", "jsonl"]);

        Assert.Equal(1, exitCode);
        Assert.Contains("No prompts today", stderr);
        var events = Events(stdout);
        Assert.Equal(["start", "error"], Types(events));
        Assert.Contains("No prompts today", events[1].GetProperty("message").GetString());
        Assert.False(events[1].GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public async Task BlockingStopHook_ContinuationAppearsAsAnotherTurn_ResultIsItsAnswer_Exit0()
    {
        string marker = Path.Combine(_root, "stop-blocked");
        WriteSettings($$"""
        ,
            "hooks": {
                "Stop": [ { "hooks": [ { "type": "command",
                    "command": "if [ -e '{{marker}}' ]; then exit 0; fi; touch '{{marker}}'; echo 'Count the lines too.' >&2; exit 2" } ] } ]
            }
        """);
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) =>
            m.Any(message => message.Role == ChatRole.User && message.Text.Contains("Count the lines too.", StringComparison.Ordinal))
                ? Answer("It has one line.")
                : CallThenAnswer(m, ReadCall(), "The first line is 'first line'."));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "read notes", "--output-format", "jsonl"]);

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

    [Fact]
    public async Task GateBlock_InAskMode_WritesToolCallAndBlockedResult_Exit0()
    {
        string file = Path.Combine(_projectRoot, "out.txt");
        var write = new FunctionCallContent("call_w", "Write", new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "hi\n" });
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => CallThenAnswer(m, write, "finished"));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "write it", "--output-format", "jsonl"]);

        Assert.True(exitCode == 0, stderr);
        Assert.False(File.Exists(file));
        var events = Events(stdout);
        var call = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolCall");
        var result = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolResult");
        Assert.True(Array.IndexOf(events, call) < Array.IndexOf(events, result));
        Assert.Equal("Write", call.GetProperty("name").GetString());
        Assert.Equal(file, call.GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("call_w", result.GetProperty("id").GetString());
        Assert.Equal("blockedByGate", result.GetProperty("outcome").GetString());
        Assert.Equal("tool call blocked: not available in ask mode", result.GetProperty("result").GetString());
        Assert.Equal("result", Types(events)[^1]);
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

    [Fact]
    public async Task StoppedRepeat_WritesToolCallAndStoppedRepeatedResult_Exit0()
    {
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" },
                    "loopLimit": 1
                }
            }
        }
        """);
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => RepeatThenAnswer(m,
            n => new FunctionCallContent($"call_{n}", "Read", new Dictionary<string, object?> { ["file_path"] = NotesPath }), 2, "done"));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "read notes", "--output-format", "jsonl"]);

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        var calls = events.Where(e => e.GetProperty("type").GetString() == "toolCall").ToArray();
        var results = events.Where(e => e.GetProperty("type").GetString() == "toolResult").ToArray();
        Assert.Equal(["call_1", "call_2"], calls.Select(c => c.GetProperty("id").GetString()));
        Assert.Equal(["call_1", "call_2"], results.Select(r => r.GetProperty("id").GetString()));
        Assert.True(Array.IndexOf(events, calls[1]) < Array.IndexOf(events, results[1]));
        Assert.Equal(NotesPath, calls[1].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("succeeded", results[0].GetProperty("outcome").GetString());
        Assert.Equal("stoppedRepeated", results[1].GetProperty("outcome").GetString());
        Assert.Equal("tool call blocked: this exact call (same tool, same arguments) already ran 1 times in a row with no change, " +
            "so it was not run again. Try a different approach.", results[1].GetProperty("result").GetString());
        Assert.Equal("result", Types(events)[^1]);
        Assert.Contains("  stopped: repeated 1 times", stderr);
    }

    [Fact]
    public async Task RoundLimit_CallCutOff_WritesToolCallAndNotExecutedResult_StderrMatchesTextMode_Exit0()
    {
        // The last allowed request goes out without tools, so the call it gets back is committed as InvalidToolCall;
        // no repairs keeps that response to one request.
        WriteSettings(""", "tools": { "maxIterations": 1 }, "providers": { "maxRepairs": 0 }""");
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => RepeatThenAnswer(m,
            n => new FunctionCallContent($"call_{n}", "Read", new Dictionary<string, object?> { ["file_path"] = NotesPath }), 2, "done"));

        var text = await RunAsync(["-p", "read notes"]);
        var (exitCode, stdout, stderr) = await RunAsync(["-p", "read notes", "--output-format", "jsonl"]);

        Assert.True(exitCode == 0, stderr);
        Assert.Equal(text.ExitCode, exitCode);
        Assert.Equal(text.Stderr, stderr);
        var events = Events(stdout);
        Assert.Equal(["start", "usage", "assistant", "toolCall", "toolResult", "usage", "assistant", "toolCall", "toolResult", "result"],
            Types(events));
        Assert.Equal("call_1", events[3].GetProperty("id").GetString());
        Assert.Equal("succeeded", events[4].GetProperty("outcome").GetString());
        Assert.Equal("call_2", events[7].GetProperty("id").GetString());
        Assert.Equal("InvalidToolCall", events[7].GetProperty("name").GetString());
        Assert.Equal("Read", events[7].GetProperty("input").GetProperty("name").GetString());
        Assert.Equal("call_2", events[8].GetProperty("id").GetString());
        Assert.Equal("notExecuted", events[8].GetProperty("outcome").GetString());
        Assert.Equal(TurnLoop.NotExecutedResult, events[8].GetProperty("result").GetString());
        Assert.All(events, e => Assert.False(e.TryGetProperty("agentId", out _)));
    }

    [Fact]
    public async Task NoPrompt_Exits2_StdoutEmpty_OneStderrLineNamingPromptAndStdin()
    {
        var (exitCode, stdout, stderr) = await RunAsync(["--output-format", "jsonl"]);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        string line = Assert.Single(stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("--prompt", line);
        Assert.Contains("stdin", line);
    }

    [Theory]
    [InlineData("xml")]
    [InlineData("")]
    public async Task UnknownFormat_Exits2_StdoutEmpty(string format)
    {
        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", format]);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains($"Unknown output format '{format}'; must be text or jsonl", stderr);
    }

    [Fact]
    public async Task Resume_WithJsonl_StartsWithTheResumedSessionInAsk_EndsWithResult()
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => CallThenAnswer(m, ReadCall(), "first"));
        var first = await RunAsync(["-p", "read notes", "--mode", "edit"]);
        Assert.True(first.ExitCode == 0, first.Stderr);
        string id = Path.GetFileNameWithoutExtension(SessionStore.FindLatest(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), null)!);

        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => Answer("resumed answer"));
        var (exitCode, stdout, stderr) = await RunAsync(["--resume", id, "-p", "again", "--output-format", "jsonl"]);

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal(id, events[0].GetProperty("sessionId").GetString());
        Assert.Equal("ask", events[0].GetProperty("mode").GetString());
        Assert.Equal("result", Types(events)[^1]);
        Assert.Equal("resumed answer", events[^1].GetProperty("text").GetString());
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };
    }

    [Theory]
    [InlineData("JSONL")]
    [InlineData("Jsonl")]
    public async Task FormatValue_IsCaseInsensitive_Jsonl(string format)
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => Answer("done"));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", format]);

        Assert.True(exitCode == 0, stderr);
        var events = Events(stdout);
        Assert.Equal("start", Types(events)[0]);
        Assert.Equal("result", Types(events)[^1]);
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("TEXT")]
    public async Task FormatValue_IsCaseInsensitive_Text(string format)
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => Answer("done"));

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x", "--output-format", format]);

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("done\n", stdout);
    }

    [Fact]
    public async Task PreStartFailure_UnknownResumeId_Exits2_StdoutEmpty()
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((_, _) => throw new InvalidOperationException("not called"));

        var (exitCode, stdout, _) = await RunAsync(["--resume", "no-such-session", "-p", "x", "--output-format", "jsonl"]);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
    }

    [Fact]
    public async Task PromptFromStdin_CountsAsOneShot()
    {
        Program.ClientFactoryOverride = _ => new ScriptedClient((m, _) => CallThenAnswer(m, ReadCall(), "piped"));
        var originalIn = Console.In;
        Console.SetIn(new StringReader("read notes\n"));
        try
        {
            var originalOut = Console.Out;
            var originalErr = Console.Error;
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Program.IsInputRedirectedOverride = () => true;
            int exitCode;
            try
            {
                exitCode = await Program.Main(["--output-format", "jsonl"]);
            }
            finally
            {
                Program.IsInputRedirectedOverride = null;
                Console.SetOut(originalOut);
                Console.SetError(originalErr);
            }

            Assert.True(exitCode == 0, stderr.ToString());
            var events = Events(stdout.ToString());
            Assert.Equal("start", Types(events)[0]);
            Assert.Equal("piped", events[^1].GetProperty("text").GetString());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }
}
