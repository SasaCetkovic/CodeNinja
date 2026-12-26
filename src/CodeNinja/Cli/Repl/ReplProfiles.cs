using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    // A chat fork can still be using the provider while the prompt accepts commands.
    private async Task<bool> ChangeProviderAsync(Action change, CancellationToken cancellationToken)
    {
        await _questionForks.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            change();
        }
        finally
        {
            _questionForks.Release();
        }

        return false;
    }

    private void SwitchProfile(string profileName)
    {
        // Keep the current provider usable if preparing or recording the switch fails.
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

        // A new window or prompt can drop the fill below the warning threshold without a turn.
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

    private void ReplaceClient(Profile profile, ClientPipeline client)
    {
        var previousProvider = _provider;
        CurrentProfile = profile;
        Session.CurrentProfile = profile;
        Client = client.Pipeline;
        _provider = client.Provider;
        DisposeIfNotCurrent(previousProvider);
    }

    private Task<bool> EffortCommandAsync(string argument, CancellationToken cancellationToken)
    {
        if (argument.Length == 0)
        {
            _terminal.WriteLine(DisplayText.Safe($"Current effort: {CurrentProfile.EffectiveEffort ?? "provider default"}"));
            _terminal.WriteLine(DisplayText.Safe($"Available efforts: {string.Join(", ", CurrentProfile.EffortOptions)}. Use /effort default to reset."));
            return _continue;
        }

        var reset = argument.Equals("default", StringComparison.OrdinalIgnoreCase);
        var level = reset ? null : CurrentProfile.MatchEffort(argument);
        if (!reset && level is null)
        {
            _terminal.WriteError(CurrentProfile.UnsupportedEffort(argument));
            return _continue;
        }

        return ChangeProviderAsync(() => ChangeEffort(level), cancellationToken);
    }

    // Effort applies only to this invocation, so it needs no profile or prefix event.
    private void ChangeEffort(string? level)
    {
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

    private void ShowAvailableProfiles()
    {
        _terminal.WriteLine("Available profiles:");
        foreach (var profile in (_settings.Profiles ?? []).Where(p => !p.IsSub))
        {
            _terminal.WriteLine($"  - {DisplayText.Safe(profile.Name)}");
        }
    }

    private bool TryRecordProfileSwitch(string canonicalName, ProfileSwitch next, out PrefixHashes? recordedPrefix)
    {
        recordedPrefix = _recordedPrefix;
        // A new session file will already have the committed profile and prefix in its header.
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

    private void RearmContextWarningBelowThreshold()
    {
        if (!_contextWarning.IsArmed && CurrentContextFill().Percent is long percent && percent < WarnPercent)
        {
            _contextWarning.Rearm();
        }
    }

    private sealed record ProfileSwitch(Profile Profile, PrefixParts Parts, ChatMessage Prefix, ClientPipeline Client);
}
