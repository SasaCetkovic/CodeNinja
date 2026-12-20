using System.Security;
using System.Text;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     <c>/handoff</c>: writes <c>.agents/handoffs/&lt;timestamp&gt;-&lt;slug&gt;.md</c> with the harness's facts and the
///     model's notes, then offers to continue in a fresh session that carries the file in its first user message. History
///     is never summarized or replaced: the current session stays as it was, plus the notes request and its answer.
///     A one-shot run hands off the same way by itself, with <c>reviewed: false</c> and no offer, and
///     <c>/handoff review &lt;file&gt;</c> marks such a file reviewed after the user has read it in the editor.
/// </summary>
public partial class Repl
{
    private const string _HandoffQuestion = "Start a fresh session from it?";
    private const string _HandoffOffer = _HandoffQuestion + " [Y/e/n]";
    private const string _HandoffUsage = "Usage: /handoff, or /handoff review <file>";

    private async Task HandoffAsync(CancellationToken cancellationToken)
    {
        if (Session.Transcript.Count == 0)
        {
            _terminal.WriteLine("Nothing to hand off: this session has no messages yet.");
            return;
        }

        var written = await WriteHandoffAsync(reviewed: true, skipNotes: false, cancellationToken);

        if (written.Path is not { } path || written.Relative is not { } relative)
        {
            return;
        }

        _terminal.WriteLine($"Handoff written to {DisplayText.Safe(relative)}");

        // The offer is never preempted: a child's wake run ends before it is asked.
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

    /// <summary>
    ///     The handoff writer <c>/handoff</c> and the automatic handoff share: the facts, the files changed, the model's
    ///     notes (or, with <paramref name="skipNotes" />, <see cref="Handoff.NotesTooFull" /> without a request), then a new
    ///     file under <see cref="Handoff.Folder" />. A Ctrl+C cancels it before anything is written.
    /// </summary>
    /// <param name="reviewed">The front matter's <c>reviewed</c> value: false for an automatic handoff.</param>
    private async Task<HandoffWritten> WriteHandoffAsync(bool reviewed, bool skipNotes, CancellationToken cancellationToken)
    {
        // The facts describe the session before the notes request joins it.
        var facts = Handoff.ExtractFacts(Session.Transcript, _projectRoot, _settings.Handoff?.TestCommands ?? HandoffSettings.DefaultTestCommands, ReadSpill);

        var filesChanged = await FilesChangedFactAsync(cancellationToken);

        if (filesChanged == null)
        {
            return HandoffWritten.WasCanceled;
        }

        var notes = skipNotes
            ? new HandoffNotes(null, Handoff.NotesTooFull, Canceled: false)
            : await RequestHandoffNotesAsync(cancellationToken);

        if (notes.Canceled)
        {
            return HandoffWritten.WasCanceled;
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

    /// <summary>
    ///     A one-shot run's automatic handoff: writes the file with <c>reviewed: false</c> through the shared writer,
    ///     then switches to a fresh session exactly as <c>/handoff</c>'s <c>Y</c> does, with the file as written and no
    ///     offer. The switch is announced on stderr in text mode, and as the <c>handoff</c> event in jsonl mode once both
    ///     session files hold the link. A failure has printed its reason; a Ctrl+C leaves no fresh session.
    /// </summary>
    /// <param name="skipNotes">True when the context is too full for the notes request (see <see cref="WriteHandoffAsync" />).</param>
    private async Task<AutoHandoffOutcome> AutoHandoffAsync(bool skipNotes, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        var written = await WriteHandoffAsync(reviewed: false, skipNotes, cancellationToken);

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

    /// <summary>
    ///     The files-changed fact as shown in the file: one <c>- &lt;status&gt; &lt;path&gt;</c> line per file that differs
    ///     between the session's <c>/diff</c> baseline and the working tree, <c>None.</c>, or <c>Not available: …</c>.
    ///     Null after a Ctrl+C, which cancels the handoff.
    /// </summary>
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

    /// <summary>
    ///     A truncated shell result's spill file, read only when it is inside this project's session folder; null when
    ///     it is not or cannot be read.
    /// </summary>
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

    /// <summary>
    ///     The model's notes: one request with the stable prefix, the transcript and <see cref="Handoff.NotesPrompt" />, sent
    ///     with the session's tools and <c>tool_choice: none</c> through the provider-diagnostics decorator only, so no
    ///     tool runs (a call the model makes anyway is committed as <c>error: not executed</c>), no hook runs and nothing is
    ///     repaired. The request and its answer are committed like a turn. A failure gives the missing-notes reason
    ///     (<see cref="Handoff.NotesTooFull" /> for a too-long rejection); a Ctrl+C cancels the handoff.
    /// </summary>
    private async Task<HandoffNotes> RequestHandoffNotesAsync(CancellationToken cancellationToken)
    {
        var client = new ChatClientBuilder(_providerPipelines.Diagnostics(_provider, RecordRootProviderCall))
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

            // The same transcript plus a prompt was too long: the notes cannot fit.
            var missingReason = ContextOverflow.IsContextTooLong(result.Error)
                ? Handoff.NotesTooFull
                : result.Error?.Message ?? "the request failed";

            return new HandoffNotes(null, missingReason, Canceled: false);
        }

        var text = result.AssistantMessage?.Text ?? string.Empty;

        return string.IsNullOrWhiteSpace(text)
            ? new HandoffNotes(null, "the model wrote no text", Canceled: false)
            : new HandoffNotes(text, null, Canceled: false);
    }

    /// <summary>
    ///     Asks <see cref="_HandoffOffer" /> until it gets an answer. Returns the file's text, as read once the answer is
    ///     complete, for <c>Y</c>, <c>y</c>, <c>yes</c> or Enter, and for <c>e</c>/<c>edit</c> after the file was edited in
    ///     the editor <c>editor.variable</c> chooses; null, keeping the current session, for <c>n</c>, <c>no</c>, end of
    ///     input, a Ctrl+C in the editor or a file that cannot be read. No editor, or one that fails, prints one line and
    ///     asks again, as does any other answer.
    /// </summary>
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

    /// <summary>
    ///     The <c>e</c> answer: edits the handoff in the editor <c>editor.variable</c> chooses. False to ask again, after no
    ///     editor or one that failed; otherwise <paramref name="fileText" /> is the file's text, or null after a Ctrl+C in
    ///     the editor or for a file that cannot be read.
    /// </summary>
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

    /// <summary>
    ///     Binds a fresh session in this REPL, for a handoff or for <c>/clear</c>: a new UUIDv7 id with the same profile,
    ///     mode, tools and prefix (no rebuild), the current repository map, its own <c>/diff</c> baseline, call-id set, hook
    ///     runner, tool invoker, client and diagnostics log. For a handoff, its file is created at once with a
    ///     <c>handoff</c> event after the header and baseline, followed by the active goal's set event (the goal carries
    ///     over, counters kept); then the current session's file gets the same <c>handoff</c> event. Only after both writes
    ///     does the REPL switch over and release the old store. A failure before that keeps the current session, and the
    ///     new file is deleted. The handoff block rides on the fresh session's first user message, after its <c>mode</c>
    ///     block, and <c>SessionStart</c> runs with source <c>startup</c>. For <c>/clear</c>, nothing is written to either
    ///     file (the fresh one is created by its first prompt, as a new session's is, with a header built then), the fresh
    ///     session starts without a goal, and <c>SessionStart</c> runs with source <c>clear</c>. Either way the old session's
    ///     wake runs end, its chat closes and its children are released (they are not members of the next chat), and, in the
    ///     REPL with tmux panes on, a new chat pane opens. For a handoff, the fresh session's chat continues the closed one
    ///     (<see cref="CarryChat" />: the same messages and ids, saved at once to its own file, the old file untouched), and
    ///     its first user message carries <c>main</c>'s join block when that chat holds messages; for <c>/clear</c>, it starts
    ///     empty.
    /// </summary>
    /// <param name="handoff">The handoff file the fresh session carries; null for <c>/clear</c>.</param>
    /// <param name="announce">
    ///     Called with the fresh session's id right after the switch, before <c>SessionStart</c>
    ///     runs, to print its status line (a one-shot terminal's stdout lines are suppressed, so it picks its own output).
    /// </param>
    /// <returns>Null once switched; otherwise the reason it printed, and the current session stays.</returns>
    private async Task<string?> StartFreshSessionAsync(HandoffFile? handoff, Action<string> announce, CancellationToken cancellationToken)
    {
        var baselineTree = await CaptureBaselineAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var previousId = Session.SessionId;
        var sessionId = Guid.CreateVersion7().ToString();
        var profileName = CurrentProfileName;
        var hashes = CurrentPrefixHashes();

        // A cleared session's file is created by its first prompt, so, like the startup session's, its header describes
        // the state then (a /profile switch before it records nothing else).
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

            // Switch over: end the old chat's wake runs, bind the fresh session, then release what it replaced.
            var handoffContext = handoff is null ? null : Handoff.ContextBlock(handoff.Text);
            await StopChatWakeRunsAsync();
            SwitchSession(store, session, callIds, hashes, bound, ref committed, () =>
            {
                // Its first prompt announces the mode, then carries the handoff and the carried chat's join block; a
                // cleared session has none of them, nor a goal or additional directories.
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

    /// <summary>
    ///     The <c>handoff</c> event that links the fresh session to the current one, first in the fresh file (followed by the
    ///     carried goal), then in the current one. Null once both are written; otherwise the reason it printed, with
    ///     <paramref name="freshFileInUse" /> when a file of the fresh session's name already existed.
    /// </summary>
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

    /// <summary>Prints why no fresh session started, and returns it as printed.</summary>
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
            // Best effort: a stray file holds only a header, a baseline and the handoff event.
        }
    }

    /// <summary>
    ///     The unreviewed handoffs: one stdout line
    ///     <c>
    ///         Unreviewed handoff: &lt;relative path&gt; (/handoff review
    ///         &lt;file name&gt;)
    ///     </c>
    ///     for each <c>*.md</c> file directly in <see cref="Handoff.Folder" /> whose front matter has
    ///     <c>reviewed: false</c>, sorted by file name. Unreadable files are skipped. Display-only: nothing reaches the
    ///     transcript.
    /// </summary>
    private void ShowUnreviewedHandoffs()
    {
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

    /// <summary>
    ///     <c>/handoff review &lt;file&gt;</c>: opens a handoff file in the editor <c>editor.variable</c> chooses
    ///     (<see cref="ExternalEditor.Resolve" />), and after a saved edit sets its front matter to <c>reviewed: true</c>.
    ///     <paramref name="name" /> is a file name inside <see cref="Handoff.Folder" />, or a project-relative or absolute path
    ///     to a <c>.md</c> file directly in it. Without an editor, or when the editor fails or is canceled, the file is not
    ///     marked.
    /// </summary>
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

    /// <summary>
    ///     The full path of the existing <c>.md</c> file <paramref name="name" /> names directly in
    ///     <see cref="Handoff.Folder" />: a bare file name is looked up there, any other path is taken relative to the
    ///     project root (or as it is, when absolute). Null for anything else.
    /// </summary>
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

    /// <summary>
    ///     What <see cref="WriteHandoffAsync" /> did: the file's path, project-relative path and text once written; otherwise
    ///     the reason it printed, or <see cref="Canceled" /> after a Ctrl+C.
    /// </summary>
    private sealed record HandoffWritten(
        string? Path,
        string? Relative,
        string? Content,
        string? Failure,
        bool Canceled)
    {
        public static readonly HandoffWritten WasCanceled = new(Path: null, Relative: null, Content: null, Failure: null, Canceled: true);
    }

    /// <summary>The handoff a fresh session carries: the file's project-relative path and its text as read.</summary>
    private sealed record HandoffFile(string Relative, string Text);

    /// <summary>How an automatic handoff ended: <see cref="Continued" /> in a fresh session, or not, with the reason.</summary>
    private sealed record AutoHandoffOutcome(bool Continued, string? Failure, bool Canceled);

    private sealed record HandoffNotes(string? Text, string? MissingReason, bool Canceled);
}
