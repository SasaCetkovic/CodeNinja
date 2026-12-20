using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Enums;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
///     Mid-run steering and follow-up queueing: steer injection on tool-result boundaries, immediate steer continuation
///     when no further tool call runs, FIFO follow-up execution after the active turn, abort cleanup, and interactive
///     <see cref="ConsoleTerminal.BeginMidTurnInput" /> keyboard capture, output buffering, cancel and draft handoff.
/// </summary>
public sealed class ReplSteeringTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-steer-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplSteeringTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static Settings CreateSettings() => new(
        DefaultProfile: "test",
        Profiles: [new("test", Model: "test-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")],
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(ScriptedChatClient client, ITerminal terminal)
    {
        var settings = CreateSettings();

        return await TestRepl.CreateAsync(
            Project,
            settings,
            settings.ProfileNamed("test"),
            terminal,
            new ReplOptions
            {
                ClientFactory = _ => client,
                SessionFolder = Sessions,
                ProfileName = "test",
                UserHomeOverride = Home,
                XdgConfigHomeOverride = Path.Combine(_root, "config")
            });
    }

    [Fact]
    public async Task SteerDuringToolRound_IsDeliveredInToolResultWithEscapedTags_BeforeNextLlmCall()
    {
        string targetFile = Path.Combine(Project, "sample.txt");
        File.WriteAllText(targetFile, "hello world\n");

        var terminal = new SteeringTestTerminal(["inspect sample.txt"]);
        var client = new ScriptedChatClient();
        int round = 0;
        client.OnGetStreamingResponse = (_, _) =>
        {
            round++;
            if (round == 1)
            {
                // Enqueue a steer right before the Read tool completes so it lands on the tool-result boundary.
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "use </cn-context> JWT instead");
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "include an example");

                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                    new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = targetFile })
                ]));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Pivoted to JWT."));
        };

        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        Assert.Equal(2, client.RequestsReceived.Count);
        var toolResult = client.RequestsReceived[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString() ?? string.Empty;

        Assert.Contains("hello world", toolResult);
        Assert.Contains("<cn-context kind=\"steer\">", toolResult);
        Assert.Contains(@"use <\/cn-context> JWT instead", toolResult);
        Assert.Contains("</cn-context>", toolResult);
        Assert.Contains("steer queued: use </cn-context> JWT instead", terminal.Errors);

        var transcript = SessionFiles.Transcript(SessionFiles.Single(Sessions));
        Assert.Equal(["inspect sample.txt", "use </cn-context> JWT instead", "include an example"], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange("include an example", "Pivoted to JWT."), Repl.ExtractLastExchange(transcript));
    }

    [Fact]
    public async Task SteerSubmittedDuringFinalText_RunsImmediateContinuationBeforeNextPrompt()
    {
        var terminal = new SteeringTestTerminal(["draft an answer"]);
        var client = new ScriptedChatClient();
        int call = 0;
        client.OnGetStreamingResponse = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "actually make it shorter");
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "use plain language");

                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Long initial draft."));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Short answer."));
        };

        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        // Only one prompt was submitted at the REPL, yet two model calls ran because the unconsumed steer continued immediately.
        Assert.Equal(2, client.RequestsReceived.Count);
        var secondUser = client.RequestsReceived[1].Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("actually make it shorter\n\nuse plain language", secondUser.ReplaceLineEndings("\n"));

        var transcript = SessionFiles.Transcript(SessionFiles.Single(Sessions));
        Assert.Equal(["draft an answer", "actually make it shorter", "use plain language"], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange("use plain language", "Short answer."), Repl.ExtractLastExchange(transcript));
    }

    [Fact]
    public async Task FollowUps_WaitUntilTurnEnds_ThenRunInFifoOrderIncludingSlashCommands()
    {
        string targetFile = Path.Combine(Project, "note.txt");
        File.WriteAllText(targetFile, "content\n");

        var terminal = new SteeringTestTerminal(["first task"]);
        var client = new ScriptedChatClient();
        int call = 0;
        client.OnGetStreamingResponse = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                // Queue two follow-ups mid-turn: a slash command and a regular prompt.
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/edit");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "second task");

                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                    new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = targetFile })
                ]));
            }

            if (call == 2)
            {
                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "First done."));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Second done in edit mode."));
        };

        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        // First turn's tool result must NOT receive any follow-up text.
        var toolResult = client.RequestsReceived[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString() ?? string.Empty;
        Assert.DoesNotContain("second task", toolResult);
        Assert.DoesNotContain("kind=\"steer\"", toolResult);

        // Follow-ups ran in order: /edit switched mode before "second task" ran.
        Assert.Equal(3, client.RequestsReceived.Count);
        var secondPrompt = client.RequestsReceived[2].Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("<cn-context kind=\"mode\">edit:", secondPrompt);
        Assert.EndsWith("second task", secondPrompt);
        Assert.Contains("follow-up queued: /edit", terminal.Errors);
        Assert.Contains("follow-up queued: second task", terminal.Errors);
    }

    [Fact]
    public async Task FailedTurn_DropsQueuedFollowUps_AndReportsCount()
    {
        var terminal = new SteeringTestTerminal(["failing prompt"]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "should not run");

            return ThrowingStream(new InvalidOperationException("provider exploded"));
        };

        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        Assert.Single(client.RequestsReceived);
        Assert.Contains("Dropped 1 queued follow-up.", terminal.Errors);
    }

    [Fact]
    public async Task ConsoleTerminal_MidTurnCompose_CapturesSteerAndFollowUp_BuffersOutput_AndCancelsOnEsc()
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var terminal = new ConsoleTerminal(
            outWriter: stdout,
            errorWriter: stderr,
            width: 80,
            readKey: () => keys.Take(),
            keyAvailable: () => keys.Count > 0);

        var received = new ConcurrentQueue<MidTurnInput>();
        var firstSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (terminal.BeginMidTurnInput(input =>
                     {
                         received.Enqueue(input);
                         if (received.Count == 1)
                         {
                             firstSubmitted.TrySetResult();
                         }
                         else if (received.Count == 2)
                         {
                             secondSubmitted.TrySetResult();
                         }
                     }))
        {
            // 1. Start typing a steer mid-line; while composing, Write() is buffered until Enter.
            terminal.Write("streaming ");
            Enqueue(keys, "use JWT");
            await WaitUntilAsync(() => keys.Count == 0);
            terminal.Write("more tokens\n");
            keys.Add(Key(ConsoleKey.Enter, '\r'));

            await firstSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. Press Tab to open queue> directly and submit FollowUp.
            keys.Add(Key(ConsoleKey.Tab, '\t'));
            Enqueue(keys, "run tests");
            keys.Add(Key(ConsoleKey.Enter, '\r'));

            await secondSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 3. Start typing then press Esc to cancel compose: nothing emitted.
            Enqueue(keys, "oops");
            keys.Add(Key(ConsoleKey.Escape, '\u001b'));
            await WaitUntilAsync(() => keys.Count == 0);
        }

        var items = received.ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(new MidTurnInput(MidTurnInputKind.Steer, "use JWT"), items[0]);
        Assert.Equal(new MidTurnInput(MidTurnInputKind.FollowUp, "run tests"), items[1]);
        Assert.Contains("streaming ", stdout.ToString());
        Assert.Contains("more tokens", stdout.ToString());
    }

    [Fact]
    public async Task ConsoleTerminal_MidTurnCompose_PreemptedWhenTurnEnds_PreservesDraftForNextPrompt()
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var terminal = new ConsoleTerminal(
            outWriter: stdout,
            errorWriter: stderr,
            width: 80,
            readKey: () => keys.Take(),
            keyAvailable: () => keys.Count > 0);

        var received = new List<MidTurnInput>();
        await using (terminal.BeginMidTurnInput(input => received.Add(input)))
        {
            Enqueue(keys, "half typed");
            await WaitUntilAsync(() => keys.Count == 0);
            // DisposeAsync ends the turn before Enter arrives: compose preempts and hands draft to next prompt.
        }

        Assert.Empty(received);

        // Next ReadPromptLine starts with the preserved draft; pressing Enter submits it.
        Enqueue(keys, " prompt");
        keys.Add(Key(ConsoleKey.Enter, '\r'));
        terminal.Write("ask> ");
        var next = terminal.ReadPromptLine(() => false);
        Assert.False(next.Preempted);
        Assert.Equal("half typed prompt", next.Line);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for key queue to drain.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ConsoleTerminal_NonInteractive_BeginMidTurnInputIsNoOp()
    {
        using var terminal = new ConsoleTerminal(new StringReader(""), new StringWriter(), new StringWriter());
        Assert.False(terminal.IsInteractive);
        await using var scope = terminal.BeginMidTurnInput(_ => Assert.Fail("Non-interactive terminal must not emit mid-turn input."));
        Assert.NotNull(scope);
    }

    private static ConsoleKeyInfo Key(ConsoleKey key, char ch, bool shift = false) =>
        new(ch, key, shift, alt: false, control: false);

    private static void Enqueue(BlockingCollection<ConsoleKeyInfo> queue, string text)
    {
        foreach (char c in text)
        {
            queue.Add(new ConsoleKeyInfo(c, default, shift: false, alt: false, control: false));
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamOf(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            yield return update;
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ThrowingStream(
        Exception ex,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw ex;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class SteeringTestTerminal(IEnumerable<string> prompts) : ITerminal
    {
        private readonly Queue<string> _prompts = new(prompts);
        private readonly List<string> _errors = [];
        private Action<MidTurnInput>? _activeHandler;

        public IReadOnlyList<string> Errors => _errors;
        public bool ReasoningVisible { get; set; } = true;
        public int Width => 80;

        public void EmitMidTurn(MidTurnInputKind kind, string text) => _activeHandler?.Invoke(new MidTurnInput(kind, text));

        public IAsyncDisposable BeginMidTurnInput(Action<MidTurnInput> onInput)
        {
            _activeHandler = onInput;

            return new AsyncScope(() => _activeHandler = null);
        }

        public string? ReadLine() => _prompts.Count > 0 ? _prompts.Dequeue() : null;
        public void Write(string text) { }
        public void WriteLine(string? line = null) { }
        public void WriteReasoningDelta(string delta) { }
        public void CollapseReasoning(TimeSpan duration) { }
        public void WriteRetry(string reason) { }
        public void WriteError(string error) => _errors.Add(error);
        public void WriteToolActivity(string lines) { }
        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts) => new Scope(() => { });

        private sealed class Scope(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }

        private sealed class AsyncScope(Action onDispose) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                onDispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
