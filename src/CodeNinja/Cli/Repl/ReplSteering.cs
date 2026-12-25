using System.Globalization;
using CodeNinja.Hooks;
using CodeNinja.Session;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const int _MidTurnPreviewChars = 80;

    private readonly Lock _midTurnLock = new();
    private readonly List<string> _pendingSteers = [];
    private readonly Queue<string> _pendingFollowUps = new();
    private long _steerDeliveryOrder;
    private bool _midTurnEnabled;

    private void EnqueueMidTurnInput(MidTurnInput input)
    {
        var text = input.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_midTurnLock)
        {
            if (input.Kind == MidTurnInputKind.Steer)
            {
                _pendingSteers.Add(text);
            }
            else
            {
                _pendingFollowUps.Enqueue(text);
            }
        }

        var label = input.Kind == MidTurnInputKind.Steer ? "steer queued" : "follow-up queued";
        _toolActivity.WriteStatus($"{label}: {MidTurnPreview(text.Trim())}");
    }

    // Local history needs the original steers and delivery order, before trimming and escaping.
    private (string? Text, long Order, string[]? Steers) RootToolResultSuffix()
    {
        var (steers, order) = TakeSteers();
        var steer = steers == null ? null : FormatSteerBlock(steers.Select(text => text.Trim()).ToArray());
        var chat = RootChatBlock();
        var suffix = (steer, chat) switch
        {
            (null, _) => chat,
            (_, null) => steer,
            _ => $"{steer}\n{chat}"
        };

        return (suffix, order, steers);
    }

    // Number batches under the lock because parallel tool calls can finish out of order.
    private (string[]? Steers, long Order) TakeSteers()
    {
        lock (_midTurnLock)
        {
            if (_pendingSteers.Count == 0)
            {
                return (null, 0);
            }

            var drained = _pendingSteers.ToArray();
            _pendingSteers.Clear();

            return (drained, ++_steerDeliveryOrder);
        }
    }

    private string? TakeFollowUp()
    {
        lock (_midTurnLock)
        {
            return _pendingFollowUps.TryDequeue(out var next) ? next : null;
        }
    }

    // Queued instructions must not carry over after a failed turn or a session switch.
    private int ClearMidTurnQueues()
    {
        lock (_midTurnLock)
        {
            var droppedFollowUps = _pendingFollowUps.Count;
            _pendingSteers.Clear();
            _pendingFollowUps.Clear();

            return droppedFollowUps;
        }
    }

    private void DropMidTurnQueuesOnAbort()
    {
        var dropped = ClearMidTurnQueues();
        if (dropped > 0)
        {
            var noun = dropped == 1 ? "follow-up" : "follow-ups";
            _terminal.WriteError(string.Create(CultureInfo.InvariantCulture, $"Dropped {dropped} queued {noun}."));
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
            await using (_midTurnEnabled ? _terminal.BeginMidTurnInput(EnqueueMidTurnInput) : null)
            {
                result = await RootTurnLoop(handOffAfterRound).RunTurnAsync(nextPrompt, _currentPrefix, cancellationToken, nextBlocks, nextLeading, nextProvenance);
            }

            if (result.PlanPath != null)
            {
                planPath = result.PlanPath;
            }

            toolCalls += result.ToolCalls;

            if (!_midTurnEnabled || !result.IsSuccess || result.IsCanceled || TakeSteers().Steers is not { } steers)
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

    private static string MidTurnPreview(string text)
    {
        var single = DisplayText.OneLine(text);

        return single.Length <= _MidTurnPreviewChars ? single : single[..(_MidTurnPreviewChars - 1)] + "…";
    }
}
