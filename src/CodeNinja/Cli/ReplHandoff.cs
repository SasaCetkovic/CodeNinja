using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// <c>/handoff</c> (FR27): writes <c>.agents/handoffs/&lt;timestamp&gt;-&lt;slug&gt;.md</c> with the harness's facts and the
/// model's notes, then offers to continue in a fresh session that carries the file in its first user message. History
/// is never summarized or replaced: the current session stays as it was, plus the notes request and its answer.
/// A one-shot run hands off the same way by itself, with <c>reviewed: false</c> and no offer (FR28), and
/// <c>/handoff review &lt;file&gt;</c> marks such a file reviewed after the user has read it in the editor.
/// </summary>
public partial class Repl
{
    public const string HandoffOffer = "Start a fresh session from it? [Y/e/n]";

    public const string HandoffUsage = "Usage: /handoff, or /handoff review <file>";

    private async Task HandoffAsync(CancellationToken cancellationToken)
    {
        if (_session.Transcript.Count == 0)
        {
            _terminal.WriteLine("Nothing to hand off: this session has no messages yet.");
            return;
        }

        var written = await WriteHandoffAsync(reviewed: true, skipNotes: false, cancellationToken).ConfigureAwait(false);
        if (written.Path is not { } path || written.Relative is not { } relative)
        {
            return;
        }

        _terminal.WriteLine($"Handoff written to {DisplayText.Safe(relative)}");

        string? fileText = OfferFreshSession(path, relative);
        if (fileText != null)
        {
            await StartFreshSessionAsync(relative, fileText,
                sessionId => _terminal.WriteLine($"Started session {sessionId} from {DisplayText.Safe(relative)} " +
                    $"(profile '{DisplayText.Safe(_profileName)}', mode '{_requestedMode.ToWire()}'). Your next prompt carries the handoff."),
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What <see cref="WriteHandoffAsync"/> did: the file's path, project-relative path and text once written; otherwise
    /// the reason it printed, or <see cref="Cancelled"/> after a Ctrl+C.
    /// </summary>
    private sealed record HandoffWritten(string? Path, string? Relative, string? Content, string? Failure, bool Cancelled)
    {
        public static readonly HandoffWritten WasCancelled = new(null, null, null, null, Cancelled: true);
    }

    /// <summary>
    /// The handoff writer <c>/handoff</c> and the automatic handoff share: the facts, the files changed, the model's
    /// notes (or, with <paramref name="skipNotes"/>, <see cref="Handoff.NotesTooFull"/> without a request), then a new
    /// file under <see cref="Handoff.Folder"/>. A Ctrl+C cancels it before anything is written.
    /// </summary>
    /// <param name="reviewed">The front matter's <c>reviewed</c> value: false for an automatic handoff.</param>
    private async Task<HandoffWritten> WriteHandoffAsync(bool reviewed, bool skipNotes, CancellationToken cancellationToken)
    {
        // The facts describe the session before the notes request joins it.
        var facts = Handoff.ExtractFacts(_session.Transcript, _projectRoot,
            _settings.Handoff?.TestCommands ?? HandoffSettings.DefaultTestCommands, ReadSpill);
        string? filesChanged = await FilesChangedFactAsync(cancellationToken).ConfigureAwait(false);
        if (filesChanged == null)
        {
            return HandoffWritten.WasCancelled;
        }

        var notes = skipNotes
            ? new HandoffNotes(null, Handoff.NotesTooFull, Cancelled: false)
            : await RequestHandoffNotesAsync(cancellationToken).ConfigureAwait(false);
        if (notes.Cancelled)
        {
            return HandoffWritten.WasCancelled;
        }

        DateTime created = DateTime.UtcNow;
        string content = Handoff.Render(_session.SessionId, created, facts, filesChanged, notes.Text, notes.MissingReason,
            reviewed);
        string folder = Path.Combine(_projectRoot, Handoff.Folder);
        string path;
        try
        {
            path = Handoff.WriteNew(folder, created, Handoff.Slug(facts.OriginalTask), content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            string reason = DisplayText.Safe($"cannot write handoff in {folder}: {ex.Message}");
            _terminal.WriteError(reason);
            return new HandoffWritten(null, null, null, reason, Cancelled: false);
        }

        return new HandoffWritten(path, RelativeToProject(path), content, null, Cancelled: false);
    }

    private string RelativeToProject(string path) =>
        Path.GetRelativePath(_projectRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>How an automatic handoff ended: <see cref="Continued"/> in a fresh session, or not, with the reason.</summary>
    private sealed record AutoHandoffOutcome(bool Continued, string? Failure, bool Cancelled);

    /// <summary>
    /// A one-shot run's automatic handoff (FR28): writes the file with <c>reviewed: false</c> through the shared writer,
    /// then switches to a fresh session exactly as <c>/handoff</c>'s <c>Y</c> does, with the file as written and no
    /// offer. The switch is announced on stderr in text mode, and as the <c>handoff</c> event in jsonl mode once both
    /// session files hold the link. A failure has printed its reason; a Ctrl+C leaves no fresh session.
    /// </summary>
    /// <param name="skipNotes">True when the context is too full for the notes request (see <see cref="WriteHandoffAsync"/>).</param>
    private async Task<AutoHandoffOutcome> AutoHandoffAsync(bool skipNotes, JsonLinesOutput? jsonLines,
        CancellationToken cancellationToken)
    {
        var written = await WriteHandoffAsync(reviewed: false, skipNotes, cancellationToken).ConfigureAwait(false);
        if (written.Cancelled)
        {
            return new AutoHandoffOutcome(false, null, Cancelled: true);
        }
        if (written.Relative is not { } relative || written.Content is not { } content)
        {
            return new AutoHandoffOutcome(false, written.Failure ?? "cannot write handoff", Cancelled: false);
        }

        string from = _session.SessionId;
        string? failure = await StartFreshSessionAsync(relative, content, to =>
            {
                if (jsonLines != null)
                {
                    jsonLines.Handoff(relative, from, to);
                }
                else
                {
                    _terminal.WriteError($"handoff: wrote {DisplayText.Safe(relative)}; continuing in session {to}");
                }
            }, cancellationToken).ConfigureAwait(false);
        return new AutoHandoffOutcome(failure == null, failure, Cancelled: false);
    }

    /// <summary>
    /// The files-changed fact as shown in the file: one <c>- &lt;status&gt; &lt;path&gt;</c> line per file that differs
    /// between the session's <c>/diff</c> baseline and the working tree, <c>None.</c>, or <c>Not available: …</c>.
    /// Null after a Ctrl+C, which cancels the handoff.
    /// </summary>
    private async Task<string?> FilesChangedFactAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SnapshotResult? result;
        try
        {
            using (_terminal.RegisterTurnCancellation(cts))
            {
                var check = await WorkingTreeSnapshots.CheckAsync(_projectRoot, cts.Token).ConfigureAwait(false);
                result = check.Status != SnapshotStatus.Ok ? check
                    : _store.BaselineTree is { } baseline
                        ? await WorkingTreeSnapshots.ChangedFilesAsync(_projectRoot, _sessionFolder, baseline, cts.Token)
                            .ConfigureAwait(false)
                        : null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _terminal.WriteError("Handoff cancelled.");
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
    /// A truncated <c>Bash</c> result's spill file, read only when it is inside this project's session folder; null when
    /// it is not or cannot be read.
    /// </summary>
    private string? ReadSpill(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_sessionFolder)) + Path.DirectorySeparatorChar;
            return full.StartsWith(folder, StringComparison.Ordinal) ? File.ReadAllText(full) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private sealed record HandoffNotes(string? Text, string? MissingReason, bool Cancelled);

    /// <summary>
    /// The model's notes: one request with the stable prefix, the transcript and <see cref="Handoff.NotesPrompt"/>, sent
    /// with the session's tools and <c>tool_choice: none</c> through the provider-diagnostics decorator only, so no
    /// tool runs (a call the model makes anyway is committed as <c>error: not executed</c>), no hook runs and nothing is
    /// repaired. The request and its answer are committed like a turn. A failure gives the missing-notes reason
    /// (<see cref="Handoff.NotesTooFull"/> for a too-long rejection); a Ctrl+C cancels the handoff.
    /// </summary>
    private async Task<HandoffNotes> RequestHandoffNotesAsync(CancellationToken cancellationToken)
    {
        IChatClient client = new ChatClientBuilder(new ProviderDiagnosticsChatClient(_provider, record =>
            {
                RecordRootProviderCall(record);
                _diagnostics.Write("provider", record);
            }))
            .ConfigureOptions(options => options.ToolMode = ChatToolMode.None)
            .Build();
        var turnLoop = new TurnLoop(_session, client, _terminal, _tools, toolInvoker: null);
        var result = await turnLoop.RunTurnAsync(Handoff.NotesPrompt, _currentPrefix, cancellationToken).ConfigureAwait(false);
        if (result.IsCancelled)
        {
            return new HandoffNotes(null, null, Cancelled: true);
        }
        if (!result.IsSuccess)
        {
            // Text a failed response streamed was never committed, so it gets no assistant event.
            JsonLines?.ResponseDiscarded();
            // The same transcript plus a prompt was too long: the notes cannot fit.
            return new HandoffNotes(null, ContextOverflow.IsContextTooLong(result.Error)
                ? Handoff.NotesTooFull
                : result.Error?.Message ?? "the request failed", Cancelled: false);
        }

        string text = result.AssistantMessage?.Text ?? string.Empty;
        return string.IsNullOrWhiteSpace(text)
            ? new HandoffNotes(null, "the model wrote no text", Cancelled: false)
            : new HandoffNotes(text, null, Cancelled: false);
    }

    /// <summary>
    /// Asks <see cref="HandoffOffer"/> until it gets an answer. Returns the file's text, as read once the answer is
    /// complete, for <c>Y</c>, <c>y</c>, <c>yes</c> or Enter, and for <c>e</c>/<c>edit</c> after the file was edited in
    /// <c>$VISUAL</c>, else <c>$EDITOR</c>; null, keeping the current session, for <c>n</c>, <c>no</c>, end of input, a
    /// Ctrl+C in the editor or a file that cannot be read. No editor, or one that fails, prints one line and asks again,
    /// as does any other answer.
    /// </summary>
    private string? OfferFreshSession(string path, string relative)
    {
        while (true)
        {
            _terminal.Write(HandoffOffer + " ");
            string? answer = _terminal.ReadLine();
            switch (answer?.Trim().ToLowerInvariant())
            {
                case null or "n" or "no":
                    return null;
                case "" or "y" or "yes":
                    return ReadHandoffFile(path, relative);
                case "e" or "edit":
                    string? editor = ExternalEditor.Resolve();
                    if (editor is null)
                    {
                        _terminal.WriteLine("Editing the handoff needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)");
                        continue;
                    }
                    switch (RunEditor(editor, path))
                    {
                        case EditorRun.Cancelled:
                            return null;
                        case EditorRun.Failed:
                            continue;
                    }
                    return ReadHandoffFile(path, relative);
                default:
                    continue;
            }
        }
    }

    private string? ReadHandoffFile(string path, string relative)
    {
        try
        {
            return File.ReadAllText(path, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException)
        {
            _terminal.WriteError(DisplayText.Safe($"cannot read handoff {relative}: {ex.Message}"));
            return null;
        }
    }

    /// <summary>
    /// Binds a fresh session in this REPL (AD-14): a new UUIDv7 id with the same profile, mode, tools and prefix (no
    /// rebuild), the current repository map, its own <c>/diff</c> baseline, call-id set, hook runner, tool invoker,
    /// client and diagnostics log. Its file is created at once with a <c>handoff</c> event after the header and
    /// baseline; then the current session's file gets the same event. Only after both writes does the REPL switch over
    /// and release the old store. A failure before that keeps the current session, and the new file is deleted. The
    /// handoff block rides on the fresh session's first user message, after its <c>mode</c> block, and
    /// <c>SessionStart</c> runs with source <c>startup</c>.
    /// </summary>
    /// <param name="announce">Called with the fresh session's id right after the switch, before <c>SessionStart</c>
    /// runs, to print its status line (a one-shot terminal's stdout lines are suppressed, so it picks its own output).</param>
    /// <returns>Null once switched; otherwise the reason it printed, and the current session stays.</returns>
    private async Task<string?> StartFreshSessionAsync(string relative, string fileText, Action<string> announce,
        CancellationToken cancellationToken)
    {
        string? baselineTree = await CaptureBaselineAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string previousId = _session.SessionId;
        string sessionId = Guid.CreateVersion7().ToString();
        string profileName = _profileName;
        var hashes = CurrentPrefixHashes();
        var store = SessionStore.Create(_sessionFolder, sessionId,
            () => new SessionHeader(sessionId, _projectRoot, profileName, hashes), baselineTree);
        var session = new Session.Session(_projectRoot, _currentProfile, sessionId, store, _session.RepoMap);
        var callIds = new HashSet<string>(StringComparer.Ordinal);

        IChatClient? newProvider = null;
        bool committed = false;
        bool deleteFile = false;
        try
        {
            var bound = BindSession(session, _currentProfile, profileName, callIds);
            newProvider = bound.Provider;

            // The fresh file is ours from here, unless a file of that name already existed.
            deleteFile = true;
            try
            {
                store.AppendHandoffEvent(previousId, sessionId, relative);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                deleteFile = ex is not SessionInUseException;
                return Fail($"cannot create session file {store.FilePath}: {ex.Message}");
            }

            try
            {
                _store.AppendHandoffEvent(previousId, sessionId, relative);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                return Fail($"cannot record handoff in {_store.FilePath}: {ex.Message}");
            }

            // Switch over: bind the fresh session, then release what it replaced.
            var previousStore = _store;
            var previousProvider = _provider;
            _store = store;
            _session = session;
            _sessionCallIds = callIds;
            _recordedPrefix = hashes;
            _diagnostics = bound.Diagnostics;
            _hookRunner = bound.HookRunner;
            _toolInvoker = bound.ToolInvoker;
            _currentClient = bound.Client;
            _provider = bound.Provider;
            // Its first prompt announces the mode, then carries the handoff.
            _announcedMode = null;
            _pendingHandoffContext = Handoff.ContextBlock(fileText);
            // FR26: the fresh session's fill starts unreported and its warning armed.
            _promptTokens.Reset();
            _contextWarning.Rearm();
            committed = true;

            _mcpDiagnostics.Bind(_diagnostics);
            previousStore.Dispose();
            if (!ReferenceEquals(previousProvider, _provider))
            {
                previousProvider.Dispose();
            }
        }
        catch (Exception ex) when (!committed && ex is not OperationCanceledException)
        {
            return Fail($"cannot start a fresh session: {ex.Message}");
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

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);
        return null;

        string Fail(string reason)
        {
            reason = DisplayText.Safe(reason);
            _terminal.WriteError(reason);
            return reason;
        }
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
    /// The unreviewed handoffs (FR28): one stdout line <c>Unreviewed handoff: &lt;relative path&gt; (/handoff review
    /// &lt;file name&gt;)</c> for each <c>*.md</c> file directly in <see cref="Handoff.Folder"/> whose front matter has
    /// <c>reviewed: false</c>, sorted by file name. Unreadable files are skipped. Display-only: nothing reaches the
    /// transcript.
    /// </summary>
    private void ShowUnreviewedHandoffs()
    {
        string folder = Path.Combine(_projectRoot, Handoff.Folder);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return;
        }

        foreach (string file in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(file, System.Text.Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                or System.Security.SecurityException)
            {
                continue;
            }

            if (Handoff.IsUnreviewed(text))
            {
                _terminal.WriteLine($"Unreviewed handoff: {DisplayText.Safe(RelativeToProject(file))} " +
                    $"(/handoff review {DisplayText.Safe(Path.GetFileName(file))})");
            }
        }
    }

    /// <summary>
    /// <c>/handoff review &lt;file&gt;</c> (FR28): opens a handoff file in <c>$VISUAL</c>, else <c>$EDITOR</c>, and after
    /// a saved edit sets its front matter to <c>reviewed: true</c>. <paramref name="name"/> is a file name inside
    /// <see cref="Handoff.Folder"/>, or a project-relative or absolute path to a <c>.md</c> file directly in it. Without
    /// an editor, or when the editor fails or is cancelled, the file is not marked.
    /// </summary>
    private void ReviewHandoff(string name)
    {
        if (ResolveHandoffFile(name) is not { } path)
        {
            _terminal.WriteLine($"No handoff file {DisplayText.Safe(name)} in {Handoff.Folder}.");
            return;
        }

        string? editor = ExternalEditor.Resolve();
        if (editor is null)
        {
            _terminal.WriteLine("Reviewing a handoff needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)");
            return;
        }
        if (RunEditor(editor, path) != EditorRun.Saved)
        {
            return;
        }

        string relative = RelativeToProject(path);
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
                File.WriteAllText(path, marked, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException)
        {
            _terminal.WriteError(DisplayText.Safe($"cannot write handoff {relative}: {ex.Message}"));
            return;
        }
        _terminal.WriteLine($"Marked {DisplayText.Safe(relative)} reviewed.");
    }

    /// <summary>
    /// The full path of the existing <c>.md</c> file <paramref name="name"/> names directly in
    /// <see cref="Handoff.Folder"/>: a bare file name is looked up there, any other path is taken relative to the
    /// project root (or as it is, when absolute). Null for anything else.
    /// </summary>
    private string? ResolveHandoffFile(string name)
    {
        try
        {
            string folder = Path.GetFullPath(Path.Combine(_projectRoot, Handoff.Folder));
            string full = Path.GetFullPath(Path.GetFileName(name) == name
                ? Path.Combine(folder, name)
                : Path.Combine(_projectRoot, name));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(folder), comparison)
                && full.EndsWith(".md", StringComparison.Ordinal)
                && File.Exists(full)
                    ? full
                    : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
            or System.Security.SecurityException)
        {
            return null;
        }
    }
}
