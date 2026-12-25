using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary><c>/profile</c>: switching the session to another model profile.</summary>
public partial class Repl
{
    /// <summary>
    ///     <c>/profile &lt;name&gt;</c>: builds the new profile, prefix and provider into a <see cref="ProfileSwitch" /> (a
    ///     <c>sub</c> profile is refused with one error line), persists the <c>profile</c> (and, if the prefix changed,
    ///     <c>prefix</c>) event in one append when the session file exists, and only then commits and disposes the replaced
    ///     provider. Any failure keeps the current profile. A committed switch re-arms the context warning when it puts the
    ///     fill below <c>context.warnPercent</c>.
    /// </summary>
    private void SwitchProfile(string profileName)
    {
        // The settings name (or the typed text when none matches) names the profile in success and failure.
        var canonicalName = CanonicalProfileName(profileName);
        if (PrepareProfileSwitch(canonicalName) is not { } next || !TryRecordProfileSwitch(canonicalName, next, out var recordedPrefix))
        {
            return;
        }

        CurrentProfileName = canonicalName;
        ToolInvoker.SetLoopLimit(next.Profile.LoopLimit, canonicalName);
        _prefixParts = next.Parts;
        _currentPrefix = next.Prefix;
        _recordedPrefix = recordedPrefix;
        ReplaceClient(next.Profile, next.Client);

        // A switch can drop the fill below context.warnPercent without a turn (through the new window or, for an
        // estimated fill, the new prompt), so evaluate the committed profile's fill as the meter does and re-arm then. A
        // switch only re-arms: it never disarms and prints nothing, and a window-less profile (no percent) leaves the
        // latch as it is.
        RearmContextWarningBelowThreshold();
        RefreshStatusView();

        _terminal.WriteLine($"Switched to profile '{DisplayText.Safe(canonicalName)}' for the next turn.");
        ShowEffortFallback();
    }

    private void ShowEffortFallback()
    {
        if (_settings.Effort is { } preferred && CurrentProfile.MatchEffort(preferred) is null)
        {
            _terminal.WriteLine(DisplayText.Safe($"Effort '{preferred}' is unavailable here; using {CurrentProfile.EffectiveEffort ?? "the provider default"}."));
        }
    }

    /// <summary>Both switches keep the session, history, tool invoker and call ids.</summary>
    private void ReplaceClient(Profile profile, ClientPipeline client)
    {
        var previousProvider = _provider;
        CurrentProfile = profile;
        Session.CurrentProfile = profile;
        Client = client.Pipeline;
        _provider = client.Provider;
        DisposeIfNotCurrent(previousProvider);
    }

    /// <summary>Change effort in place on protocol clients. An invocation-local preference needs no profile or prefix event.</summary>
    private void EffortCommand(string argument)
    {
        if (argument.Length == 0)
        {
            _terminal.WriteLine(DisplayText.Safe($"Current effort: {CurrentProfile.EffectiveEffort ?? "provider default"}"));
            _terminal.WriteLine(DisplayText.Safe($"Available efforts: {string.Join(", ", CurrentProfile.EffortOptions)}. Use /effort default to reset."));
            return;
        }

        var reset = argument.Equals("default", StringComparison.OrdinalIgnoreCase);
        var level = reset ? null : CurrentProfile.MatchEffort(argument);
        if (!reset && level is null)
        {
            _terminal.WriteError(CurrentProfile.UnsupportedEffort(argument));
            return;
        }

        var profile = CurrentProfile with { EffectiveEffort = level };
        if (_provider is ProtocolChatClient protocol)
        {
            protocol.SelectedEffort = profile.EffectiveEffort;
            CurrentProfile = profile;
            Session.CurrentProfile = profile;
        }
        else if (profile.EffectiveEffort != CurrentProfile.EffectiveEffort)
        {
            ClientPipeline client;
            try
            {
                client = CreateClient(profile, SessionCallIds, ToolInvoker, RecordRootProviderCall);
            }
            catch (Exception ex)
            {
                _terminal.WriteError($"Cannot change effort: {DisplayText.Safe(ex.Message)}");
                return;
            }

            ReplaceClient(profile, client);
        }

        _settings = _settings with { Effort = level };
        var selected = profile.EffectiveEffort ?? "provider default";
        if (_provider is ProtocolChatClient { EffortOverrideExtra: { } key })
        {
            _terminal.WriteError(DisplayText.Safe($"warning: extras.{key} overrides the selected effort ({selected}) for this profile."));
            return;
        }

        _terminal.WriteLine(DisplayText.Safe($"Reasoning effort: {selected} for the next turn."));
    }

