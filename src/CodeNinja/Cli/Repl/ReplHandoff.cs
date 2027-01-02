using System.Security;
using System.Text;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _HandoffQuestion = "Start a fresh session from it?";
    private const string _HandoffOffer = _HandoffQuestion + " [Y/e/n]";
    private const string _HandoffUsage = "Usage: /handoff, /handoff skip-notes, or /handoff review <file>";

    // Only operator turns can read an answer. A chat wake may have interrupted an existing prompt.
    private async Task<InputOutcome> OperatorTurnEndAsync(TurnResult result, InputOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome.EndsSession || result.IsCanceled)
        {
            return outcome;
        }

        if (!result.IsSuccess && ContextOverflow.IsContextTooLong(result.Error))
        {
            return await OfferOverflowHandoffAsync(cancellationToken);
        }

        ShowTurnEnd(result);
        return outcome;
    }

    // A rejection cannot be fixed by sending the full transcript again for notes. Ask before writing
    // anything or switching sessions. Like /handoff, wait for the operator's next prompt to continue.
    private async Task<InputOutcome> OfferOverflowHandoffAsync(CancellationToken cancellationToken)
    {
        if (_settings.Restricted)
        {
            _logger.Recovery("contextOverflow", 1, "restricted");
            _terminal.WriteError("Context too long. Handoff requires project trust; use /clear to start fresh.");
            return InputOutcome.Continue;
        }

        if (await WaitForChildWakeRunsAsync() || cancellationToken.IsCancellationRequested)
        {
            _logger.Recovery("contextOverflow", 1, "canceled");
            return InputOutcome.Continue;
        }

        const string question = "Context too long. Write /handoff without model notes and start a fresh session?";
        _terminal.WriteError(question + " [y/N] Switching clears drafts. Other input continues here.");
        var answer = ReadOfferLine(question);
        var choice = answer?.Trim().ToLowerInvariant();
        if (choice is not ("y" or "yes" or "/handoff"))
        {
            _logger.Recovery("contextOverflow", 1, "declined");
            // A prompt or slash command typed before the question was visible is still user input.
            return choice is null or "" or "n" or "no" ? InputOutcome.Continue : new InputOutcome(false, answer);
        }

        _logger.Recovery("contextOverflow", 1, "handoff");
        var outcome = await AutoHandoffAsync(skipNotes: true, jsonLines: null, cancellationToken);
        if (outcome.Continued)
        {
            _terminal.WriteLine("Your next prompt carries the handoff.");
        }
        else
        {
            _logger.Recovery("contextOverflow", 1, outcome.Canceled ? "canceled" : "failed");
        }

        return InputOutcome.Continue;
    }

    private async Task HandoffAsync(bool skipNotes, CancellationToken cancellationToken)
    {
        if (Session.Transcript.Count == 0)
        {
            _terminal.WriteLine("Nothing to hand off: this session has no messages yet.");
            return;
        }

        var written = await WriteHandoffAsync(reviewed: true, skipReason: skipNotes ? "skipped at your request" : null, cancellationToken);

        if (written.Path is not { } path || written.Relative is not { } relative)
        {
            return;
        }

        _terminal.WriteLine($"Handoff written to {DisplayText.Safe(relative)}");

        // Don't let a child's wake run interrupt the handoff question.
        await WaitForChildWakeRunsAsync();
        var fileText = OfferFreshSession(path, relative);
        if (fileText != null)
        {
            await StartFreshSessionAsync(
                new HandoffFile(relative, fileText),
                sessionId => _terminal.WriteLine($"Started session {sessionId} from {DisplayText.Safe(relative)} (profile '{DisplayText.Safe(CurrentProfileName)}', mode '{Mode.ToWire()}'). Your next prompt carries the handoff."),
                cancellationToken);
        }
    }

    private async Task<HandoffWritten> WriteHandoffAsync(bool reviewed, string? skipReason, CancellationToken cancellationToken)
    {
        if (_settings.Restricted)
        {
            return new HandoffWritten(null, null, null, "Handoff requires project trust.", Canceled: false);
        }

        // The facts describe the session before the notes request joins it.
        var facts = Handoff.ExtractFacts(Session.Transcript, _projectRoot, _settings.Handoff?.TestCommands ?? HandoffSettings.DefaultTestCommands, ReadSpill);

        var filesChanged = await FilesChangedFactAsync(cancellationToken);

        if (filesChanged == null)
        {
            return HandoffWritten.WasCanceled;
        }

        var notes = skipReason == null
            ? await RequestHandoffNotesAsync(cancellationToken)
            : new HandoffNotes(null, skipReason, Canceled: false);

        if (notes.Canceled)
        {
            return HandoffWritten.WasCanceled;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (notes.Text == null)
        {
            facts = Handoff.WithLatestInstructions(facts, Session.Transcript);
        }

        var created = DateTime.UtcNow;
        var content = Handoff.Render(Session.SessionId, created, facts, filesChanged, notes.Text, notes.MissingReason, reviewed);

        var folder = Path.Combine(_projectRoot, Handoff.Folder);
        string path;
        try
        {
            path = Handoff.WriteNew(folder, created, Handoff.Slug(facts.OriginalTask), content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            var reason = DisplayText.Safe($"cannot write handoff in {folder}: {ex.Message}");
            _terminal.WriteError(reason);

            return new HandoffWritten(Path: null, Relative: null, Content: null, Failure: reason, Canceled: false);
        }

        return new HandoffWritten(path, RelativeToProject(path), content, Failure: null, Canceled: false);
    }

    private string RelativeToProject(string path)
    {
        return Path.GetRelativePath(_projectRoot, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    private async Task<AutoHandoffOutcome> AutoHandoffAsync(bool skipNotes, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        var written = await WriteHandoffAsync(reviewed: false, skipReason: skipNotes ? Handoff.NotesTooFull : null, cancellationToken);

        if (written.Canceled)
        {
            return new AutoHandoffOutcome(Continued: false, Failure: null, Canceled: true);
        }

        if (written.Relative is not { } relative || written.Content is not { } content)
        {
            return new AutoHandoffOutcome(Continued: false, written.Failure ?? "cannot write handoff", Canceled: false);
        }

        var from = Session.SessionId;
        var failure = await StartFreshSessionAsync(
            new HandoffFile(relative, content),
            to =>
            {
                if (jsonLines != null)
                {
                    jsonLines.Handoff(relative, from, to);
                }
                else
                {
                    _terminal.WriteError($"handoff: wrote {DisplayText.Safe(relative)}; continuing in session {to}");
                }
            },
            cancellationToken);

        return new AutoHandoffOutcome(failure == null, failure, Canceled: false);
    }

    private async Task<string?> FilesChangedFactAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SnapshotResult? result;

        try
        {
            using (_terminal.RegisterTurnCancellation(cts))
            {
                var check = await WorkingTreeSnapshots.CheckAsync(_projectRoot, cts.Token);
                result = check.Status != SnapshotStatus.Ok
                    ? check
                    : _store.BaselineTree is { } baseline
                        ? await WorkingTreeSnapshots.ChangedFilesAsync(_projectRoot, _sessionFolder, baseline, cts.Token)
                        : null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _terminal.WriteError("Handoff canceled.");
            return null;
        }

        return result switch
        {
            null => "Not available: no baseline was recorded for this session.",
            { Status: SnapshotStatus.NotGit } => "Not available: not a git repository.",
            { Status: SnapshotStatus.Failed } => $"Not available: {result.Text}",
            { Text.Length: 0 } => "None.",
            _ => string.Join('\n', result.Text.Split('\n').Select(line => "- " + line))
        };
    }

    // A path embedded in shell output must not let the handoff read arbitrary files.
    private string? ReadSpill(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_sessionFolder)) + Path.DirectorySeparatorChar;

            return full.StartsWith(folder, StringComparison.Ordinal) ? File.ReadAllText(full) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            return null;
        }
    }

    // Bypass tool execution and hooks even if the model ignores tool_choice: none.
    private async Task<HandoffNotes> RequestHandoffNotesAsync(CancellationToken cancellationToken)
    {
        var client = new ChatClientBuilder(WithRootHistory(_providerPipelines.Diagnostics(_provider, record => RecordRootUsage(record, "handoff"))))
            .ConfigureOptions(options => options.ToolMode = ChatToolMode.None)
            .Build();

        var turnLoop = new TurnLoop(Session, client, _terminal, Tools);
        var result = await turnLoop.RunTurnAsync(Handoff.NotesPrompt, _currentPrefix, cancellationToken,
            provenance: PromptProvenance.Synthetic("handoff-notes"));

        if (result.IsCanceled)
        {
            return new HandoffNotes(null, null, Canceled: true);
        }

        if (!result.IsSuccess)
        {
            // Text a failed response streamed was never committed, so it gets no assistant event.
            JsonLines?.ResponseDiscarded();

            if (ContextOverflow.IsContextTooLong(result.Error))
            {
                _logger.Recovery("contextOverflow", 1, "notesOmitted");
                return new HandoffNotes(null, Handoff.NotesTooFull, Canceled: false);
            }

            return new HandoffNotes(null, result.Error?.Message ?? "the request failed", Canceled: false);
        }

        var text = result.AssistantMessage?.Text ?? string.Empty;

        return string.IsNullOrWhiteSpace(text)
            ? new HandoffNotes(null, "the model wrote no text", Canceled: false)
            : new HandoffNotes(text, null, Canceled: false);
    }

    private string? OfferFreshSession(string path, string relative)
    {
        while (true)
        {
            _terminal.Write(_HandoffOffer + " ");
            var answer = ReadOfferLine(_HandoffQuestion);
            switch (answer?.Trim().ToLowerInvariant())
            {
                case null or "n" or "no":
                    return null;
                case "" or "y" or "yes":
                    return ReadHandoffFile(path, relative);
                case "e" or "edit":
                    if (TryEditHandoff(path, relative, out var edited))
                    {
                        return edited;
                    }

                    continue;
                default:
                    continue;
            }
        }
    }

    // False repeats the offer. Return true with null text on cancellation to keep the current session.
    private bool TryEditHandoff(string path, string relative, out string? fileText)
    {
        fileText = null;
        var editor = ExternalEditor.Resolve(_settings.Editor?.Variable);
        if (editor is null)
        {
            _terminal.WriteLine("Editing the handoff needs an editor: set $EDITOR or $VISUAL (for example, export EDITOR=nano)");

            return false;
        }

        // CodeNinja waits for the user while the editor runs, as at the offer.
        EditorOutcome outcome;
        BeginStatusIdle();
        try
        {
            outcome = RunEditor(editor, path);
        }
        finally
        {
            EndStatusIdle();
        }

        switch (outcome)
        {
            case EditorOutcome.Canceled:
                return true;
            case EditorOutcome.Failed:
                return false;
        }

        fileText = ReadHandoffFile(path, relative);

        return true;
    }

    private string? ReadHandoffFile(string path, string relative)
    {
        try
        {
            return File.ReadAllText(path, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or SecurityException)
        {
            _terminal.WriteError(DisplayText.Safe($"cannot read handoff {relative}: {ex.Message}"));

            return null;
        }
    }

    // Keep the current session usable until both files record the handoff. A failed write must
    // leave the caller in the original session, without a partial replacement.
    private async Task<string?> StartFreshSessionAsync(HandoffFile? handoff, Action<string> announce, CancellationToken cancellationToken)
    {
        var baselineTree = await CaptureBaselineAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var previousId = Session.SessionId;
        var sessionId = Guid.CreateVersion7().ToString();
        var profileName = CurrentProfileName;
        var hashes = CurrentPrefixHashes();

        // After /clear the user can switch profiles before the first prompt creates the file.
        Func<SessionHeader> header = handoff != null
            ? () => new SessionHeader(sessionId, _projectRoot, profileName, hashes)
            : () =>
            {
                var created = CurrentPrefixHashes();
                _recordedPrefix = created;

                return new SessionHeader(sessionId, _projectRoot, CurrentProfileName, created);
            };
        var store = SessionStore.Create(_sessionFolder, sessionId, header, baselineTree);

        var session = new Session.Session(_projectRoot, CurrentProfile, sessionId, store, Session.RepoMap);
        var callIds = new HashSet<string>(StringComparer.Ordinal);

        IChatClient? newProvider = null;
        var committed = false;
        var deleteFile = false;
        try
        {
            var bound = BindSession(session, CurrentProfile, profileName, callIds);
            newProvider = bound.Provider;

            if (handoff != null)
            {
                // The fresh file is ours from here, unless a file of that name already existed.
                deleteFile = true;
                if (WriteHandoffEvents(store, previousId, handoff.Relative, out var freshFileInUse) is { } failure)
                {
                    deleteFile = !freshFileInUse;

                    return failure;
                }
            }

            var handoffContext = handoff is null ? null : Handoff.ContextBlock(handoff.Text);
            await StopChatWakeRunsAsync();
            SwitchSession(store, session, callIds, hashes, bound, ref committed, () =>
            {
                _announcedMode = null;
                _pendingHandoffContext = handoffContext;
                _pendingChatJoin = handoff is null ? 0 : _chat.Room.Chat.Messages.Count;
                ResetDirsForFreshSession(carry: handoff != null);
                if (handoff is null)
                {
                    RestoreGoal(null);
                }
            }, carryChat: handoff != null);
        }
        catch (Exception ex) when (!committed && ex is not OperationCanceledException)
        {
            return FailFreshSession($"cannot start a fresh session: {ex.Message}");
        }
        finally
        {
            if (!committed)
            {
                DisposeIfNotCurrent(newProvider);
                store.Dispose();
                if (deleteFile)
                {
                    TryDeleteSessionFile(store.FilePath);
                }
            }
        }

        announce(sessionId);
        await ReplaceChatPaneAsync(cancellationToken);

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync(handoff is null ? "clear" : "startup", cancellationToken);

        return null;
    }

    // Write the new file first so a failure can't leave the old file pointing at a missing session.
    private string? WriteHandoffEvents(SessionStore store, string previousId, string relative, out bool freshFileInUse)
    {
        freshFileInUse = false;
        try
        {
            store.AppendHandoffEvent(previousId, store.SessionId, relative);
            AppendCarriedGoal(store);
            AppendCarriedDirs(store);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            freshFileInUse = ex is SessionInUseException;

            return FailFreshSession($"cannot create session file {store.FilePath}: {ex.Message}");
        }

        try
        {
            _store.AppendHandoffEvent(previousId, store.SessionId, relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return FailFreshSession($"cannot record handoff in {_store.FilePath}: {ex.Message}");
        }

        return null;
    }

    private string FailFreshSession(string reason)
    {
        reason = DisplayText.Safe(reason);
        _terminal.WriteError(reason);

        return reason;
    }

    private static void TryDeleteSessionFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cleanup error must not mask the original handoff failure.
        }
    }

    private void ShowUnreviewedHandoffs()
    {
        if (_settings.Restricted)
        {
            return;
        }

        var folder = Path.Combine(_projectRoot, Handoff.Folder);
        List<string> files;
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            files = Directory.EnumerateFiles(folder, "*.md")
                .Where(file => file.EndsWith(".md", StringComparison.Ordinal))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return;
        }

        foreach (var file in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(file, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                           or SecurityException)
            {
                continue;
            }

            if (Handoff.IsUnreviewed(text))
            {
                _terminal.WriteLine($"Unreviewed handoff: {DisplayText.Safe(RelativeToProject(file))} (/handoff review {DisplayText.Safe(Path.GetFileName(file))})");
            }
        }
    }

    private void ReviewHandoff(string name)
    {
        if (ResolveHandoffFile(name) is not { } path)
        {
            _terminal.WriteLine($"No handoff file {DisplayText.Safe(name)} in {Handoff.Folder}.");

            return;
        }

        var editor = ExternalEditor.Resolve(_settings.Editor?.Variable);
        if (editor is null)
        {
            _terminal.WriteLine("Reviewing a handoff needs an editor: set $EDITOR or $VISUAL (for example, export EDITOR=nano)");

            return;
        }

        if (RunEditor(editor, path) != EditorOutcome.Saved)
        {
            return;
        }

        var relative = RelativeToProject(path);

        if (ReadHandoffFile(path, relative) is not { } text)
        {
            return;
        }

        if (Handoff.MarkReviewed(text) is not { } marked)
        {
            _terminal.WriteLine($"{DisplayText.Safe(relative)} has no front matter; not marked reviewed.");

            return;
        }

        try
        {
            if (!string.Equals(marked, text, StringComparison.Ordinal))
            {
                File.WriteAllText(path, marked, new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or SecurityException)
        {
            _terminal.WriteError(DisplayText.Safe($"cannot write handoff {relative}: {ex.Message}"));

            return;
        }

        _terminal.WriteLine($"Marked {DisplayText.Safe(relative)} reviewed.");
    }

    private string? ResolveHandoffFile(string name)
    {
        try
        {
            var folder = Path.GetFullPath(Path.Combine(_projectRoot, Handoff.Folder));
            var full = Path.GetFullPath(Path.GetFileName(name) == name
                ? Path.Combine(folder, name)
                : Path.Combine(_projectRoot, name));

            return string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(folder), ProjectPaths.Comparison)
                   && full.EndsWith(".md", StringComparison.Ordinal)
                   && File.Exists(full)
                ? full
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or SecurityException)
        {
            return null;
        }
    }

    private sealed record HandoffWritten(
        string? Path,
        string? Relative,
        string? Content,
        string? Failure,
        bool Canceled)
    {
        public static readonly HandoffWritten WasCanceled = new(Path: null, Relative: null, Content: null, Failure: null, Canceled: true);
    }

    private sealed record HandoffFile(string Relative, string Text);

    private sealed record AutoHandoffOutcome(bool Continued, string? Failure, bool Canceled);

    private sealed record HandoffNotes(string? Text, string? MissingReason, bool Canceled);
}
