using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tools;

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
    SessionSignIn sessionSignIn)
{
    /// <summary>
    /// The ChatGPT sign-in of a new session, and its start check (FR32): a profile with <c>provider.auth: "chatgpt"</c>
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
    /// always has, so an unset <c>${VAR}</c> still throws. Otherwise <see cref="StartProfileChooser"/> picks the first
    /// usable built-in profile; its note stays off the terminal and is buffered as a <c>startup-note</c> record, which
    /// the REPL drains into the new session's diagnostics log (DW-187). When none is usable, its one line goes to
    /// stderr.
    /// </summary>
    /// <returns>False when no built-in profile is usable; the caller exits 2.</returns>
    private bool TryGetStartProfile(CliRequest request, Settings settings, ref string profileName, out Profile profile)
    {
        if (request.ProfileName != null || settings.DefaultProfile != null)
        {
            profile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
            return true;
        }

        var choice = StartProfileChooser.Choose(settings, p => Repl.SignInProblem(p, sessionSignIn.Get) is null, out var error);
        if (choice is null)
        {
            streams.Error.WriteLine(error);
            profile = new Profile();
            return false;
        }

        if (choice.Note is { } message)
        {
            request.DiagnosticsBuffer?.Write("startup-note", new { message });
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
    /// startup cancels and which the REPL's lifetime token is linked to, and disposes the REPL through <c>await using</c>
    /// on every way out; that disposal cancels the REPL's lifetime token first.
    /// </summary>
    public async Task<int> RunAsync(CliRequest request, CancellationToken actionToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(actionToken);
        var cancellationToken = session.Token;
        try
        {
            // Only session commands need the runtime tools; help, version and profile listing never reach here.
            var checkResult = await environmentChecker.CheckEnvironmentAsync(cancellationToken);
            if (!checkResult.Success)
            {
                await streams.Error.WriteLineAsync(checkResult.ErrorMessage);
                return checkResult.ExitCode;
            }

            // Seeding writes missing or outdated unedited user copies; it only ever warns. The library is read fresh at
            // every prefix build of this session: startup, /profile, resume and fresh children (FR23, FR24).
            var prompts = PromptCommand.Open(request.ProjectRoot, streams.Error);

            var settings = request.Settings;
            // DW-160: use the settings key, so a differently cased defaultProfile is named as configured in errors.
            // With no profile chosen, a resume holds the default name as a placeholder until it binds the session's own,
            // and a new session picks one in TryGetStartProfile.
            var profileName = ProfileResolver.CanonicalProfileName(settings, request.ProfileName ?? settings.DefaultProfile ?? BuiltInProfiles.DefaultName);

            var isOneShot = request.Prompt != null;
            var prompt = request.Prompt;

            if (!isOneShot && streams.IsInputRedirected)
            {
                var stdinContent = await streams.In.ReadToEndAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(stdinContent))
                {
                    await streams.Error.WriteLineAsync("Prompt cannot be empty.");
                    return 2;
                }
                isOneShot = true;
                prompt = stdinContent.TrimEnd('\r', '\n');
            }

            // The event stream belongs to one-shot runs only; nothing reaches stdout before this usage error.
            var jsonl = request.OutputFormat == OutputFormat.Jsonl;
            if (jsonl && !isOneShot)
            {
                await streams.Error.WriteLineAsync("--output-format jsonl needs a one-shot prompt: pass --prompt or pipe it on stdin.");
                return 2;
            }

            if (isOneShot)
            {
                if (string.IsNullOrWhiteSpace(prompt))
                {
                    await streams.Error.WriteLineAsync("Prompt cannot be empty.");
                    return 2;
                }

                // One-shot runs always use --mode or its default ask, also when resuming (AD-14).
                var oneShotMode = request.Mode ?? AgentMode.Ask;

                if (request.Resume)
                {
                    var resumeProfile = request.Profile
                                        ?? settings.Profiles?.GetValueOrDefault(profileName)
                                        ?? new Profile();
                    var jsonLines = jsonl ? new JsonLinesOutput(streams.Out) : null;
                    using var terminal = terminals.CreateOneShot(jsonLines);
                    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Repl repl;
                    using (terminal.RegisterTurnCancellation(startupCts))
                    {
                        repl = await replFactory.CreateAsync(request.ProjectRoot, settings, resumeProfile, terminal, new ReplOptions { ProfileName = profileName, InitialMode = oneShotMode, DeferRepoMap = true, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, JsonLines = jsonLines }, cancellationToken: startupCts.Token);
                    }

                    await using (repl)
                    {
                        using (terminal.RegisterTurnCancellation(startupCts))
                        {
                            if (!await repl.ResumeAsync(request.ResumeId, request.ProfileName, oneShotMode, cancellationToken: startupCts.Token))
                            {
                                return 2;
                            }
                        }

                        return await repl.RunOneShotAsync(prompt, cancellationToken);
                    }
                }
                else
                {
                    if (!TryGetStartProfile(request, settings, ref profileName, out var effectiveProfile))
                    {
                        return 2;
                    }

                    // An unknown or unreadable variant is a config error: exit 2 before any MCP server starts.
                    prompts.Resolve(effectiveProfile.PromptVariant);
                    if (!TryGetSignIn(effectiveProfile, profileName, out var signIn))
                    {
                        return 2;
                    }

                    var jsonLines = jsonl ? new JsonLinesOutput(streams.Out) : null;
                    using var terminal = terminals.CreateOneShot(jsonLines);
                    sessionSignIn.Write = terminal.WriteError;
                    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Repl repl;
                    using (terminal.RegisterTurnCancellation(startupCts))
                    {
                        repl = await replFactory.CreateAsync(request.ProjectRoot, settings, effectiveProfile, terminal, new ReplOptions { ProfileName = profileName, InitialMode = oneShotMode, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, ChatGptSignIn = signIn, JsonLines = jsonLines }, cancellationToken: startupCts.Token);
                    }

                    await using (repl)
                    {
                        return await repl.RunOneShotAsync(prompt, cancellationToken);
                    }
                }
            }

            // Interactive / resume path
            if (!request.Resume)
            {
                // In non-interactive environments (such as unit tests redirecting stdout), do not start REPL
                if (!terminals.CanRunInteractive)
                {
                    return 0;
                }

                if (!TryGetStartProfile(request, settings, ref profileName, out var effectiveProfile))
                {
                    return 2;
                }

                // An unknown or unreadable variant is a config error: exit 2 before any MCP server starts.
                prompts.Resolve(effectiveProfile.PromptVariant);
                if (!TryGetSignIn(effectiveProfile, profileName, out var signIn))
                {
                    return 2;
                }

                var terminal = terminals.CreateInteractive();
                using var terminalScope = terminal as IDisposable;
                sessionSignIn.Write = terminal.WriteError;
                using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Repl repl;
                using (terminal.RegisterTurnCancellation(startupCts))
                {
                    // The prompt shows before the repository map and catalogs exist; the first turn waits for them.
                    repl = await replFactory.CreateAsync(request.ProjectRoot, settings, effectiveProfile, terminal, new ReplOptions { ProfileName = profileName, InitialMode = request.Mode ?? AgentMode.Ask, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, ChatGptSignIn = signIn, BackgroundLoad = true }, cancellationToken: startupCts.Token);
                }

                await using (repl)
                {
                    return await repl.RunAsync(cancellationToken);
                }
            }

            // Resume validation runs before the REPL (and even without one) so that its errors exit 2.
            // Until the resumed session is bound, the REPL holds a placeholder profile; Resume picks the real one.
            var initialProfile = request.Profile
                                 ?? settings.Profiles?.GetValueOrDefault(profileName)
                                 ?? new Profile();
            var resumeTerminal = terminals.CreateInteractive();
            using var resumeTerminalScope = resumeTerminal as IDisposable;
            using var resumeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Repl resumeRepl;
            using (resumeTerminal.RegisterTurnCancellation(resumeCts))
            {
                resumeRepl = await replFactory.CreateAsync(request.ProjectRoot, settings, initialProfile, resumeTerminal, new ReplOptions { ProfileName = profileName, DeferRepoMap = true, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts }, cancellationToken: resumeCts.Token);
            }

            await using (resumeRepl)
            {
                using (resumeTerminal.RegisterTurnCancellation(resumeCts))
                {
                    // An explicit --mode wins; otherwise the latest recorded mode is restored.
                    if (!await resumeRepl.ResumeAsync(request.ResumeId, request.ProfileName, request.Mode, cancellationToken: resumeCts.Token))
                    {
                        return 2;
                    }
                }

                if (!terminals.CanRunInteractive)
                {
                    return 0;
                }

                return await resumeRepl.RunAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SessionInterruptedException)
        {
            // A cancellation, or Ctrl+C on an empty line once `await using` has disposed the REPL: exit 1, no message.
            return Program.ExitFor(ex)!.Value.Code;
        }
        finally
        {
            await session.CancelAsync();
        }
    }
}
