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
/// </summary>
public partial class Repl
{
    public const string HandoffOffer = "Start a fresh session from it? [Y/e/n]";

    private async Task HandoffAsync(CancellationToken cancellationToken)
    {
        var transcript = _session.Transcript;
        if (transcript.Count == 0)
        {
            _terminal.WriteLine("Nothing to hand off: this session has no messages yet.");
            return;
        }

        // The facts describe the session before the notes request joins it.
        var facts = Handoff.ExtractFacts(transcript, _projectRoot,
            _settings.Handoff?.TestCommands ?? HandoffSettings.DefaultTestCommands, ReadSpill);
        string? filesChanged = await FilesChangedFactAsync(cancellationToken).ConfigureAwait(false);
        if (filesChanged == null)
        {
            return;
        }

        var notes = await RequestHandoffNotesAsync(cancellationToken).ConfigureAwait(false);
        if (notes.Cancelled)
        {
            return;
        }

        DateTime created = DateTime.UtcNow;
        string content = Handoff.Render(_session.SessionId, created, facts, filesChanged, notes.Text, notes.MissingReason);
        string folder = Path.Combine(_projectRoot, Handoff.Folder);
        string path;
        try
        {
            path = Handoff.WriteNew(folder, created, Handoff.Slug(facts.OriginalTask), content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _terminal.WriteError(DisplayText.Safe($"cannot write handoff in {folder}: {ex.Message}"));
            return;
        }

        string relative = Path.GetRelativePath(_projectRoot, path).Replace(Path.DirectorySeparatorChar, '/');
        _terminal.WriteLine($"Handoff written to {DisplayText.Safe(relative)}");

        string? fileText = OfferFreshSession(path, relative);
        if (fileText != null)
        {
            await StartFreshSessionAsync(relative, fileText, cancellationToken).ConfigureAwait(false);
        }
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
    /// repaired. The request and its answer are committed like a turn. A failure gives the missing-notes reason; a
    /// Ctrl+C cancels the handoff.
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
            return new HandoffNotes(null, result.Error?.Message ?? "the request failed", Cancelled: false);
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
    private async Task StartFreshSessionAsync(string relative, string fileText, CancellationToken cancellationToken)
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
                _terminal.WriteError(DisplayText.Safe($"cannot create session file {store.FilePath}: {ex.Message}"));
                return;
            }

            try
            {
                _store.AppendHandoffEvent(previousId, sessionId, relative);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                _terminal.WriteError(DisplayText.Safe($"cannot record handoff in {_store.FilePath}: {ex.Message}"));
                return;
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
            _terminal.WriteError(DisplayText.Safe($"cannot start a fresh session: {ex.Message}"));
            return;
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

        _terminal.WriteLine($"Started session {sessionId} from {DisplayText.Safe(relative)} (profile '{DisplayText.Safe(profileName)}', " +
            $"mode '{_requestedMode.ToWire()}'). Your next prompt carries the handoff.");

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);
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
}
