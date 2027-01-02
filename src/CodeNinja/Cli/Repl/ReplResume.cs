using System.Text.Json;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const int _ResumedPromptMaxColumns = 200;
    private const string _ContextOpen = "<cn-context kind=\"";
    private const string _ContextClose = "</cn-context>";

    // Unlike /resume, interactive --resume runs before the logo and banner are ready.
    private bool _interactiveStarted;
    private (string Status, ResumedExchange? Exchange)? _pendingResume;

    public async Task<bool> ResumeAsync(
        string? id,
        string? profileOverride,
        AgentMode? modeOverride = null,
        IReadOnlyList<string>? additionalDirectories = null,
        CancellationToken cancellationToken = default,
        bool interactive = true,
        string? movedFrom = null)
    {
        using var logScope = _logger.BeginScope(_logContext);
        using var moved = movedFrom != null ? StageMovedSession(id, movedFrom, cancellationToken) : null;
        var opened = movedFrom != null ? moved?.Copy.Opened : OpenLocalSession(id);
        if (opened == null)
        {
            return false;
        }

        var request = new ResumeRequest(opened.Store.FilePath, opened, profileOverride, modeOverride, additionalDirectories, moved?.Copy);
        return await ResumeOpenedAsync(request, interactive, cancellationToken);
    }

    private async Task<bool> ResumeOpenedAsync(ResumeRequest request, bool interactive, CancellationToken cancellationToken)
    {
        if (await AdoptResumedSessionAsync(request, cancellationToken) is not { } resumed)
        {
            return false;
        }

        var changed = resumed.ChangedParts;
        if (changed.Count > 0)
        {
            _terminal.WriteError($"prefix changed: {string.Join(", ", changed)} (first request won't hit the cache)");
            _logger.CacheMiss("prefix changed", JsonSerializer.SerializeToNode(changed, CommonJsonContext.Default.IReadOnlyListString));
        }

        var session = resumed.Session;
        await ReplaceChatPaneAsync(cancellationToken);
        var status = $"Resumed session {DisplayText.Safe(session.SessionId)} ({session.Transcript.Count} messages, profile '{DisplayText.Safe(resumed.ProfileName)}', mode '{Mode.ToWire()}').";
        if (request.MovedCopy != null)
        {
            status += " Copied from the old workspace; the original is unchanged.";
            if (!interactive)
            {
                var hint = ResumeHint.Command(session.SessionId, _settings.Restricted);
                var reminder = _settings.Restricted ? "" : " (repeat --trust-project for one-time trust)";
                _terminal.WriteError($"Copied conversation. Resume here with {hint}{reminder}.");
            }
        }

        if (!interactive)
        {
            ShowResumedStatus(status);
        }
        else
        {
            if (ConversationTurns.HasUncollectedAgents(session.Transcript))
            {
                status += " An earlier delegation was interrupted before its results were collected. Agents were not restarted.";
            }
            _terminal.SetHistory(ExtractPromptHistory(session.Transcript));
            var lastExchange = ExtractLastExchange(session.Transcript);
            if (_interactiveStarted)
            {
                ShowResumedStatus(status);
                ShowEffortFallback();
                ShowResumedOutput(lastExchange, leadingBlankLine: true);
            }
            else
            {
                _pendingResume = (status, lastExchange);
            }
        }

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("resume", cancellationToken);

        return true;
    }

    private void ShowResumedStatus(string status)
    {
        _terminal.WriteLine(status);
        ShowRestoredGoal();
        ShowRestoredDirs();
    }

    private void ShowInteractiveBanner()
    {
        _interactiveStarted = true;
        var pending = _pendingResume;
        _pendingResume = null;

        ShowLogo();
        if (pending is { } resumed)
        {
            ShowResumedOutput(resumed.Exchange, leadingBlankLine: false);
        }
        else
        {
            ShowUnreviewedHandoffs();
        }

        var banner = $"CodeNinja v{BuildInfo.Version} interactive session started ({DisplayText.Safe(CurrentProfile.Name ?? string.Empty)}). Type /help for commands, Ctrl+D or /exit to quit.";
        _terminal.WriteLine(_terminal.UseColor ? TerminalStyle.GrayText(banner) : banner);
        ShowSecurityStatus();
        if (pending is { } details)
        {
            ShowResumedStatus(details.Status);
            ShowUnreviewedHandoffs();
        }

        _terminal.WriteLine();
    }

    private void ShowResumedOutput(ResumedExchange? exchange, bool leadingBlankLine)
    {
        if (exchange is null)
        {
            return;
        }

        if (leadingBlankLine)
        {
            _terminal.WriteLine();
        }

        if (exchange.Prompt is { } prompt)
        {
            var formatted = FormatResumedPrompt(prompt);
            _terminal.WriteLine(_terminal.UseColor
                ? TerminalStyle.StyleSubmittedCommand("> ", formatted)
                : $"> {formatted}");
        }
        else
        {
            const string label = "Last output:";
            _terminal.WriteLine(_terminal.UseColor ? TerminalStyle.GrayText(label) : label);
        }

        foreach (var line in exchange.Output.ReplaceLineEndings("\n").Split('\n'))
        {
            // Keep indentation intact, but do not replay terminal controls from model output.
            _terminal.WriteLine(string.Join('\t', line.Split('\t').Select(DisplayText.Safe)));
        }

        _terminal.WriteLine();
    }

    // Capture the hint before disposal so the CLI can display it after releasing the session and worktree locks.
    internal string? ExitHint { get; private set; }

    private string? FormatExitHint()
    {
        if (!_store.IsCreated)
        {
            return null;
        }

        var id = DisplayText.Safe(Session.SessionId);
        var resume = ResumeHint.Command(id, _settings.Restricted, _worktreeName);
        var line = $"Session {id}. Resume with: {resume}";
        return _terminal.UseColor ? TerminalStyle.GrayText(line) : line;
    }

    internal static IReadOnlyList<string> ExtractPromptHistory(IReadOnlyList<ChatMessage> transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var history = new List<string>();
        foreach (var message in transcript)
        {
            if (message.Role == ChatRole.User && ExtractUserPrompt(message) is { } prompt)
            {
                Add(prompt);
            }

            if (message.Role == ChatRole.User || message.Role == ChatRole.Tool)
            {
                foreach (var steer in PromptProvenance.GetSteers(message))
                {
                    Add(steer);
                }
            }
        }

        return history;

        void Add(string input)
        {
            if (history.Count == 0 || history[^1] != input)
            {
                history.Add(input);
            }
        }
    }

    internal static ResumedExchange? ExtractLastExchange(IReadOnlyList<ChatMessage> transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var assistantIndex = -1;
        string? output = null;
        for (var i = transcript.Count - 1; i >= 0; i--)
        {
            if (transcript[i].Role != ChatRole.Assistant)
            {
                continue;
            }

            var text = transcript[i].Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                assistantIndex = i;
                output = text.TrimEnd('\r', '\n');
                break;
            }
        }

        if (assistantIndex < 0 || output is null)
        {
            return null;
        }

        string? prompt = null;
        for (var i = assistantIndex - 1; i >= 0; i--)
        {
            var message = transcript[i];
            if ((message.Role == ChatRole.User || message.Role == ChatRole.Tool) &&
                PromptProvenance.GetSteers(message).LastOrDefault() is { } steer)
            {
                prompt = steer;
                break;
            }

            if (message.Role == ChatRole.User)
            {
                // A collection request belongs to the prompt (or steering) that led to the delegation.
                if (message.AdditionalProperties?.ContainsKey(PromptProvenance.SettledAgents) == true) continue;
                prompt = ExtractUserPrompt(message);
                break;
            }
        }

        return new ResumedExchange(prompt, output);
    }

    private static string? ExtractUserPrompt(ChatMessage message)
    {
        if (PromptProvenance.TryGetEditorInput(message, out var input))
        {
            return string.IsNullOrWhiteSpace(input) ? null : input.ReplaceLineEndings("\n");
        }

        // Older files only contain the text sent to the model, including injected context.
        var text = message.Text.ReplaceLineEndings("\n").AsSpan();
        var hasGoalBlock = false;
        var hasPlanBlock = false;
        while (text.StartsWith(_ContextOpen, StringComparison.Ordinal))
        {
            var headerEnd = text.IndexOf('>');
            if (headerEnd <= _ContextOpen.Length || text[headerEnd - 1] != '"')
            {
                break;
            }

            var kind = text[_ContextOpen.Length..(headerEnd - 1)];
            if (kind is not ("mode" or "dirs" or "plan" or "goal" or "chat" or "handoff" or "hook" or "skill-hint" or _ReviewWorkflowKind))
            {
                break;
            }

            var close = text[(headerEnd + 1)..].IndexOf(_ContextClose, StringComparison.Ordinal);
            if (close < 0)
            {
                break;
            }

            var after = text[(headerEnd + 1 + close + _ContextClose.Length)..];
            if (after.Length == 0 || after[0] != '\n' || after.Trim().IsEmpty)
            {
                break;
            }

            hasGoalBlock |= kind.SequenceEqual("goal");
            hasPlanBlock |= kind.SequenceEqual("plan");
            text = after[1..];
        }

        text = text.Trim();
        if (text.IsEmpty || text.SequenceEqual(Handoff.NotesPrompt) || text.SequenceEqual(Handoff.ContinuePrompt)
                         || text.SequenceEqual(WakePrompt) || text.SequenceEqual("Stop hook continuation")
                         || (hasPlanBlock && text.SequenceEqual(_DefaultPlanPrompt))
                         || (hasGoalBlock && (text.SequenceEqual("The goal is not met yet.")
                                              || text.StartsWith("The goal is not met yet: ", StringComparison.Ordinal))))
        {
            return null;
        }

        return text.ToString();
    }

    private string FormatResumedPrompt(string prompt)
    {
        var singleLine = prompt.ReplaceLineEndings("\n").Replace('\n', '↵');
        var columns = Math.Clamp(_terminal.Width - 2, 1, _ResumedPromptMaxColumns);

        return ToolActivityRenderer.Fit(singleLine, columns);
    }

    private string? FindLatestSessionPath()
    {
        string? latest;
        try
        {
            latest = SessionStore.FindLatest(_sessionFolder, Session.SessionId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot list sessions in {_sessionFolder}: {ex.Message}");
            return null;
        }

        if (latest == null)
        {
            _terminal.WriteError("no session to resume");
        }

        return latest;
    }

    private string? FindSessionPath(string id)
    {
        if (Guid.TryParse(id, out var parsedId))
        {
            var path = SessionStore.PathFor(_sessionFolder, parsedId.ToString());
            if (File.Exists(path))
            {
                return path;
            }
        }

        _terminal.WriteError($"session not found: {DisplayText.Safe(id)}");

        return null;
    }

    private OpenedSession? OpenLocalSession(string? sessionId)
    {
        var path = sessionId == null ? FindLatestSessionPath() : FindSessionPath(sessionId);
        if (path == null) return null;

        try
        {
            return SessionStore.Open(path);
        }
        catch (SessionInUseException)
        {
            _terminal.WriteError($"session in use: {path}");

            return null;
        }
        catch (SessionCorruptException ex)
        {
            _terminal.WriteError(ex.Message);
            if (Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var id))
            {
                var flag = _settings.Restricted ? " --restricted" : "";
                _terminal.WriteError($"Preview recovery from the same project: codeninja session recover {id}{flag}");
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot open session {path}: {ex.Message}");

            return null;
        }
    }

    // Stage the new session in locals so a failed resume leaves the current session usable.
    private async Task<ResumedSession?> AdoptResumedSessionAsync(ResumeRequest request, CancellationToken cancellationToken)
    {
        var store = request.Opened.Store;
        var loaded = request.Opened.Session;
        IChatClient? newProvider = null;
        var committed = false;
        try
        {
            // Previously announced directory instructions may already be in the transcript. Do not
            // replay those messages or restore write access when a directory's grant is missing.
            if (loaded.DirectoryHistory?.FirstOrDefault(d => !_additionalDirectoryTrusted(d)) is { } untrusted)
            {
                _terminal.WriteError($"Cannot resume: saved additional directory requires separate trust: {DisplayText.OneLine(untrusted)}");
                return null;
            }

            var mode = request.ModeOverride ?? (AgentModes.TryParse(loaded.Mode, out var savedMode) ? savedMode : Mode);
            if (_harness.ModeError(mode) is { } problem)
            {
                _terminal.WriteError("Cannot resume: " + problem);
                return null;
            }

            if (ResolveResumeProfile(loaded.ProfileName, request.ProfileOverride) is not { } target)
            {
                return null;
            }

            // Discovery and reference warnings belong only in the resumed session's log.
            var deferred = await BuildDeferredPartsAsync(target.Profile, Tools, _terminal.WriteError, cancellationToken);
            var changed = loaded.Prefix.ChangedParts(deferred.Hashes);

            // The new provider may reject the original reasoning, but a later resume may need it on disk.
            var units = StripReasoning(loaded.Units, target.Profile);

            // New calls must not reuse ids already in the transcript.
            var callIds = SeedCallIds(loaded.Units);

            var session = new Session.Session(_projectRoot, target.Profile, loaded.Header.SessionId, store, deferred.Snapshot);
            session.Restore(units);

            var bound = BindSession(session, target.Profile, target.Name, callIds);
            newProvider = bound.Provider;

            // Profile and prefix changes must reach the file together or not at all.
            cancellationToken.ThrowIfCancellationRequested();
            store.AppendTransitionEvents(
                string.Equals(target.Name, loaded.ProfileName, StringComparison.Ordinal) ? null : target.Name,
                changed.Count > 0 ? deferred.Hashes : null);

            await StopChatWakeRunsAsync();
            request.MovedCopy?.Publish(cancellationToken);
            SwitchSession(
                store,
                session,
                callIds,
                deferred.Hashes,
                bound,
                ref committed,
                () => AdoptResumedState(session, target, deferred, request));

            return new ResumedSession(session, target.Name, changed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!committed)
        {
            _terminal.WriteError($"cannot resume session {request.Path}: {DisplayText.Safe(ex.Message)}");

            return null;
        }
        finally
        {
            if (!committed)
            {
                DisposeIfNotCurrent(newProvider);
                store.Dispose();
            }
        }
    }

    private ResumeTarget? ResolveResumeProfile(string recordedName, string? profileOverride)
    {
        var requestedName = profileOverride ?? recordedName;
        if (ProfileResolver.Find(_settings, requestedName) is not { } configured)
        {
            _terminal.WriteError($"profile '{DisplayText.Safe(requestedName)}' not found; available profiles: {string.Join(", ", (_settings.Profiles ?? []).Where(p => !p.IsSub).Select(p => DisplayText.Safe(p.Name)))}");
            return null;
        }

        var chosenName = configured.Name;
        if (configured.IsSub)
        {
            _terminal.WriteError(ProfileResolver.SubProfileRefusal(chosenName));
            return null;
        }

        Profile profile;
        try
        {
            profile = ProfileResolver.ResolveProfile(_settings, chosenName);
        }
        catch (Exception ex)
        {
            _terminal.WriteError($"Cannot use profile '{DisplayText.Safe(chosenName)}': {ex.Message}");
            return null;
        }

        // --resume validates before the REPL starts, even without a prompt. A live /resume falls back like /profile.
        if (!_interactiveStarted && _settings.Effort is { } level && profile.MatchEffort(level) is null)
        {
            _terminal.WriteError(profile.UnsupportedEffort(level));
            return null;
        }

        if (_systemPromptOverride is not null && ProtocolClientSupport.SystemPromptConflict(profile) is { } conflict)
        {
            _terminal.WriteError(conflict);
            return null;
        }

        if (SignInProblem(profile) is { } signInProblem)
        {
            _terminal.WriteError($"Cannot use profile '{DisplayText.Safe(chosenName)}': {DisplayText.Safe(signInProblem.Message)}");
            return null;
        }

        return new ResumeTarget(chosenName, profile);
    }

    private static List<ExchangeUnit> StripReasoning(IEnumerable<ExchangeUnit> units, Profile profile)
    {
        var targetOrigin = ProtocolClientSupport.OriginFor(profile);

        return units.Select(u => u is AssistantExchangeUnit a
                ? new AssistantExchangeUnit(ReasoningStripper.Strip(a.AssistantMessage, targetOrigin), a.FunctionResults)
                : u)
            .ToList();
    }

    private void AdoptResumedState(Session.Session session, ResumeTarget target, DeferredParts deferred, ResumeRequest request)
    {
        // A parent may have gained children while inactive, including on an earlier adoption by this REPL.
        lock (_childAllocationLock)
        {
            _childNumbersToRefresh.Add(session.SessionId);
        }

        AgentMode? recordedMode = AgentModes.TryParse(request.Opened.Session.Mode, out var parsedMode) ? parsedMode : null;
        CurrentProfile = target.Profile;
        CurrentProfileName = target.Name;
        _skillCatalog = deferred.Skills;
        _agentCatalog = deferred.Agents;
        Tools = deferred.Tools;
        _prefixParts = deferred.Parts;
        _currentPrefix = deferred.Prefix;
        _announcedMode = recordedMode;

        // A handoff not yet sent belongs to the session it started, not to the resumed one, and so does its chat note.
        _pendingHandoffContext = null;
        _pendingChatJoin = 0;

        RestoreGoal(request.Opened.Session.Goal);
        RestoreAdditionalDirectories(request.Opened.Session, request.AdditionalDirectories);
        Mode = request.ModeOverride ?? recordedMode ?? Mode;
        if (request.Opened.Session.PendingCopy)
        {
            ResetCopyAnnouncements(request.Opened.Session);
        }

        LogDeferredWarnings(deferred);
    }

    private void ResetCopyAnnouncements(LoadedSession loaded)
    {
        _announcedMode = null;
        _resetCopiedDirs = loaded.DirectoryHistory is { Count: > 0 };
    }

    private sealed record ResumeRequest(
        string Path,
        OpenedSession Opened,
        string? ProfileOverride,
        AgentMode? ModeOverride,
        IReadOnlyList<string>? AdditionalDirectories,
        StagedCopy? MovedCopy = null);

    private sealed record ResumeTarget(string Name, Profile Profile);

    private sealed record ResumedSession(Session.Session Session, string ProfileName, IReadOnlyList<string> ChangedParts);

    internal sealed record ResumedExchange(string? Prompt, string Output);
}
