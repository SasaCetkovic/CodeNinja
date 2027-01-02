using System.Globalization;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    private readonly MidTurnInbox _midTurn;
    private bool _midTurnEnabled;

    private void ShowQueued(MidTurnInput input) => ShowInputStatus(input, "queued (Ctrl+R to recall)");

    private void ShowDelivered(MidTurnInput input) => ShowInputStatus(input, "delivered");

    private void ShowInputStatus(MidTurnInput input, string status)
    {
        try
        {
            _toolActivity.WriteStatus(string.Create(CultureInfo.InvariantCulture,
                $"[#{input.Id}] {MidTurnInbox.DisplayKind(input.Kind)} {status}: {MidTurnInbox.DisplayNotice(input)}"));
        }
        catch
        {
            // A display failure must not retry a committed exchange or restore its steers.
        }
    }

    // Local history needs the original steers and delivery order, before trimming and escaping.
    private (string? Text, SteerBatch? Batch) RootToolResultSuffix(CancellationToken cancellationToken)
    {
        string? chat = null;
        try
        {
            chat = RootChatBlock();
        }
        catch
        {
            // Chat delivery must not strand the steer already reserved for a receipt.
        }
        var batch = ToolInvoker.AgentWait is AgentWait wait ? wait.TakeSteers(cancellationToken) : _midTurn.TakeSteers(cancellationToken);
        var steer = batch == null ? null : FormatSteerBlock(batch.Inputs.Select(text => text.Trim()).ToArray());
        var suffix = (steer, chat) switch
        {
            (null, _) => chat,
            (_, null) => steer,
            _ => $"{steer}\n{chat}"
        };

        return (suffix, batch);
    }

    // A follow-up leaves the recall queue before hooks and checkpoint waits. Until commit it can still become a draft.
    private sealed class FollowUpDelivery(Repl repl, MidTurnInput input)
    {
        public MidTurnInput? Pending { get; private set; } = input;

        public void Commit()
        {
            Pending = null;
            repl.ShowDelivered(input);
        }

        // The mid-turn editor reads history on a separate thread. Wait for it to stop before modifying the list.
        public void RecordHistory()
        {
            if (Pending == null) repl._terminal.AddHistoryEntry(input.Text);
        }
    }

    private void EchoFollowUp(MidTurnInput input)
    {
        var safe = DisplayText.Safe(input.Text);
        _terminal.WriteLine(_terminal.UseColor ? TerminalStyle.StyleSubmittedCommand(Prompt, safe) : $"{Prompt}{safe}");
    }

    private void ClearMidTurnQueues()
    {
        _midTurn.Clear();
        _terminal.ClearPromptDraft();
    }

    // The listener has stopped. Use the same committed batches and ordering as /resume, not the queue previews.
    private void RecordDeliveredSteers(int start)
    {
        var transcript = Session.Transcript;
        for (var i = start; i < transcript.Count; i++)
        {
            foreach (var steer in PromptProvenance.GetSteers(transcript[i]))
            {
                _terminal.AddHistoryEntry(steer);
            }
        }
    }

    private async Task<TurnResult> RunRootTurnAsync(
        string prompt,
        IReadOnlyList<string>? contextBlocks,
        AssistantExchangeUnit? leadingUnit = null,
        Func<bool>? handOffAfterRound = null,
        CancellationToken cancellationToken = default,
        PromptProvenance? provenance = null,
        FollowUpDelivery? delivery = null,
        bool operatorTask = false)
    {
        var planPath = (string?)null;
        var toolCalls = 0;
        var nextPrompt = prompt;
        var nextBlocks = contextBlocks;
        var nextLeading = leadingUnit;
        var nextProvenance = provenance;
        var start = Session.Transcript.Count;
        var captureInput = _midTurnEnabled;
        var initialDelivery = delivery;
        IAsyncDisposable? listener = null;
        SteerBatch? continuation = null;
        var finished = false;

        ValueTask StopListenerAsync()
        {
            var active = listener;
            listener = null;
            return active?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        try
        {
            if (captureInput) listener = _terminal.BeginMidTurnInput(_midTurn.Enqueue, _midTurn.WithdrawNewest);
            while (true)
            {
                var loop = RootTurnLoop(handOffAfterRound);
                loop.PromptCommitted = delivery == null ? null : delivery.Commit;
                if (continuation is { } batch)
                {
                    loop.PromptCommitted = () =>
                    {
                        continuation = null;
                        batch.Delivered();
                    };
                }
                if (_herdrCanResume && Session.Transcript.Count == 0)
                {
                    loop.PromptCommitted += ReportHerdrPromptCommitted;
                }

                var result = operatorTask && captureInput && ToolInvoker.HookRunner?.MayRunPostToolUse("Agent") != true
                    ? await RunOperatorResponseAsync(loop, nextPrompt, nextBlocks, nextLeading, nextProvenance, cancellationToken)
                    : await loop.RunTurnAsync(nextPrompt, _currentPrefix, cancellationToken, nextBlocks, nextLeading, nextProvenance);
                planPath = result.PlanPath ?? planPath;
                toolCalls += result.ToolCalls;

                if (!captureInput || !result.IsSuccess || result.IsCanceled)
                    return result with { PlanPath = planPath, ToolCalls = toolCalls };

                continuation = _midTurn.TakeSteers(cancellationToken);
                if (continuation == null && listener != null)
                {
                    // Hand input back only when no continuation is pending. An Enter already in flight
                    // can finish enqueueing during shutdown; drain it without starting a second editor.
                    await StopListenerAsync();
                    continuation = _midTurn.TakeSteers(cancellationToken);
                }

                if (continuation == null)
                {
                    finished = !cancellationToken.IsCancellationRequested;
                    return result with { PlanPath = planPath, ToolCalls = toolCalls };
                }

                // Steers that missed the last tool result need a continuation turn.
                delivery = null;
                nextPrompt = string.Join("\n\n", continuation.Inputs.Select(text => text.Trim()));
                nextBlocks = BeginTurn().ToList();
                nextLeading = null;
                nextProvenance = PromptProvenance.Steering(continuation.Inputs);
            }
        }
        finally
        {
            try
            {
                await StopListenerAsync();
            }
            finally
            {
                if (captureInput)
                {
                    continuation?.Restore();
                    if (!finished) _midTurn.SaveDrafts(initialDelivery?.Pending);
                    initialDelivery?.RecordHistory();
                    RecordDeliveredSteers(start);
                }
            }
        }
    }

    internal static string FormatSteerBlock(IReadOnlyList<string> messages)
    {
        var body = string.Join("\n\n", messages.Select(HookModels.EscapeContextTags));

        return "<cn-context kind=\"steer\">\n" +
               "The user sent a mid-turn steering instruction while your turn was running. Follow it in your next step:\n" +
               body +
               "\n</cn-context>";
    }
}
