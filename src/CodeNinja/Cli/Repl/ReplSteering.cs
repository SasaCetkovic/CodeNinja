using System.Globalization;
using CodeNinja.Hooks;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     Mid-run steering and follow-up queueing for the interactive REPL: while a root turn runs on an interactive
///     terminal, typing submits either a steer message (delivered at the next tool-result boundary as a
///     <c>&lt;cn-context kind="steer"&gt;</c> block, or as an immediate continuation turn if the turn has no further tool
///     calls) or a follow-up message (queued to run as the next prompt once the current turn completes). Canceled or
///     failed turns and session switches drop queued messages so stale instructions never run unexpectedly.
/// </summary>
public partial class Repl
{
    private const int _MidTurnPreviewChars = 80;

    private readonly Lock _midTurnLock = new();
    private readonly List<string> _pendingSteers = [];
    private readonly Queue<string> _pendingFollowUps = new();

    // Enabled only during interactive Repl.RunAsync; one-shot runs never capture mid-turn keyboard input.
    private bool _midTurnEnabled;

    /// <summary>
    ///     Records one steer or follow-up message submitted while a root turn is running and prints a single-line
    ///     confirmation on stderr.
    /// </summary>
    private void EnqueueMidTurnInput(MidTurnInput input)
    {
        var text = input.Text?.Trim();
        if (string.IsNullOrEmpty(text))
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
        _toolActivity.WriteStatus($"{label}: {MidTurnPreview(text)}");
    }

    /// <summary>
    ///     Appended to every root tool result by <see cref="Tools.ToolInvoker.ResultSuffix" />: any pending steer
    ///     messages as a <c>&lt;cn-context kind="steer"&gt;</c> block, followed by any unread session-chat messages.
    /// </summary>
    private string? RootToolResultSuffix()
    {
        var steer = TakeSteerBlock();
        var chat = RootChatBlock();

        return (steer, chat) switch
        {
            (null, null) => null,
            (not null, null) => steer,
            (null, not null) => chat,
            _ => $"{steer}\n{chat}"
        };
    }

    /// <summary>Atomically drains pending steer messages and formats them as a <c>&lt;cn-context kind="steer"&gt;</c> block.</summary>
    private string? TakeSteerBlock()
    {
        List<string>? drained;
        lock (_midTurnLock)
        {
            if (_pendingSteers.Count == 0)
            {
                return null;
            }

            drained = [.. _pendingSteers];
            _pendingSteers.Clear();
        }

        return FormatSteerBlock(drained);
    }

    /// <summary>
    ///     Atomically drains pending steer messages that arrived after a turn's last tool call, joined as the user prompt
    ///     of an immediate continuation turn; null when none are pending.
    /// </summary>
    private string? TakeSteerContinuation()
    {
        lock (_midTurnLock)
        {
            if (_pendingSteers.Count == 0)
            {
                return null;
            }

            var joined = string.Join("\n\n", _pendingSteers);
            _pendingSteers.Clear();

            return joined;
        }
    }

    /// <summary>Dequeues the next follow-up prompt queued during an earlier turn, or null when the queue is empty.</summary>
    private string? TakeFollowUp()
    {
        lock (_midTurnLock)
        {
            return _pendingFollowUps.TryDequeue(out var next) ? next : null;
        }
    }

    /// <summary>Drops all pending steer and follow-up messages and returns how many follow-ups were discarded.</summary>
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

    /// <summary>
    ///     Clears pending steers and follow-ups after a canceled or failed turn, printing one stderr note if any queued
    ///     follow-ups were dropped.
    /// </summary>
    private void DropMidTurnQueuesOnAbort()
    {
        var dropped = ClearMidTurnQueues();
        if (dropped > 0)
        {
            var noun = dropped == 1 ? "follow-up" : "follow-ups";
            _terminal.WriteError(string.Create(CultureInfo.InvariantCulture, $"Dropped {dropped} queued {noun}."));
        }
    }

    /// <summary>
    ///     Runs one root turn through <see cref="TurnLoop" /> while listening for mid-turn steering and follow-up input in
    ///     interactive sessions. Any steer arriving after the last tool call runs an immediate continuation turn before
    ///     returning.
    /// </summary>
    private async Task<TurnResult> RunRootTurnAsync(
        string prompt,
        IReadOnlyList<string>? contextBlocks,
        AssistantExchangeUnit? leadingUnit = null,
        Func<bool>? handOffAfterRound = null,
        CancellationToken cancellationToken = default)
    {
        var planPath = (string?)null;
        var toolCalls = 0;
        var nextPrompt = prompt;
        var nextBlocks = contextBlocks;
        var nextLeading = leadingUnit;
        TurnResult result;

        while (true)
        {
            await using (_midTurnEnabled ? _terminal.BeginMidTurnInput(EnqueueMidTurnInput) : null)
            {
                result = await RootTurnLoop(handOffAfterRound).RunTurnAsync(nextPrompt, _currentPrefix, cancellationToken, nextBlocks, nextLeading);
            }

            if (result.PlanPath != null)
            {
                planPath = result.PlanPath;
            }

            toolCalls += result.ToolCalls;

            if (!_midTurnEnabled || !result.IsSuccess || result.IsCanceled || TakeSteerContinuation() is not { } steer)
            {
                break;
            }

            nextPrompt = steer;
            nextBlocks = BeginTurn().ToList();
            nextLeading = null;
        }

        return result with { PlanPath = planPath, ToolCalls = toolCalls };
    }

    /// <summary>Formats one or more mid-turn steering instructions as a <c>&lt;cn-context kind="steer"&gt;</c> block.</summary>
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