    /// <summary>
    ///     The resolved profile with its prefix and client pipeline, built without changing any field; null after a failure,
    ///     which prints the reason and the available profiles.
    /// </summary>
    private ProfileSwitch? PrepareProfileSwitch(string canonicalName)
    {
        try
        {
            if (ProfileResolver.Find(_settings, canonicalName) is { IsSub: true })
            {
                _terminal.WriteError(ProfileResolver.SubProfileRefusal(canonicalName));

                return null;
            }

            var resolved = ProfileResolver.ResolveProfile(_settings, canonicalName);

            if (SignInProblem(resolved) is { } signInProblem)
            {
                throw signInProblem;
            }

            var parts = PromptAssembler.BuildPrefixParts(_projectRoot, resolved, _userHomeOverride, Session.RepoMap, _skillCatalog.Text, prompts: _prompts, shellTool: _shellTool);
            var prefix = PromptAssembler.BuildStablePrefix(parts);
            var client = CreateClient(resolved, SessionCallIds, ToolInvoker, RecordRootProviderCall);

            return new ProfileSwitch(resolved, parts, prefix, client);
        }
        catch (Exception ex)
        {
            _terminal.WriteError($"Cannot switch to profile '{DisplayText.Safe(canonicalName)}': {DisplayText.Safe(ex.Message)}");
            ShowAvailableProfiles();

            return null;
        }
    }

    /// <summary>The <c>Available profiles:</c> line, then the name of each profile a session can run on (type <c>main</c>).</summary>
    private void ShowAvailableProfiles()
    {
        _terminal.WriteLine("Available profiles:");
        foreach (var profile in (_settings.Profiles ?? []).Where(p => !p.IsSub))
        {
            _terminal.WriteLine($"  - {DisplayText.Safe(profile.Name)}");
        }
    }

    /// <summary>
    ///     Persists a prepared switch: the <c>profile</c> event and, when the prefix changed, the <c>prefix</c> event, in one
    ///     append. Before the file exists nothing is persisted: its lazily built header captures the committed state.
    ///     <paramref name="recordedPrefix" /> is the prefix the file records then. False after a failed append, which
    ///     disposes the new provider and prints one line.
    /// </summary>
    private bool TryRecordProfileSwitch(string canonicalName, ProfileSwitch next, out PrefixHashes? recordedPrefix)
    {
        recordedPrefix = _recordedPrefix;
        if (!_store.IsCreated)
        {
            return true;
        }

        var hashes = PrefixHashes.Compute(Tools, next.Parts);
        var prefixEvent = _recordedPrefix == null || _recordedPrefix.ChangedParts(hashes).Count > 0 ? hashes : null;
        try
        {
            _store.AppendTransitionEvents(canonicalName, prefixEvent);
        }
        catch (Exception ex)
        {
            DisposeIfNotCurrent(next.Client.Provider);
            _terminal.WriteError($"cannot record profile switch in {_store.FilePath}: {ex.Message}");

            return false;
        }

        recordedPrefix = prefixEvent ?? _recordedPrefix;

        return true;
    }

    /// <summary>
    ///     Re-arms a disarmed context warning when the current fill, evaluated as the meter does, is below
    ///     <c>context.warnPercent</c>. It never disarms and prints nothing; a fill without a percent (no window) leaves the
    ///     latch as it is. Only a disarmed latch needs the measurement.
    /// </summary>
    private void RearmContextWarningBelowThreshold()
    {
        if (!_contextWarning.IsArmed && CurrentContextFill().Percent is long percent && percent < WarnPercent)
        {
            _contextWarning.Rearm();
        }
    }

    /// <summary>What <see cref="PrepareProfileSwitch" /> builds for <c>/profile</c>, before any field holds it.</summary>
    private sealed record ProfileSwitch(Profile Profile, PrefixParts Parts, ChatMessage Prefix, ClientPipeline Client);
}
