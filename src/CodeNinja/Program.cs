using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja;

public static class Program
{
    public static Func<Profile, IChatClient>? ClientFactoryOverride { get; set; }
    public static Func<bool>? IsInputRedirectedOverride { get; set; }
    public static Func<CancellationToken>? CancellationTokenOverride { get; set; }

    /// <summary>
    /// Test seam: when set, the interactive and resume paths run the REPL through the terminal it returns,
    /// even when stdout is redirected. Unset in production (a real <see cref="ConsoleTerminal"/> is used).
    /// Program takes ownership of the returned terminal and disposes it when it implements <see cref="IDisposable"/>.
    /// </summary>
    public static Func<ITerminal>? TerminalFactoryOverride { get; set; }

    /// <summary>
    /// Test seam: when set, the session path checks runtime prerequisites (git, bash, rg) with the checker it returns
    /// instead of a default <see cref="EnvironmentChecker"/>. Unset in production.
    /// </summary>
    public static Func<EnvironmentChecker>? EnvironmentCheckerFactoryOverride { get; set; }

    /// <summary>
    /// Test seam: when set, <c>prompt show</c> writes its raw bytes to the stream it returns (and then disposes it)
    /// instead of <see cref="Console.OpenStandardOutput()"/>. Unset in production.
    /// </summary>
    public static Func<Stream>? StandardOutputOverride { get; set; }

    /// <summary>
    /// Test seam: when set, <c>login</c> and <c>logout</c> use the environment it returns (HTTP handler, issuer, callback
    /// ports, browser launcher and check, clock, poll delay and timeouts) instead of the real one. Unset in production.
    /// </summary>
    public static Func<ChatGptLoginEnvironment>? ChatGptLoginOverride { get; set; }

    /// <summary>
    /// Test seam: when set, the interactive new-session start (and only that path) builds its repository map with this
    /// function instead of the default builder; it receives the project root, the token budget and a cancellation
    /// token. Unset in production.
    /// </summary>
    public static Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? RepoMapFactoryOverride { get; set; }

    private static bool IsInputRedirected() => IsInputRedirectedOverride?.Invoke() ?? (Console.IsInputRedirected || Console.In is StringReader);

    private static ITerminal CreateInteractiveTerminal() => TerminalFactoryOverride?.Invoke() ?? new ConsoleTerminal();

    /// <summary>
    /// Whether the REPL can run: an attached terminal override counts as interactive; otherwise stdout must not be redirected.
    /// </summary>
    private static bool CanRunInteractive() => TerminalFactoryOverride != null || !Console.IsOutputRedirected;

    /// <summary>
    /// The entry point. It owns the application's shutdown token: a fresh one, or one linked to
    /// <see cref="CancellationTokenOverride"/> when that is set. System.CommandLine hands every command action a token
    /// linked to it, and drops that link when the invocation returns; the shutdown token itself is cancelled just before
    /// <c>Main</c> returns. Work an action starts is cancelled by the action itself: the session action cancels its own
    /// token before it returns (<see cref="RunAsync"/>).
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        using var shutdown = CancellationTokenOverride?.Invoke() is { } overrideToken
            ? CancellationTokenSource.CreateLinkedTokenSource(overrideToken)
            : new CancellationTokenSource();

        return await RunMainAsync(args, shutdown);
    }

    /// <summary>
    /// Test entry: <see cref="Main(string[])"/> with a caller token the shutdown token is linked to
    /// (<see cref="CancellationTokenOverride"/> wins when set).
    /// </summary>
#pragma warning disable CS0028 // Overload has wrong signature to be an entry point, intentional
    public static async Task<int> Main(string[] args, CancellationToken cancellationToken)
