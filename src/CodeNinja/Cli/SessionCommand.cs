using System.Diagnostics.CodeAnalysis;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

internal sealed partial class SessionCommand(
    IStandardStreams streams,
    EnvironmentChecker environmentChecker,
    ITerminalFactory terminals,
    ReplFactory replFactory,
    SessionSignIn sessionSignIn,
    ILogger<SessionCommand> logger)
{
    internal string? ExitHint { get; private set; }

    private TextWriter? _profileDiagnostics;
    private TextWriter ProfileError => _profileDiagnostics ?? streams.Error;

    private bool TryGetSignIn(Profile profile, string profileName, out ChatGptSignIn? signIn)
    {
        ChatGptSignIn? used = null;
        var problem = Repl.SignInProblem(profile, () => used = sessionSignIn.Get());
        signIn = used;
        if (problem is null)
        {
            return true;
        }

        ProfileError.WriteLine($"Cannot use profile '{DisplayText.Safe(profileName)}': {DisplayText.Safe(problem.Message)}");
        return false;
    }

    // A named profile is an explicit choice. Don't silently fall back if its credentials are missing.
    private bool TryGetStartProfile(CliRequest request, Settings settings, ref string profileName, out Profile profile, out bool missingCredentials)
    {
        missingCredentials = false;
        if (request.ProfileName != null || settings.DefaultProfile != null)
        {
            // Checked before the profile resolves, so a sub profile is refused for that even when its ${VAR} is unset.
            if (ProfileResolver.Find(settings, profileName) is { IsSub: true })
            {
                ProfileError.WriteLine(ProfileResolver.SubProfileRefusal(profileName));
                profile = new Profile();
                return false;
            }

            profile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
            return true;
        }

        if (!StartProfileChooser.TryChoose(settings, p => Repl.SignInProblem(p, sessionSignIn.Get) is null, out var choice, out var error))
        {
            // With a main candidate, offline selection fails only if credentials are unavailable.
            missingCredentials = settings.Profiles?.Any(p => !p.IsSub) == true;
            ProfileError.WriteLine(error);
            profile = new Profile();
            return false;
        }

        if (choice.Note is { } message)
        {
            logger.StartupNote(message);
        }

        profileName = choice.Name;
        profile = choice.Profile;
        return true;
    }

    // Check for a prompt source before creating a worktree or starting Docker, without consuming piped input.
    internal static bool CheckOneShotPrompt(string? prompt, string? systemPrompt, bool jsonl, IStandardStreams io)
    {
        if (systemPrompt is not null && (string.IsNullOrWhiteSpace(systemPrompt) || systemPrompt.Contains('\0')))
        {
            io.Error.WriteLine("--system-prompt requires nonblank text without NUL characters.");
            return false;
        }

        if (prompt != null || (systemPrompt is null && !jsonl) || io.IsInputRedirected) return true;

        var option = systemPrompt is null ? "--output-format jsonl" : "--system-prompt";
        io.Error.WriteLine($"{option} needs a one-shot prompt: pass --prompt or pipe it on stdin.");
        return false;
    }

    public async Task<int> RunAsync(CliRequest request, CancellationToken actionToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(actionToken);
        var cancellationToken = session.Token;
        try
        {
            return await RunSessionAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SessionInterruptedException)
        {
            return Program.ExitFor(ex)!.Code;
        }
        finally
        {
            // Prerequisite probes may still be running even when the action returns normally.
            await session.CancelAsync();
        }
    }

    private async Task<int> RunSessionAsync(CliRequest request, CancellationToken cancellationToken)
    {
        // Only session commands need the runtime tools; help, version and profile listing never reach here.
        if (!request.Settings.Restricted)
        {
            var checkResult = await environmentChecker.CheckEnvironmentAsync(cancellationToken);
            if (!checkResult.Success)
            {
                await streams.Error.WriteLineAsync(checkResult.ErrorMessage, cancellationToken);
                return checkResult.ExitCode;
            }
        }

        var prompts = PromptCommand.Open(request.ProjectRoot, streams.Error, !request.Settings.Restricted);

        var settings = request.Settings;
        // Resume can't identify the saved profile until it binds the session. Use the spelling
        // from settings so errors preserve the configured name.
        var placeholder = settings.Profiles?.FirstOrDefault(p => !p.IsSub)?.Name ?? string.Empty;
        var profileName = ProfileResolver.CanonicalProfileName(settings, request.ProfileName ?? settings.DefaultProfile ?? placeholder);
        var start = new SessionStart(request, prompts, profileName);

        var prompt = request.Prompt;
        if (prompt == null && streams.IsInputRedirected)
        {
            var stdinContent = await streams.In.ReadToEndAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(stdinContent))
            {
                await streams.Error.WriteLineAsync("Prompt cannot be empty.", cancellationToken);
                return 2;
            }

            prompt = stdinContent.TrimEnd('\r', '\n');
        }

        if (prompt != null)
        {
            return await RunOneShotAsync(start, prompt, cancellationToken);
        }

        return request.Resume
            ? await ResumeInteractiveAsync(start, cancellationToken)
            : await StartInteractiveAsync(start, cancellationToken);
    }

    private async Task<int> RunOneShotAsync(SessionStart start, string prompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            await streams.Error.WriteLineAsync("Prompt cannot be empty.", cancellationToken);
            return 2;
        }

        // A one-shot resume must not inherit the saved session's permissions.
        var mode = start.Request.Mode ?? AgentMode.Ask;

        // Redirected JSONL is a byte protocol, independent of the console's code page. Never dispose streams.Out.
        var jsonl = start.Request.OutputFormat == OutputFormat.Jsonl;
        using var redirected = jsonl && streams.IsOutputRedirected
            ? new StreamWriter(streams.OpenStandardOutput(), new System.Text.UTF8Encoding(false, true))
            : null;
        var jsonLines = jsonl ? new JsonLinesOutput(redirected ?? streams.Out) : null;

        return start.Request.Resume
            ? await ResumeOneShotAsync(start, prompt, mode, jsonLines, cancellationToken)
            : await StartOneShotAsync(start, prompt, mode, jsonLines, cancellationToken);
    }

    private async Task<int> ResumeOneShotAsync(
        SessionStart start,
        string prompt,
        AgentMode mode,
        JsonLinesOutput? jsonLines,
        CancellationToken cancellationToken)
    {
        var (request, prompts, profileName) = start;
        var resumeProfile = request.Profile
                            ?? ProfileResolver.Find(request.Settings, profileName)
                            ?? new Profile();
        using var terminal = terminals.CreateOneShot(jsonLines);
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Repl repl;
        using (terminal.RegisterTurnCancellation(startupCts))
        {
            var options = new ReplOptions
            {
                ProfileName = profileName,
                InitialMode = mode,
                SystemPromptOverride = request.SystemPrompt,
                DeferRepoMap = true,
                LogContext = request.LogContext,
                Prompts = prompts,
                JsonLines = jsonLines
            };

            repl = await replFactory.CreateAsync(request.ProjectRoot, request.Settings, resumeProfile, terminal, options, cancellationToken: startupCts.Token);
        }

        await using (repl)
        {
            using (terminal.RegisterTurnCancellation(startupCts))
            {
                if (!await repl.ResumeAsync(request.ResumeId, request.ProfileName, mode, request.AdditionalDirectories, startupCts.Token, interactive: false, movedFrom: request.MovedFrom))
                {
                    return 2;
                }
            }

            return await repl.RunOneShotAsync(prompt, cancellationToken);
        }
    }

    private async Task<int> StartOneShotAsync(
        SessionStart start,
        string prompt,
        AgentMode mode,
        JsonLinesOutput? jsonLines,
        CancellationToken cancellationToken)
    {
        if (!TryGetNewSessionProfile(start, out var chosen, out _))
        {
            return 2;
        }

        var request = start.Request;
        using var terminal = terminals.CreateOneShot(jsonLines);
        sessionSignIn.Write = terminal.WriteError;
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Repl repl;
        using (terminal.RegisterTurnCancellation(startupCts))
        {
            var options = new ReplOptions
            {
                ProfileName = chosen.Name,
                InitialMode = mode,
                SystemPromptOverride = request.SystemPrompt,
                LogContext = request.LogContext,
                Prompts = start.Prompts,
                ChatGptSignIn = chosen.SignIn,
                JsonLines = jsonLines,
                AdditionalDirectories = request.AdditionalDirectories
            };

            repl = await replFactory.CreateAsync(request.ProjectRoot, request.Settings, chosen.Profile, terminal, options, cancellationToken: startupCts.Token);
        }

        await using (repl)
        {
            return await repl.RunOneShotAsync(prompt, cancellationToken);
        }
    }

    private async Task<int> StartInteractiveAsync(SessionStart start, CancellationToken cancellationToken)
    {
        if (!terminals.CanRunInteractive)
        {
            return 0;
        }

        if (!TryGetNewSessionProfile(start, out var chosen, out _))
        {
            return 2;
        }

        var request = start.Request;
        var terminal = terminals.CreateInteractive();
        using var terminalScope = terminal as IDisposable;
        sessionSignIn.Write = terminal.WriteError;
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Repl repl;
        using (terminal.RegisterTurnCancellation(startupCts))
        {
            // Only the first turn needs the map and catalogs, so loading needn't delay the prompt.
            var options = new ReplOptions
            {
                ProfileName = chosen.Name,
                InitialMode = request.Mode ?? AgentMode.Ask,
                LogContext = request.LogContext,
                Prompts = start.Prompts,
                ChatGptSignIn = chosen.SignIn,
                BackgroundLoad = true,
                WorktreeName = request.WorktreeName,
                AdditionalDirectories = request.AdditionalDirectories
            };

            repl = await replFactory.CreateAsync(request.ProjectRoot, request.Settings, chosen.Profile, terminal, options, cancellationToken: startupCts.Token);
        }

        await using (repl)
        {
            return await RunInteractiveLoopAsync(repl, cancellationToken);
        }
    }

    private async Task<int> ResumeInteractiveAsync(SessionStart start, CancellationToken cancellationToken)
    {
        var (request, prompts, profileName) = start;

        // Validate even without an interactive terminal so invalid resumes still exit 2.
        var initialProfile = request.Profile
                             ?? ProfileResolver.Find(request.Settings, profileName)
                             ?? new Profile();
        var resumeTerminal = terminals.CreateInteractive();
        using var resumeTerminalScope = resumeTerminal as IDisposable;
        using var resumeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Repl resumeRepl;
        using (resumeTerminal.RegisterTurnCancellation(resumeCts))
        {
            var options = new ReplOptions
            {
                ProfileName = profileName,
                DeferRepoMap = true,
                LogContext = request.LogContext,
                Prompts = prompts,
                WorktreeName = request.WorktreeName
            };

            resumeRepl = await replFactory.CreateAsync(request.ProjectRoot, request.Settings, initialProfile, resumeTerminal, options, cancellationToken: resumeCts.Token);
        }

        var interactive = terminals.CanRunInteractive;
        await using (resumeRepl)
        {
            using (resumeTerminal.RegisterTurnCancellation(resumeCts))
            {
                if (!await resumeRepl.ResumeAsync(request.ResumeId, request.ProfileName, request.Mode, request.AdditionalDirectories, resumeCts.Token, interactive, request.MovedFrom))
                {
                    return 2;
                }
            }

            if (!interactive)
            {
                return 0;
            }

            return await RunInteractiveLoopAsync(resumeRepl, cancellationToken);
        }
    }

    private async Task<int> RunInteractiveLoopAsync(Repl repl, CancellationToken cancellationToken)
    {
        try
        {
            return await repl.RunAsync(cancellationToken);
        }
        finally
        {
            // Pass the hint on even when Ctrl+C exits the loop with an exception.
            ExitHint = repl.ExitHint;
        }
    }

    private bool TryGetNewSessionProfile(SessionStart start, [NotNullWhen(true)] out NewSessionProfile? chosen, out bool missingCredentials)
    {
        chosen = null;
        var profileName = start.ProfileName;
        if (!TryGetStartProfile(start.Request, start.Request.Settings, ref profileName, out var profile, out missingCredentials))
        {
            return false;
        }

        if (start.Request.Settings.Effort is { } level && profile.MatchEffort(level) is null)
        {
            ProfileError.WriteLine(profile.UnsupportedEffort(level));
            return false;
        }

        // A bad prompt variant or missing sign-in is a configuration error. Fail before starting any MCP server.
        if (start.Request.SystemPrompt is null)
        {
            start.Prompts.Resolve(profile.PromptVariant);
        }
        else if (ProtocolClientSupport.SystemPromptConflict(profile) is { } conflict)
        {
            ProfileError.WriteLine(conflict);
            return false;
        }

        if (!TryGetSignIn(profile, profileName, out var signIn))
        {
            missingCredentials = true;
            return false;
        }

        chosen = new NewSessionProfile(profileName, profile, signIn);

        return true;
    }

    private sealed record SessionStart(CliRequest Request, PromptLibrary Prompts, string ProfileName);

    private sealed record NewSessionProfile(string Name, Profile Profile, ChatGptSignIn? SignIn);
}
