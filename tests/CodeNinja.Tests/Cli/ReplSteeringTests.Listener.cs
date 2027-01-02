using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Enums;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplSteeringTests
{
    [Fact]
    public async Task LateSteerContinuationKeepsPartiallyPastedEditInTheSameListener()
    {
        const string firstSteer = "revise the answer";
        const string paste = "pasted Q\ncontinues after the interim reply";
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var firstRequest = NewBarrier();
        var firstSubmitted = NewBarrier();
        var pastePaused = NewBarrier();
        var secondRequest = NewBarrier();
        var secondSubmitted = NewBarrier<string>();
        var firstCanFinish = NewBarrier();
        var startedPaste = 0;
        using var terminal = new PasteSteeringTerminal(
            () =>
            {
                var key = keys.Take();
                if (key.KeyChar == 'Q') Volatile.Write(ref startedPaste, 1);
                return key;
            },
            () =>
            {
                if (keys.Count > 0) return true;
                if (Volatile.Read(ref startedPaste) != 0) pastePaused.TrySetResult();
                return false;
            },
            input =>
            {
                if (input.Text == firstSteer) firstSubmitted.TrySetResult();
                else secondSubmitted.TrySetResult(input.Text);
            });
        var client = Provider((round, request, _) => Respond(round, request));
        async IAsyncEnumerable<ChatResponseUpdate> Respond(int round, ChatMessage[] request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            switch (round)
            {
                case 1:
                    firstRequest.SetResult();
                    await firstCanFinish.Task.WaitAsync(BarrierWait, ct);
                    yield return Say("first assistant response");
                    break;
                case 2:
                    Assert.EndsWith(firstSteer, request.Last(m => m.Role == ChatRole.User).Text);
                    Assert.Empty(terminal.HistoryWrites);
                    Assert.Equal(1, terminal.Listeners);
                    secondRequest.SetResult();
                    Assert.Equal(paste, await secondSubmitted.Task.WaitAsync(BarrierWait, ct));
                    yield return Say("second assistant response");
                    break;
                case 3:
                    Assert.EndsWith(paste, request.Last(m => m.Role == ChatRole.User).Text);
                    Assert.Empty(terminal.HistoryWrites);
                    yield return Say("finished");
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected request {round}");
            }
        }

        using var lifetime = new CancellationTokenSource();
        await using (var repl = await CreateReplAsync(client, terminal))
        {
            var run = repl.RunAsync(lifetime.Token);
            try
            {
                await firstRequest.Task.WaitAsync(BarrierWait);
                Enqueue(keys, firstSteer + "\r");
                await firstSubmitted.Task.WaitAsync(BarrierWait);
                Enqueue(keys, "\u001b[200~pasted Q");
                await pastePaused.Task.WaitAsync(BarrierWait);
                firstCanFinish.SetResult();
                await secondRequest.Task.WaitAsync(BarrierWait);
                Enqueue(keys, "\ncontinues after the interim reply\u001b[201~\r");
                Assert.Equal(0, await run.WaitAsync(BarrierWait));
            }
            finally
            {
                await FinishRun(run, lifetime);
            }
        }

        Assert.Equal(3, client.RequestsReceived.Count);
        Assert.Equal(1, terminal.Listeners);
        Assert.Equal([firstSteer, paste], terminal.HistoryWrites);
        Assert.Equal(["start", firstSteer, paste], Repl.ExtractPromptHistory(SessionFiles.Transcript(SessionFiles.Single(Sessions))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitAlreadyInFlightAtListenerDisposal_IsDeliveredOrRecoveredWithoutRestarting(bool failed)
    {
        const string steer = "submitted while listener is stopping";
        const string followUp = "following task submitted at handback";
        var terminal = new SteeringTestTerminal(["start"]);
        var drafts = new List<string>();
        terminal.Recover = inbox =>
        {
            while (inbox.TakeDraft() is { } draft) drafts.Add(draft.Text);
            return null;
        };
        terminal.BeforeListenerDispose = () =>
        {
            if (terminal.Listeners != 1) return;
            Assert.Empty(terminal.Delivered);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, steer);
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, followUp);
        };
        var client = Provider((round, request, _) =>
        {
            if (failed) return ThrowingStream(new IOException("failed before handback"));
            if (round == 2)
            {
                Assert.Equal(1, terminal.Listeners); // Deliver the in-flight steer without reopening the old editor.
                Assert.Empty(terminal.Delivered);
                Assert.EndsWith(steer, request.Last(m => m.Role == ChatRole.User).Text);
            }
            if (round == 3) Assert.EndsWith(followUp, request.Last(m => m.Role == ChatRole.User).Text);
            return StreamOf(Say("completed"));
        });

        await RunAndCloseAsync(client, terminal);
        Assert.Equal(failed ? 1 : 3, client.RequestsReceived.Count);
        Assert.Equal(failed ? 1 : 2, terminal.Listeners);
        Assert.Equal(failed ? [steer, followUp] : Array.Empty<string>(), drafts);
        Assert.Equal(failed ? Array.Empty<string>() : [steer, followUp], terminal.Delivered);
    }

    private sealed class PasteSteeringTerminal(Func<ConsoleKeyInfo> key, Func<bool> pending, Action<MidTurnInput> submitted)
        : ConsoleTerminal(outWriter: TextWriter.Null, errorWriter: TextWriter.Null, width: 80, readKey: key, keyAvailable: pending), ITerminal
    {
        private bool _initialRead;
        public int Listeners { get; private set; }
        public ConcurrentQueue<string?> HistoryWrites { get; } = new();

        PromptRead ITerminal.ReadPromptLine(Func<bool> preempt, IInputDrafts drafts)
        {
            var line = _initialRead ? null : "start";
            _initialRead = true;
            return new PromptRead(line, Preempted: false);
        }

        IAsyncDisposable ITerminal.BeginMidTurnInput(Action<MidTurnInput> onInput, Func<MidTurnInput?> withdraw)
        {
            Listeners++;
            return BeginMidTurnInput(input =>
            {
                onInput(input);
                submitted(input);
            }, withdraw);
        }

        void ITerminal.AddHistoryEntry(string? line)
        {
            HistoryWrites.Enqueue(line);
            AddHistoryEntry(line);
        }
    }
}
