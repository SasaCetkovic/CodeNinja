using System.Text.Json;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary><c>/resume</c> and <c>--resume</c>: resuming a session from its file.</summary>
public partial class Repl
{
    /// <summary>
    ///     Resumes a saved session of this project: the latest one when <paramref name="id" /> is null
    ///     (excluding the currently open session). Restores its history with reasoning, strips the reasoning the target
    ///     origin cannot replay, rebuilds the prefix, reports changed prefix parts and runs the SessionStart hooks. Its chat
    ///     is loaded from its file (messages, next id and <c>main</c>'s cursor); the earlier session's children are not
    ///     brought back. On failure an error is written to stderr and the current session is kept.
    /// </summary>
    /// <param name="id">The unique identifier of the session to resume, or null for the latest session.</param>
    /// <param name="profileOverride">An explicit profile name (<c>--profile</c>); otherwise the recorded profile is used.</param>
    /// <param name="modeOverride">
    ///     An explicit mode (<c>--mode</c>); otherwise the latest recorded mode is restored
    ///     (the current mode is kept when none is recorded).
    /// </param>
    /// <param name="additionalDirectories">
    ///     Additional directories passed with <c>--resume --add-dir</c>, merged onto the resumed session's saved directories.
    /// </param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task<bool> ResumeAsync(
        string? id,
        string? profileOverride,
        AgentMode? modeOverride = null,
        IReadOnlyList<string>? additionalDirectories = null,
        CancellationToken cancellationToken = default)
    {
        using var logScope = _logger.BeginScope(_logContext);
        var path = id == null ? FindLatestSessionPath() : FindSessionPath(id);
        if (path == null || OpenSession(path) is not { } opened)
        {
            return false;
        }

        var request = new ResumeRequest(path, opened, profileOverride, modeOverride, additionalDirectories);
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
        _terminal.WriteLine($"Resumed session {DisplayText.Safe(session.SessionId)} ({session.Transcript.Count} messages, profile '{DisplayText.Safe(resumed.ProfileName)}', mode '{Mode.ToWire()}').");
        ShowRestoredGoal();
        ShowRestoredDirs();

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("resume", cancellationToken);

        return true;
    }

    /// <summary>The latest session file of this project except the open one; null after printing why there is none.</summary>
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

    /// <summary>The file of the session <paramref name="id" /> names; null after printing that there is none.</summary>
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

    /// <summary>Opens the session file at <paramref name="path" />; null after printing why it cannot be.</summary>
    private OpenedSession? OpenSession(string path)
    {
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

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot open session {path}: {ex.Message}");

            return null;
        }
    }

    /// <summary>
    ///     Prepares the opened session into locals, so nothing about the current session changes until its events are
    ///     persisted, then commits and switches over to it. Null after a failure, which prints its reason; the opened store
    ///     is released and the current session kept.
    /// </summary>
    private async Task<ResumedSession?> AdoptResumedSessionAsync(ResumeRequest request, CancellationToken cancellationToken)
    {
        var store = request.Opened.Store;
        var loaded = request.Opened.Session;
        IChatClient? newProvider = null;
        var committed = false;
        try
        {
            if (ResolveResumeProfile(loaded.ProfileName, request.ProfileOverride) is not { } target)
            {
                return null;
            }

            // Skill discovery, agent discovery and reference warnings are buffered until the commit point, so a failed
            // resume emits none and a successful one logs them to the resumed session in that order: skills, then
            // agents, then references.
            var deferred = await BuildDeferredPartsAsync(target.Profile, Tools, _terminal.WriteError, cancellationToken);
            var changed = loaded.Prefix.ChangedParts(deferred.Hashes);

            // Stripping applies to the in-memory history only; the file keeps the originals.
            var units = StripReasoning(loaded.Units, target.Profile);

            // The resumed session's call ids are unique against everything it already contains.
            var callIds = SeedCallIds(loaded.Units);

            var session = new Session.Session(_projectRoot, target.Profile, loaded.Header.SessionId, store, deferred.Snapshot);
            session.Restore(units);

            var bound = BindSession(session, target.Profile, target.Name, callIds);
            newProvider = bound.Provider;

            // The commit point: profile and prefix events reach the file together or not at all.
            cancellationToken.ThrowIfCancellationRequested();
            store.AppendTransitionEvents(
                string.Equals(target.Name, loaded.ProfileName, StringComparison.Ordinal) ? null : target.Name,
                changed.Count > 0 ? deferred.Hashes : null);

            // Switch over: end the old chat's wake runs, bind the resumed session (its chat loaded), then release what it replaced.
            await StopChatWakeRunsAsync();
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

    /// <summary>
    ///     The profile a resume switches to: <paramref name="profileOverride" />, else the recorded one, by its settings name.
    ///     Null after printing why it cannot be used: it is not configured, has type <c>sub</c>, cannot be resolved or lacks
    ///     its sign-in.
    /// </summary>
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

        if (SignInProblem(profile) is { } signInProblem)
        {
            _terminal.WriteError($"Cannot use profile '{DisplayText.Safe(chosenName)}': {DisplayText.Safe(signInProblem.Message)}");
            return null;
        }

        return new ResumeTarget(chosenName, profile);
    }

    /// <summary><paramref name="units" /> with the reasoning stripped that <paramref name="profile" />'s origin cannot replay.</summary>
    private static List<ExchangeUnit> StripReasoning(IEnumerable<ExchangeUnit> units, Profile profile)
    {
        var targetOrigin = ProtocolClientSupport.OriginFor(profile);

        return units.Select(u => u is AssistantExchangeUnit a
                ? new AssistantExchangeUnit(ReasoningStripper.Strip(a.AssistantMessage, targetOrigin), a.FunctionResults)
                : u)
            .ToList();
    }

    /// <summary>
    ///     A committed resume's own fields: the profile, the catalogs, tools and prefix built for it, the recorded mode
    ///     (unless overridden) and goal, then the deferred warnings. Discovery and reference warnings belong to the adopted
    ///     catalogs and the resumed session's log only; skill warnings replay before agent warnings, matching discovery
    ///     order.
    /// </summary>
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

        // The goal and additional directories are the resumed session's own (with any --resume --add-dir merged).
        RestoreGoal(request.Opened.Session.Goal);
        RestoreAdditionalDirectories(request.Opened.Session, request.AdditionalDirectories);
        Mode = request.ModeOverride ?? recordedMode ?? Mode;
        LogDeferredWarnings(deferred);
    }

    /// <summary>A resume's session file, the session opened from it, and the explicit profile, mode and additional directories.</summary>
    private sealed record ResumeRequest(
        string Path,
        OpenedSession Opened,
        string? ProfileOverride,
        AgentMode? ModeOverride,
        IReadOnlyList<string>? AdditionalDirectories);

    /// <summary>The profile a resume switches to: its settings key and the resolved profile.</summary>
    private sealed record ResumeTarget(string Name, Profile Profile);

    /// <summary>A committed resume: the resumed session, its profile's settings key and the prefix parts that changed.</summary>
    private sealed record ResumedSession(Session.Session Session, string ProfileName, IReadOnlyList<string> ChangedParts);
}
