using System.Globalization;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _ForkScope = "Both sessions share the current files. No files or Git branches are restored.";

    private async Task<bool> ForkCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        var number = 0;
        if (input.Words.Length > 1 && !TryTurnNumber(input.Argument, out number))
        {
            _terminal.WriteLine("Usage: /fork [turn]");
            return false;
        }

        try
        {
            var history = _store.ReadTurns(cancellationToken);
            if (number == 0)
            {
                if (await WaitForChildWakeRunsAsync() || PickTurn(history) is not { } selected)
                {
                    return false;
                }

                number = selected;
            }

            var source = Session.SessionId;
            await BranchAsync(history.Cut(number), cancellationToken);
            _terminal.WriteLine($"Forked through turn {number} into session {Session.SessionId} (mode '{Mode.ToWire()}'). /resume {DisplayText.Safe(source)} returns to the original.");
            _terminal.WriteLine(_ForkScope);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _terminal.WriteError($"Cannot fork: {DisplayText.OneLine(ex.Message)}");
        }

        return false;
    }

    private static bool TryTurnNumber(string input, out int turn) =>
        int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out turn) && turn > 0;

    private int? PickTurn(ConversationTurns history, bool rewind = false)
    {
        if (!rewind) _terminal.WriteLine(_ForkScope);
        foreach (var turn in history.Turns)
        {
            var state = turn.Complete ? "complete" : "incomplete or ambiguous";
            var label = $"  {turn.Number}  {state}  ";
            var preview = DisplayText.OneLine(turn.Prompt);
            _terminal.WriteLine(label + ToolActivityRenderer.Fit(preview, Math.Clamp(_terminal.Width - label.Length, 1, 120)));
        }

        if (!history.Turns.Any(t => t.Complete))
        {
            _terminal.WriteLine(rewind ? "No completed turns to rewind." : "No completed turns to fork.");
            return null;
        }

        var question = rewind ? "Rewind before which turn?" : "Fork through which turn?";
        _terminal.Write(question + " (Enter cancels) ");
        var answer = ReadOfferLine(question)?.Trim();
        if (string.IsNullOrEmpty(answer))
        {
            return null;
        }

        if (!TryTurnNumber(answer, out var number))
        {
            _terminal.WriteError(rewind ? "Expected a positive turn number. Rewind canceled." : "Expected a positive turn number. Fork canceled.");
            return null;
        }

        return number;
    }

    // Rewind can also select a pre-turn cut, including an empty prefix before the first prompt.
    internal async Task BranchAsync(ConversationCut cut, CancellationToken cancellationToken)
    {
        var baseline = await CaptureBaselineAsync(cancellationToken);
        var header = new SessionHeader(Guid.CreateVersion7().ToString(), _projectRoot, CurrentProfileName, CurrentPrefixHashes());
        var committed = false;
        OpenedSession? opened = null;
        BranchBinding? binding = null;
        try
        {
            opened = _store.PublishBranch(cut, header, baseline, Mode, _additionalDirectoryTrusted, cancellationToken, staged =>
            {
                var callIds = SeedCallIds(staged.Session.Units);
                var session = new Session.Session(_projectRoot, CurrentProfile, header.SessionId, staged.Store, Session.RepoMap);
                session.Restore(StripReasoning(staged.Session.Units, CurrentProfile));
                var history = ExtractPromptHistory(session.Transcript);
                binding = new BranchBinding(session, callIds, history, BindSession(session, CurrentProfile, header.Profile, callIds));
            });
            var ready = binding!;
            await StopChatWakeRunsAsync();
            SwitchSession(opened.Store, ready.Session, ready.CallIds, header.Prefix, ready.Bound, ref committed, () =>
            {
                _pendingSessionStartContext = null;
                _pendingHandoffContext = null;
                _pendingChatJoin = 0;
                RestoreGoal(null);
                ResetDirsForFreshSession(carry: false);
                ResetCopyAnnouncements(opened.Session);
                Gate.Mode = Mode;
            });

            _terminal.SetHistory(ready.History);
            await ReplaceChatPaneAsync(cancellationToken);
        }
        finally
        {
            if (!committed)
            {
                if (opened != null)
                {
                    // Unlink while the lock is still held; another process must not be able to resume it first.
                    AtomicFile.TryDelete(opened.Store.FilePath);
                    opened.Store.Dispose();
                }
                DisposeIfNotCurrent(binding?.Bound.Provider);
            }
        }
    }

    private sealed record BranchBinding(Session.Session Session, ISet<string> CallIds, IReadOnlyList<string> History, BoundSession Bound);
}
