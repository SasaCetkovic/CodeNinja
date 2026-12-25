using System.Diagnostics.CodeAnalysis;
using CodeNinja.Prompts;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     The session action: the prerequisite check, then a one-shot, interactive or resumed session for the request the
///     root command parsed. It runs on the action's scope, so its <see cref="SessionSignIn" /> is the invocation's own.
/// </summary>
internal sealed class SessionCommand(
    IStandardStreams streams,
    EnvironmentChecker environmentChecker,
    ITerminalFactory terminals,
    ReplFactory replFactory,
    SessionSignIn sessionSignIn,
    ILogger<SessionCommand> logger)
{
    /// <summary>The interactive exit hint, if any, for the root action to write after teardown.</summary>
    internal string? ExitHint { get; private set; }

    /// <summary>
    /// The ChatGPT sign-in of a new session, and its start check: a profile whose provider has <c>auth: "chatgpt"</c>
    /// and no sign-in to try is a prerequisite error like an unset <c>${VAR}</c> key, so the caller exits 2 before any
    /// MCP server starts and before any request. The check reads the credential files only. <paramref name="signIn"/>
    /// is the one object the REPL then uses; it stays null for a profile that needs no sign-in.
    /// </summary>
    /// <returns>False when the profile cannot be used; the one <c>Cannot use profile</c> line is already on stderr.</returns>
    private bool TryGetSignIn(Profile profile, string profileName, out ChatGptSignIn? signIn)
    {
        ChatGptSignIn? used = null;
        var problem = Repl.SignInProblem(profile, () => used = sessionSignIn.Get());
        signIn = used;
        if (problem is null)
        {
            return true;
        }

        streams.Error.WriteLine($"Cannot use profile '{DisplayText.Safe(profileName)}': {DisplayText.Safe(problem.Message)}");
        return false;
    }

    /// <summary>
    /// The profile a new session starts with. A chosen one (<c>--profile</c> or <c>defaultProfile</c>) resolves as it
    /// always has, so an unset <c>${VAR}</c> still throws, and a <c>sub</c> one is refused with one stderr line.
    /// Otherwise <see cref="StartProfileChooser"/> picks the first usable <c>main</c> profile; its note stays off the
    /// terminal and is logged as a <c>startup-note</c> record in the session action's log scope, whose context the REPL
    /// drains into the new session's diagnostics log. When none is usable, its one line goes to stderr.
    /// </summary>
    /// <returns>False when the chosen profile is a <c>sub</c> one or no profile is usable; the caller exits 2.</returns>
    private bool TryGetStartProfile(CliRequest request, Settings settings, ref string profileName, out Profile profile)
    {
        if (request.ProfileName != null || settings.DefaultProfile != null)
        {
            // Checked before the profile resolves, so a sub profile is refused for that even when its ${VAR} is unset.
            if (ProfileResolver.Find(settings, profileName) is { IsSub: true })
            {
                streams.Error.WriteLine(ProfileResolver.SubProfileRefusal(profileName));
                profile = new Profile();
                return false;
            }

            profile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
            return true;
        }

        if (!StartProfileChooser.TryChoose(settings, p => Repl.SignInProblem(p, sessionSignIn.Get) is null, out var choice, out var error))
        {
            streams.Error.WriteLine(error);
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

    /// <summary>
    /// The session action: one-shot, interactive or resumed. Everything runs under one session token, linked to the
    /// action's token (the shutdown token as System.CommandLine hands it on), and that token is canceled in a
    /// <c>finally</c> before the action returns: the prerequisite probes and anything else still holding it see the
    /// cancellation. Each path builds the REPL with a startup token linked to the session token, which a Ctrl+C during
    /// startup cancels and which the REPL's lifetime token is linked to, and disposes the REPL on every way out;
    /// that disposal cancels the REPL's lifetime token first.
    /// </summary>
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
            // A cancellation, or Ctrl+C on an empty line once `await using` has disposed the REPL: exit 1, no message.
            return Program.ExitFor(ex)!.Code;
        }
        finally
        {
            await session.CancelAsync();
        }
    }

    /// <summary>
    ///     The prerequisite check, the prompt library and the profile name, then the one-shot prompt (<c>--prompt</c> or a
    ///     redirected stdin), and the path that fits: one-shot, interactive or resumed.
    /// </summary>
    private async Task<int> RunSessionAsync(CliRequest request, CancellationToken cancellationToken)
    {
        // Only session commands need the runtime tools; help, version and profile listing never reach here.
        var checkResult = await environmentChecker.CheckEnvironmentAsync(cancellationToken);
        if (!checkResult.Success)
        {
            await streams.Error.WriteLineAsync(checkResult.ErrorMessage, cancellationToken);
            return checkResult.ExitCode;
        }

        // Seeding writes missing or outdated unedited user copies; it only ever warns. The library is read fresh at
        // every prefix build of this session: startup, /profile, resume and fresh children.
        var prompts = PromptCommand.Open(request.ProjectRoot, streams.Error);

        var settings = request.Settings;
        // Use the settings name, so a differently cased defaultProfile is named as configured in errors.
        // With no profile chosen, a resume holds the first main profile's name as a placeholder until it binds the
        // session's own, and a new session picks one in TryGetStartProfile.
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

        // The event stream belongs to one-shot runs only; nothing reaches stdout before this usage error.
        if (request.OutputFormat == OutputFormat.Jsonl && prompt == null)
        {
            await streams.Error.WriteLineAsync("--output-format jsonl needs a one-shot prompt: pass --prompt or pipe it on stdin.", cancellationToken);
            return 2;
        }

        if (prompt != null)
        {
            return await RunOneShotAsync(start, prompt, cancellationToken);
        }

        return request.Resume
            ? await ResumeInteractiveAsync(start, cancellationToken)
            : await StartInteractiveAsync(start, cancellationToken);
    }

    /// <summary>A one-shot run, of a new or a resumed session.</summary>
    private async Task<int> RunOneShotAsync(SessionStart start, string prompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            await streams.Error.WriteLineAsync("Prompt cannot be empty.", cancellationToken);
            return 2;
        }

        // One-shot runs always use --mode or its default ask, also when resuming.
        var mode = start.Request.Mode ?? AgentMode.Ask;

        return start.Request.Resume
            ? await ResumeOneShotAsync(start, prompt, mode, cancellationToken)
            : await StartOneShotAsync(start, prompt, mode, cancellationToken);
    }

    private async Task<int> ResumeOneShotAsync(SessionStart start, string prompt, AgentMode mode, CancellationToken cancellationToken)
    {
        var (request, prompts, profileName) = start;
        var resumeProfile = request.Profile
                            ?? ProfileResolver.Find(request.Settings, profileName)
                            ?? new Profile();
        var jsonLines = JsonLinesFor(request);
        using var terminal = terminals.CreateOneShot(jsonLines);
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Repl repl;
        using (terminal.RegisterTurnCancellation(startupCts))
        {
            var options = new ReplOptions
            {
                ProfileName = profileName,
                InitialMode = mode,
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
                if (!await repl.ResumeAsync(request.ResumeId, request.ProfileName, mode, request.AdditionalDirectories, startupCts.Token, interactive: false))
                {
                    return 2;
                }
            }

            return await repl.RunOneShotAsync(prompt, cancellationToken);
        }
    }

    private async Task<int> StartOneShotAsync(SessionStart start, string prompt, AgentMode mode, CancellationToken cancellationToken)
    {
        if (!TryGetNewSessionProfile(start, out var chosen))
        {
            return 2;
        }

        var request = start.Request;
        var jsonLines = JsonLinesFor(request);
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
        // In non-interactive environments (such as unit tests redirecting stdout), do not start REPL
        if (!terminals.CanRunInteractive)
        {
            return 0;
        }

        if (!TryGetNewSessionProfile(start, out var chosen))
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
            // The prompt shows before the repository map and catalogs exist; the first turn waits for them.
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

        // Resume validation runs before the REPL (and even without one) so that its errors exit 2.
        // Until the resumed session is bound, the REPL holds a placeholder profile; Resume picks the real one.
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
                // An explicit --mode wins; otherwise the latest recorded mode is restored.
                if (!await resumeRepl.ResumeAsync(request.ResumeId, request.ProfileName, request.Mode, request.AdditionalDirectories, resumeCts.Token, interactive))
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

    /// <summary>
    ///     The profile a new session starts with (<see cref="TryGetStartProfile" />), its prompt variant resolved and its
    ///     sign-in checked (<see cref="TryGetSignIn" />). False when the caller exits 2; the line is already on stderr.
    /// </summary>
    private bool TryGetNewSessionProfile(SessionStart start, [NotNullWhen(true)] out NewSessionProfile? chosen)
    {
        chosen = null;
        var profileName = start.ProfileName;
        if (!TryGetStartProfile(start.Request, start.Request.Settings, ref profileName, out var profile))
        {
            return false;
        }

        if (start.Request.Settings.Effort is { } level && profile.MatchEffort(level) is null)
        {
            streams.Error.WriteLine(profile.UnsupportedEffort(level));
            return false;
        }

        // An unknown or unreadable variant is a config error: exit 2 before any MCP server starts.
        start.Prompts.Resolve(profile.PromptVariant);
        if (!TryGetSignIn(profile, profileName, out var signIn))
        {
            return false;
        }

        chosen = new NewSessionProfile(profileName, profile, signIn);

        return true;
    }

    /// <summary>The event stream of a one-shot run with <c>--output-format jsonl</c>; null otherwise.</summary>
    private JsonLinesOutput? JsonLinesFor(CliRequest request)
    {
        return request.OutputFormat == OutputFormat.Jsonl ? new JsonLinesOutput(streams.Out) : null;
    }

    /// <summary>What every session path starts from: the request, the prompt library and the profile name.</summary>
    private sealed record SessionStart(CliRequest Request, PromptLibrary Prompts, string ProfileName);

    /// <summary>The profile a new session starts with, its name and its ChatGPT sign-in (null when it needs none).</summary>
    private sealed record NewSessionProfile(string Name, Profile Profile, ChatGptSignIn? SignIn);
}
