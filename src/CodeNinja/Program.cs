using System.Runtime.InteropServices;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja;

public class Program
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

    private static bool IsInputRedirected() =>
        IsInputRedirectedOverride?.Invoke() ?? (Console.IsInputRedirected || Console.In is StringReader);

    private static ITerminal CreateInteractiveTerminal() =>
        TerminalFactoryOverride?.Invoke() ?? new ConsoleTerminal();

    /// <summary>
    /// Whether the REPL can run: an attached terminal override counts as interactive; otherwise stdout must not be redirected.
    /// </summary>
    private static bool CanRunInteractive() =>
        TerminalFactoryOverride != null || !Console.IsOutputRedirected;

    public static int Main(string[] args) => Main(args, default);

#pragma warning disable CS0028 // Overload has wrong signature to be an entry point, intentional
    public static int Main(string[] args, CancellationToken cancellationToken = default)
#pragma warning restore CS0028
    {
        // Check Windows first: v1 supports Linux and macOS only (NFR1, AD-17)
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Console.Error.WriteLine("CodeNinja v1 supports Linux and macOS only. On Windows, please use WSL (Windows Subsystem for Linux).");
            return 2;
        }

        var effectiveToken = CancellationTokenOverride?.Invoke() ?? cancellationToken;
        var rootCommand = CommandLineBuilder.BuildRootCommand(Run, effectiveToken,
            () => StandardOutputOverride?.Invoke() ?? Console.OpenStandardOutput(),
            () => ChatGptLoginOverride?.Invoke() ?? new ChatGptLoginEnvironment());

        try
        {
            return CommandLineBuilder.ParseAndInvoke(rootCommand, args);
        }
        catch (Exception ex) when (ExitFor(ex) is { } exit)
        {
            if (exit.Message is not null) Console.Error.WriteLine(exit.Message);
            return exit.Code;
        }
    }

    /// <summary>
    /// The exit of a failure that reaches <see cref="Main(string[], CancellationToken)"/>: a cancellation exits 1; a
    /// settings error, an unset <c>${VAR}</c> or an unknown profile prints its message and exits 2. The same failure
    /// wrapped one level deep counts too. Anything else is null and propagates.
    /// </summary>
    private static (int Code, string? Message)? ExitFor(Exception ex) => ex switch
    {
        OperationCanceledException => (1, null),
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
    private static bool TryGetStartProfile(CliRequest request, Settings settings, SessionSignIn session,
        ref string profileName, out Profile profile)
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

    private static int Run(CliRequest request) =>
        RunAsync(request).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(CliRequest request)
    {
        try
        {
            var cancellationToken = CancellationTokenOverride?.Invoke() ?? request.CancellationToken;

            // Only session commands need the runtime tools; help, version and profile listing never reach here.
            var envChecker = EnvironmentCheckerFactoryOverride?.Invoke() ?? new EnvironmentChecker();
            var checkResult = envChecker.CheckEnvironment();
            if (!checkResult.Success)
            {
                Console.Error.WriteLine(checkResult.ErrorMessage);
                return checkResult.ExitCode;
            }

            // Seeding writes missing or outdated unedited user copies; it only ever warns. The library is read fresh at
            // every prefix build of this session: startup, /profile, resume and fresh children (FR23, FR24).
            var prompts = PromptCommand.Open(request.ProjectRoot, Console.Error);

            var settings = request.Settings;
            // DW-160: use the settings key, so a differently cased defaultProfile is named as configured in errors.
            // With no profile chosen, a resume holds the default name as a placeholder until it binds the session's own,
            // and a new session picks one in TryGetStartProfile.
            string profileName = ProfileResolver.CanonicalProfileName(
                settings, request.ProfileName ?? settings.DefaultProfile ?? BuiltInProfiles.DefaultName);

            bool isOneShot = request.Prompt != null;
            string? prompt = request.Prompt;

            if (!isOneShot && IsInputRedirected())
            {
                string stdinContent = Console.In.ReadToEnd();
                if (string.IsNullOrWhiteSpace(stdinContent))
                {
                    Console.Error.WriteLine("Prompt cannot be empty.");
                    return 2;
                }
                isOneShot = true;
                prompt = stdinContent.TrimEnd('\r', '\n');
            }

            // The event stream belongs to one-shot runs only; nothing reaches stdout before this usage error.
            bool jsonl = request.OutputFormat == OutputFormat.Jsonl;
            if (jsonl && !isOneShot)
            {
                Console.Error.WriteLine("--output-format jsonl needs a one-shot prompt: pass --prompt or pipe it on stdin.");
                return 2;
            }

            if (isOneShot)
            {
                if (string.IsNullOrWhiteSpace(prompt))
                {
                    Console.Error.WriteLine("Prompt cannot be empty.");
                    return 2;
                }

                // One-shot runs always use --mode or its default ask, also when resuming (AD-14).
                AgentMode oneShotMode = request.Mode ?? AgentMode.Ask;

                if (request.Resume)
                {
                    Profile resumeProfile = request.Profile
                        ?? settings.Profiles?.GetValueOrDefault(profileName)
                        ?? new Profile();
                    var jsonLines = jsonl ? new JsonLinesOutput(Console.Out) : null;
                    using var terminal = new OneShotTerminal(jsonLines: jsonLines);
                    Repl repl;
                    using (var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    using (terminal.RegisterTurnCancellation(startupCts))
                    {
                        repl = await Repl.CreateAsync(request.ProjectRoot, settings, resumeProfile, terminal, new ReplOptions { ClientFactory = ClientFactoryOverride, ProfileName = profileName, InitialMode = oneShotMode, DeferRepoMap = true, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, JsonLines = jsonLines }, cancellationToken: startupCts.Token).ConfigureAwait(false);

                        if (!await repl.ResumeAsync(request.ResumeId, request.ProfileName, oneShotMode, cancellationToken: startupCts.Token).ConfigureAwait(false))
                        {
                            await repl.DisposeAsync().ConfigureAwait(false);
                            return 2;
                        }
                    }

                    await using (repl)
                    {
                        return await repl.RunOneShotAsync(prompt, cancellationToken).ConfigureAwait(false);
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
                    Repl repl;
                    using (var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    using (terminal.RegisterTurnCancellation(startupCts))
                    {
                        repl = await Repl.CreateAsync(request.ProjectRoot, settings, effectiveProfile, terminal, new ReplOptions { ClientFactory = ClientFactoryOverride, ProfileName = profileName, InitialMode = oneShotMode, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, ChatGptSignIn = signIn, JsonLines = jsonLines }, cancellationToken: startupCts.Token).ConfigureAwait(false);
                    }

                    await using (repl)
                    {
                        return await repl.RunOneShotAsync(prompt, cancellationToken).ConfigureAwait(false);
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
                ITerminal terminal = CreateInteractiveTerminal();
                using var terminalScope = terminal as IDisposable;
                signInSession.Write = terminal.WriteError;
                Repl repl;
                using (var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                using (terminal.RegisterTurnCancellation(startupCts))
                {
                    // The prompt shows before the repository map and catalogs exist; the first turn waits for them.
                    repl = await Repl.CreateAsync(request.ProjectRoot, settings, effectiveProfile, terminal, new ReplOptions { ClientFactory = ClientFactoryOverride, RepoMapFactory = RepoMapFactoryOverride, ProfileName = profileName, InitialMode = request.Mode ?? AgentMode.Ask, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts, ChatGptSignIn = signIn, BackgroundLoad = true }, cancellationToken: startupCts.Token).ConfigureAwait(false);
                }

                await using (repl)
                {
                    return await repl.RunAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            // Resume validation runs before the REPL (and even without one) so that its errors exit 2.
            // Until the resumed session is bound, the REPL holds a placeholder profile; Resume picks the real one.
            Profile initialProfile = request.Profile
                ?? settings.Profiles?.GetValueOrDefault(profileName)
                ?? new Profile();
            ITerminal resumeTerminal = CreateInteractiveTerminal();
            using var resumeTerminalScope = resumeTerminal as IDisposable;
            Repl resumeRepl;
            using (var resumeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (resumeTerminal.RegisterTurnCancellation(resumeCts))
            {
                resumeRepl = await Repl.CreateAsync(request.ProjectRoot, settings, initialProfile, resumeTerminal, new ReplOptions { ClientFactory = ClientFactoryOverride, ProfileName = profileName, DeferRepoMap = true, DiagnosticsBuffer = request.DiagnosticsBuffer, Prompts = prompts }, cancellationToken: resumeCts.Token).ConfigureAwait(false);

                // An explicit --mode wins; otherwise the latest recorded mode is restored.
                if (!await resumeRepl.ResumeAsync(request.ResumeId, request.ProfileName, request.Mode, cancellationToken: resumeCts.Token).ConfigureAwait(false))
                {
                    await resumeRepl.DisposeAsync().ConfigureAwait(false);
                    return 2;
                }
            }

            await using (resumeRepl)
            {
                if (!CanRunInteractive())
                {
                    return 0;
                }

                return await resumeRepl.RunAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
    }
}