#pragma warning restore CS0028
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(CancellationTokenOverride?.Invoke() ?? cancellationToken);

        return await RunMainAsync(args, shutdown);
    }

    /// <summary>
    /// Parses and invokes the command line with <paramref name="shutdown"/>'s token, then cancels that token. By then the
    /// invocation has returned and System.CommandLine has dropped its link, so the cancel reaches only what was linked to
    /// the shutdown token directly.
    /// </summary>
    private static async Task<int> RunMainAsync(string[] args, CancellationTokenSource shutdown)
    {
        try
        {
            var rootCommand = CommandLineBuilder.BuildRootCommand(RunAsync,
                () => StandardOutputOverride?.Invoke() ?? Console.OpenStandardOutput(),
                () => ChatGptLoginOverride?.Invoke() ?? new ChatGptLoginEnvironment());

            return await CommandLineBuilder.ParseAndInvokeAsync(rootCommand, args, shutdown.Token);
        }
        catch (Exception ex) when (ExitFor(ex) is { } exit)
        {
            if (exit.Message is not null) await Console.Error.WriteLineAsync(exit.Message);
            return exit.Code;
        }
        finally
        {
            await shutdown.CancelAsync();
        }
    }

    /// <summary>
    /// The exit of a failure that reaches <see cref="Main(string[], CancellationToken)"/> or the session action: a
    /// cancellation, and Ctrl+C on an empty line (<see cref="SessionInterruptedException"/>), exit 1 with no message; a
    /// settings error, an unset <c>${VAR}</c> or an unknown profile prints its message and exits 2. The same failure
    /// wrapped one level deep counts too. Anything else is null and propagates.
    /// </summary>
    private static (int Code, string? Message)? ExitFor(Exception ex) => ex switch
    {
        OperationCanceledException or SessionInterruptedException => (1, null),
        SettingsValidationException or UnsetEnvironmentVariableException or KeyNotFoundException => (2, ex.Message),
        { InnerException: OperationCanceledException } => (1, null),
        { InnerException: SettingsValidationException or UnsetEnvironmentVariableException or KeyNotFoundException } =>
            (2, ex.InnerException.Message),
        _ => null
    };

    /// <summary>
    /// The ChatGPT sign-in of a new session, and its start check (FR32): a profile with <c>provider.auth: "chatgpt"</c>
    /// and no sign-in to try is a prerequisite error like an unset <c>${VAR}</c> key, so the caller exits 2 before any
    /// MCP server starts and before any request. The check reads the credential files only. <paramref name="signIn"/>
    /// is the one object the REPL then uses; it stays null for a profile that needs no sign-in.
    /// </summary>
    /// <returns>False when the profile cannot be used; the one <c>Cannot use profile</c> line is already on stderr.</returns>
    private static bool TryGetSignIn(Profile profile, string profileName, SessionSignIn session, out ChatGptSignIn? signIn)
    {
        ChatGptSignIn? used = null;
        var problem = Repl.SignInProblem(profile, () => used = session.Get());
        signIn = used;
        if (problem is null) return true;
        Console.Error.WriteLine($"Cannot use profile '{DisplayText.Safe(profileName)}': {DisplayText.Safe(problem.Message)}");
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
    private static bool TryGetStartProfile(CliRequest request, Settings settings, SessionSignIn session, ref string profileName, out Profile profile)
    {
        if (request.ProfileName != null || settings.DefaultProfile != null)
        {
            profile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
            return true;
        }

        var choice = StartProfileChooser.Choose(settings, p => Repl.SignInProblem(p, session.Get) is null, out var error);
        if (choice is null)
        {
            Console.Error.WriteLine(error);
            profile = new Profile();
            return false;
        }

        if (choice.Note is { } message) request.DiagnosticsBuffer?.Write("startup-note", new { message });
        profileName = choice.Name;
        profile = choice.Profile;
        return true;
    }

    /// <summary>
    /// The ChatGPT sign-in of a new session, made when a profile first needs it, so the start-profile choice and the
    /// start check share one object and its warnings show once. They go to stderr until the terminal exists, then to
    /// its error output.
    /// </summary>
    private sealed class SessionSignIn
    {
        private ChatGptSignIn? _signIn;

        public Action<string> Write { get; set; } = line => Console.Error.WriteLine(line);

        public ChatGptSignIn Get() => _signIn ??= ChatGptSignIn.CreateDefault(line => Write(DisplayText.Safe(line)));
    }

    /// <summary>
    /// The session action: one-shot, interactive or resumed. Everything runs under one session token, linked to the
    /// action's token (the shutdown token as System.CommandLine hands it on), and that token is cancelled in a
    /// <c>finally</c> before the action returns: the prerequisite probes and anything else still holding it see the
    /// cancellation. Each path builds the REPL with a startup token linked to the session token, which a Ctrl+C during
    /// startup cancels and which the REPL's lifetime token is linked to, and disposes the REPL through <c>await using</c>
    /// on every way out; that disposal cancels the REPL's lifetime token first.
    /// </summary>
    private static async Task<int> RunAsync(CliRequest request, CancellationToken actionToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(actionToken);
        var cancellationToken = session.Token;
        try
        {
            // Only session commands need the runtime tools; help, version and profile listing never reach here.
            var envChecker = EnvironmentCheckerFactoryOverride?.Invoke() ?? new EnvironmentChecker();
            var checkResult = await envChecker.CheckEnvironmentAsync(cancellationToken);
            if (!checkResult.Success)
            {
                await Console.Error.WriteLineAsync(checkResult.ErrorMessage);
                return checkResult.ExitCode;
            }

            // Seeding writes missing or outdated unedited user copies; it only ever warns. The library is read fresh at
            // every prefix build of this session: startup, /profile, resume and fresh children (FR23, FR24).
            var prompts = PromptCommand.Open(request.ProjectRoot, Console.Error);

            var settings = request.Settings;
            // DW-160: use the settings key, so a differently cased defaultProfile is named as configured in errors.
            // With no profile chosen, a resume holds the default name as a placeholder until it binds the session's own,
            // and a new session picks one in TryGetStartProfile.
            var profileName = ProfileResolver.CanonicalProfileName(settings, request.ProfileName ?? settings.DefaultProfile ?? BuiltInProfiles.DefaultName);

            var isOneShot = request.Prompt != null;
            var prompt = request.Prompt;

            if (!isOneShot && IsInputRedirected())
            {
                var stdinContent = await Console.In.ReadToEndAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(stdinContent))
                {
                    await Console.Error.WriteLineAsync("Prompt cannot be empty.");
                    return 2;
                }
                isOneShot = true;
                prompt = stdinContent.TrimEnd('\r', '\n');
            }

            // The event stream belongs to one-shot runs only; nothing reaches stdout before this usage error.
            var jsonl = request.OutputFormat == OutputFormat.Jsonl;
            if (jsonl && !isOneShot)
            {
                await Console.Error.WriteLineAsync("--output-format jsonl needs a one-shot prompt: pass --prompt or pipe it on stdin.");
                return 2;
            }

            if (isOneShot)
            {
                if (string.IsNullOrWhiteSpace(prompt))
                {
                    await Console.Error.WriteLineAsync("Prompt cannot be empty.");
                    return 2;
                }

                // One-shot runs always use --mode or its default ask, also when resuming (AD-14).
                var oneShotMode = request.Mode ?? AgentMode.Ask;

                if (request.Resume)
                {
                    var resumeProfile = request.Profile
                                        ?? settings.Profiles?.GetValueOrDefault(profileName)
                                        ?? new Profile();
                    var jsonLines = jsonl ? new JsonLinesOutput(Console.Out) : null;
                    using var terminal = new OneShotTerminal(jsonLines: jsonLines);
                    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Repl repl;
                    using (terminal.RegisterTurnCancellation(startupCts))
                    {
                        repl = await Repl.CreateAsync(request.ProjectRoot, settings, resumeProfile, terminal, new ReplOptions { ClientFactory = ClientFactoryOverride, ProfileName = profileName, InitialMode = oneShotMode, DeferRepoMap = true, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, JsonLines = jsonLines }, cancellationToken: startupCts.Token);
                    }

                    await using (repl)
                    {
                        using (terminal.RegisterTurnCancellation(startupCts))
                        {
                            if (!await repl.ResumeAsync(request.ResumeId, request.ProfileName, oneShotMode, cancellationToken: startupCts.Token)) return 2;
                        }

                        return await repl.RunOneShotAsync(prompt, cancellationToken);
                    }
                }
                else
                {
                    var signInSession = new SessionSignIn();
                    if (!TryGetStartProfile(request, settings, signInSession, ref profileName, out var effectiveProfile)) return 2;
                    // An unknown or unreadable variant is a config error: exit 2 before any MCP server starts.
                    prompts.Resolve(effectiveProfile.PromptVariant);
                    if (!TryGetSignIn(effectiveProfile, profileName, signInSession, out var signIn)) return 2;
                    var jsonLines = jsonl ? new JsonLinesOutput(Console.Out) : null;
                    using var terminal = new OneShotTerminal(jsonLines: jsonLines);
                    signInSession.Write = terminal.WriteError;
                    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Repl repl;
                    using (terminal.RegisterTurnCancellation(startupCts))
                    {
                        repl = await Repl.CreateAsync(request.ProjectRoot, settings, effectiveProfile, terminal, new ReplOptions { ClientFactory = ClientFactoryOverride, ProfileName = profileName, InitialMode = oneShotMode, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, ChatGptSignIn = signIn, JsonLines = jsonLines }, cancellationToken: startupCts.Token);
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
                if (!CanRunInteractive())
                {
                    return 0;
                }

                var signInSession = new SessionSignIn();
                if (!TryGetStartProfile(request, settings, signInSession, ref profileName, out var effectiveProfile)) return 2;
                // An unknown or unreadable variant is a config error: exit 2 before any MCP server starts.
                prompts.Resolve(effectiveProfile.PromptVariant);
                if (!TryGetSignIn(effectiveProfile, profileName, signInSession, out var signIn)) return 2;
                var terminal = CreateInteractiveTerminal();
                using var terminalScope = terminal as IDisposable;
                signInSession.Write = terminal.WriteError;
                using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Repl repl;
                using (terminal.RegisterTurnCancellation(startupCts))
                {
                    // The prompt shows before the repository map and catalogs exist; the first turn waits for them.
                    repl = await Repl.CreateAsync(request.ProjectRoot, settings, effectiveProfile, terminal, new ReplOptions { ClientFactory = ClientFactoryOverride, RepoMapFactory = RepoMapFactoryOverride, ProfileName = profileName, InitialMode = request.Mode ?? AgentMode.Ask, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, ChatGptSignIn = signIn, BackgroundLoad = true }, cancellationToken: startupCts.Token);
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
            var resumeTerminal = CreateInteractiveTerminal();
            using var resumeTerminalScope = resumeTerminal as IDisposable;
            using var resumeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Repl resumeRepl;
            using (resumeTerminal.RegisterTurnCancellation(resumeCts))
            {
                resumeRepl = await Repl.CreateAsync(request.ProjectRoot, settings, initialProfile, resumeTerminal, new ReplOptions { ClientFactory = ClientFactoryOverride, ProfileName = profileName, DeferRepoMap = true, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts }, cancellationToken: resumeCts.Token);
            }

            await using (resumeRepl)
            {
                using (resumeTerminal.RegisterTurnCancellation(resumeCts))
                {
                    // An explicit --mode wins; otherwise the latest recorded mode is restored.
                    if (!await resumeRepl.ResumeAsync(request.ResumeId, request.ProfileName, request.Mode, cancellationToken: resumeCts.Token)) return 2;
                }

                if (!CanRunInteractive())
                {
                    return 0;
                }

                return await resumeRepl.RunAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SessionInterruptedException)
        {
            // A cancellation, or Ctrl+C on an empty line once `await using` has disposed the REPL: exit 1, no message.
            return ExitFor(ex)!.Value.Code;
        }
        finally
        {
            session.Cancel();
        }
    }
}
