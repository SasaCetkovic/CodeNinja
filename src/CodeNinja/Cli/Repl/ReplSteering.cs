using CodeNinja.Hooks;
using CodeNinja.Session;

namespace CodeNinja.Cli;

public partial class Repl
{
    private readonly MidTurnInbox _midTurn = new();
    private bool _midTurnEnabled;

    private void EnqueueMidTurnInput(MidTurnInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Text))
        {
            return;
        }

        _midTurn.Enqueue(input);
        var label = input.Kind == MidTurnInputKind.Steer ? "steer" : "follow-up";
        _toolActivity.WriteStatus($"{label} queued (Ctrl+R to recall): {MidTurnInbox.Preview(input.Text)}");
    }

    // Local history needs the original steers and delivery order, before trimming and escaping.
    private (string? Text, long Order, string[]? Steers) RootToolResultSuffix(CancellationToken cancellationToken)
    {
        var chat = RootChatBlock();
        var (steers, order) = _midTurn.TakeSteers(cancellationToken);
        var steer = steers == null ? null : FormatSteerBlock(steers.Select(text => text.Trim()).ToArray());
        var suffix = (steer, chat) switch
        {
            (null, _) => chat,
            (_, null) => steer,
            _ => $"{steer}\n{chat}"
        };

        return (suffix, order, steers);
    }

    private string? TakeFollowUp()
    {
        if (_midTurn.TakeFollowUp() is not { } next)
        {
            return null;
        }

        _terminal.AddHistoryEntry(next.Text);

        return next.Text;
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
        PromptProvenance? provenance = null)
    {
        var planPath = (string?)null;
        var toolCalls = 0;
        var nextPrompt = prompt;
        var nextBlocks = contextBlocks;
        var nextLeading = leadingUnit;
        var nextProvenance = provenance;
        TurnResult result;

        while (true)
        {
            var start = Session.Transcript.Count;
            await using (_midTurnEnabled ? _terminal.BeginMidTurnInput(EnqueueMidTurnInput, _midTurn.WithdrawNewest) : null)
            {
                result = await RootTurnLoop(handOffAfterRound).RunTurnAsync(nextPrompt, _currentPrefix, cancellationToken, nextBlocks, nextLeading, nextProvenance);
            }

            if (result.PlanPath != null)
            {
                planPath = result.PlanPath;
            }

            toolCalls += result.ToolCalls;

            if (!_midTurnEnabled)
            {
                break;
            }

            RecordDeliveredSteers(start);
            if (!result.IsSuccess || result.IsCanceled)
            {
                // Includes wake runs and continuations, after all listener callbacks have completed.
                _midTurn.SaveDrafts();
                break;
            }

            if (_midTurn.TakeSteers(cancellationToken).Steers is not { } steers)
            {
                break;
            }

            // Steers that missed the last tool result need a continuation turn.
            nextPrompt = string.Join("\n\n", steers.Select(text => text.Trim()));
            nextBlocks = BeginTurn().ToList();
            nextLeading = null;
            nextProvenance = PromptProvenance.Steering(steers);
        }

        return result with { PlanPath = planPath, ToolCalls = toolCalls };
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
