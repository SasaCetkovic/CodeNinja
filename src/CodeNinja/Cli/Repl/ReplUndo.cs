using CodeNinja.Session;

namespace CodeNinja.Cli;

public partial class Repl
{
    private TurnArchive.Capture? _checkpoint;
    internal Action<string, string>? CheckpointFault { get; set; }
    private TurnArchive Archive() => new(_projectRoot, _store, _sensitiveFiles) { Fault = CheckpointFault };
    private Action? ObserveTurnWrite(string path) => Volatile.Read(ref _checkpoint)?.Observe(path);

    private void EndCheckpoints() => Interlocked.Exchange(ref _checkpoint, null)?.Dispose();

    // A first Ctrl+C cancels the private wake wait, not the REPL lifetime. Unwind the prompt
    // (including any pending offer) without treating this as a recoverable snapshot failure.
    private sealed class WakeDrainCanceledException : OperationCanceledException { }

    private sealed class CaptureScope(Repl repl) : IDisposable
    {
        public void Dispose() => repl.EndCheckpoints();
    }

    private async Task<IDisposable> BeginCheckpointsAsync(CancellationToken ct)
    {
        await StartCheckpointAsync(ct);
        return new CaptureScope(this);
    }

    // Drain wake chains before reserving an idle interval. Ctrl+C cancels the operation too.
    private async Task<IDisposable?> PauseChildWakesAsync(CancellationToken ct)
    {
        var scheduler = _chat.Room.Scheduler;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (scheduler.TryPauseChildWakes() is { } pause) return pause;
            using var cancel = ct.Register(() => scheduler.CancelAll());
            if (await WaitForChildWakeRunsAsync()) return null;
        }
    }

    private async Task StartCheckpointAsync(CancellationToken ct, TurnArchive.Capture? continuation = null)
    {
        EndCheckpoints();
        if (_settings.Restricted || !Path.Exists(Path.Combine(_projectRoot, ".git"))) return;
        using var pause = await PauseChildWakesAsync(ct);
        if (pause == null) throw new WakeDrainCanceledException();
        try
        {
            continuation?.ReacquireLease();
            Volatile.Write(ref _checkpoint, continuation ?? await Archive().BeginAsync(Session.ExchangeUnits.Count, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _terminal.WriteError("Turn checkpoint unavailable: " + DisplayText.Safe(ex.Message));
        }
    }

    private async Task<TurnArchive.Capture?> CompleteCheckpointAsync(TurnResult result, CancellationToken ct)
    {
        if (_checkpoint == null) return null;
        using var pause = await PauseChildWakesAsync(ct);
        // Observe through the last wake write, then detach before any deferred wake or offer can run.
        var checkpoint = Interlocked.Exchange(ref _checkpoint, null)!;
        try
        {
            if (pause == null) throw new WakeDrainCanceledException();
            if (!result.IsSuccess || result.IsCanceled || result.IsHandedOff) return null;
            await checkpoint.CompleteAsync(ReadTurns(ct), ct);
            return checkpoint;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _terminal.WriteError("Turn checkpoint unavailable: " + DisplayText.Safe(ex.Message));
            return null;
        }
        finally
        {
            checkpoint.ReleaseLease();
        }
    }

    private async Task<bool> RewindCommandAsync(CommandInput input, CancellationToken ct)
    {
        var number = 0;
        var diff = input.Command == "/diff";
        var diffLast = diff && input.Argument.Equals("last", StringComparison.OrdinalIgnoreCase);
        if (input.Words.Length > 1 && (input.Command == "/undo" || !diffLast && !TryTurnNumber(input.Argument, out number)))
        {
            _terminal.WriteLine(input.Command switch
            {
                "/diff" => "Usage: /diff [last|turn]",
                "/undo" => "Usage: /undo",
                _ => "Usage: /rewind [turn]"
            });
            return false;
        }
        try
        {
            if (!diff && await WaitForChildWakeRunsAsync()) return false;
            var history = ReadTurns(ct);
            if (input.Command == "/rewind" && number == 0)
            {
                if (PickTurn(history, rewind: true) is not { } selected) return false;
                number = selected;
            }
            var latest = history.Turns.Count;
            if (latest == 0) throw new IOException("No completed turns.");
            if (number == 0) number = latest;
            var cut = history.Cut(number, before: true);
            var last = diff ? number : latest;
            _terminal.WriteLine($"Preview turns {number}–{last}. An interval is not proof of authorship.");
            _terminal.WriteLine("Excludes external services, commands outside the workspace and unrecorded side effects.");
            var preview = await ShowTurnPreviewAsync(history, number, last, ct);
            if (diff) return false;

            var files = preview is { Conflicts.Count: 0 } && preview.Targets.Any(t => t.NetChange) &&
                        preview.Targets.All(CanRestore) && history.Turns[^1].End == history.UnitCount;
            if (!files) _terminal.WriteLine("File restore unavailable: requires complete verified changes and edit permissions.");
            _terminal.WriteLine($"Conversation: branch before turn {number}; the original session stays available. Files are shared.");
            const string question = "Rewind what?";
            _terminal.Write(question + (files ? " [files/conversation/both/Enter cancels] " : " [conversation/Enter cancels] "));
            var answer = ReadOfferLine(question)?.Trim().ToLowerInvariant();
            var restore = answer is "files" or "both";
            var branch = answer is "conversation" or "both";
            if ((!restore && !branch) || (restore && !files))
            {
                _terminal.WriteLine("Rewind canceled.");
                return false;
            }
            // Do not block new wakes during confirmation. Recheck the selection after they drain,
            // and keep both restore and the optional branch baseline within one idle interval.
            using var pause = await PauseChildWakesAsync(ct);
            if (pause == null) return false;
            var original = Session.SessionId;
            if (branch && cut.DirectoryDependencies.SelectMany(group => group).Any(dir => !_additionalDirectoryTrusted(dir)))
                throw new IOException("Saved additional directory requires separate trust.");
            if (restore)
            {
                var mutations = _chat.Room.CoordinatedFiles;
                using var barrier = mutations is null ? null : await mutations.TryRestoreAsync(ct);
                if (mutations is not null && barrier is null)
                {
                    throw new IOException("Workspace busy: a native file change or another restore is still in progress. Try again after it finishes.");
                }

                await Archive().RestoreAsync(history, preview!, CanRestore, branch ? SwitchAsync : null, ct);
                _terminal.WriteLine($"Restored verified files to before turn {number}.");
            }
            else await SwitchAsync(ct);
            if (branch) _terminal.WriteLine($"Branched into {Session.SessionId}. /resume {DisplayText.Safe(original)} returns to the original.");

            async Task SwitchAsync(CancellationToken token)
            {
                try
                {
                    await BranchAsync(cut, token);
                }
                catch (Exception ex) when (Session.SessionId != original)
                {
                    // The switch committed; a subsequent UI failure must not roll back its file baseline.
                    _terminal.WriteError("Branch opened with warning: " + DisplayText.Safe(ex.Message));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _terminal.WriteError($"{input.Command} failed: {DisplayText.Safe(ex.Message)}");
        }
        return false;
    }

    private bool CanRestore(TurnChange change) => !_settings.Restricted && !_chat.Room.Scheduler.ChildWakeRunning &&
        Gate.AllowsRestore(Mode, Path.Combine(_projectRoot, change.Path), deleting: change.Before == null && change.After != null);

    private async Task<TurnPreview?> ShowTurnPreviewAsync(ConversationTurns history, int first, int last, CancellationToken ct)
    {
        if (_settings.Restricted || !Path.Exists(Path.Combine(_projectRoot, ".git")))
        {
            _terminal.WriteLine("No file coverage: turn snapshots require a trusted Git worktree.");
            return null;
        }
        try
        {
            var preview = await Archive().PreviewAsync(history, first, last, ct);
            foreach (var line in preview.Lines) _terminal.WriteLine(DisplayText.Safe(line));
            if (preview.Targets.Count == 0) _terminal.WriteLine("No eligible file changes recorded.");
            foreach (var excluded in preview.Excluded.Order(StringComparer.Ordinal)) _terminal.WriteLine("  excluded " + DisplayText.Safe(excluded));
            foreach (var (path, reason) in preview.Conflicts) _terminal.WriteLine("  conflict " + DisplayText.Safe($"{path}: {reason}"));
            return preview;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _terminal.WriteError("No file coverage: " + DisplayText.Safe(ex.Message));
            return null;
        }
    }
}
