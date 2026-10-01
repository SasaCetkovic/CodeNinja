using System.Runtime.InteropServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja;

public class Program
{
    public static Func<Profile, IChatClient>? ClientFactoryOverride { get; set; }
    public static Func<bool>? IsInputRedirectedOverride { get; set; }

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

    private static bool IsInputRedirected() =>
        IsInputRedirectedOverride?.Invoke() ?? (Console.IsInputRedirected || Console.In is StringReader);

    private static ITerminal CreateInteractiveTerminal() =>
        TerminalFactoryOverride?.Invoke() ?? new ConsoleTerminal();

    /// <summary>
    /// Whether the REPL can run: an attached terminal override counts as interactive; otherwise stdout must not be redirected.
    /// </summary>
    private static bool CanRunInteractive() =>
        TerminalFactoryOverride != null || !Console.IsOutputRedirected;

    public static int Main(string[] args)
    {
        // Check Windows first: v1 supports Linux and macOS only (NFR1, AD-17)
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Console.Error.WriteLine("CodeNinja v1 supports Linux and macOS only. On Windows, please use WSL (Windows Subsystem for Linux).");
            return 2;
        }

        var rootCommand = CommandLineBuilder.BuildRootCommand(Run);

        try
        {
            return CommandLineBuilder.ParseAndInvoke(rootCommand, args);
        }
        catch (SettingsValidationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (UnsetEnvironmentVariableException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (KeyNotFoundException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex.InnerException is SettingsValidationException || ex.InnerException is UnsetEnvironmentVariableException || ex.InnerException is KeyNotFoundException)
        {
            Console.Error.WriteLine(ex.InnerException.Message);
            return 2;
        }
    }

    private static int Run(CliRequest request)
    {
        // Only session commands need the runtime tools; help, version and profile listing never reach here.
        var envChecker = EnvironmentCheckerFactoryOverride?.Invoke() ?? new EnvironmentChecker();
        var checkResult = envChecker.CheckEnvironment();
        if (!checkResult.Success)
        {
            Console.Error.WriteLine(checkResult.ErrorMessage);
            return checkResult.ExitCode;
        }

        var settings = request.Settings;
        string profileName = request.ProfileName ?? settings.DefaultProfile ?? BuiltInProfiles.Glm53;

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

        if (isOneShot)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                Console.Error.WriteLine("Prompt cannot be empty.");
                return 2;
            }

            // One-shot runs always use --mode or its default ask, also when resuming (AD-14).
            AgentMode oneShotMode = request.Mode ?? AgentMode.Ask;

            Console.Error.WriteLine($"CodeNinja initialized for repository: {request.ProjectRoot}");

            if (request.Resume)
            {
                Profile resumeProfile = request.Profile
                    ?? settings.Profiles?.GetValueOrDefault(profileName)
                    ?? new Profile();
                using var terminal = new OneShotTerminal();
                using var repl = new Repl(request.ProjectRoot, settings, resumeProfile, terminal, clientFactory: ClientFactoryOverride, profileName: profileName, initialMode: oneShotMode, deferRepoMap: true, diagnosticsBuffer: request.DiagnosticsBuffer);

                if (!repl.Resume(request.ResumeId, request.ProfileName, oneShotMode))
                {
                    return 2;
                }

                return repl.RunOneShotAsync(prompt).GetAwaiter().GetResult();
            }
            else
            {
                Profile effectiveProfile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
                using var terminal = new OneShotTerminal();
                using var repl = new Repl(request.ProjectRoot, settings, effectiveProfile, terminal, clientFactory: ClientFactoryOverride, profileName: profileName, initialMode: oneShotMode, diagnosticsBuffer: request.DiagnosticsBuffer);

                return repl.RunOneShotAsync(prompt).GetAwaiter().GetResult();
            }
        }

        // Interactive / resume path
        Console.WriteLine($"CodeNinja initialized for repository: {request.ProjectRoot}");

        if (!request.Resume)
        {
            // In non-interactive environments (such as unit tests redirecting stdout), do not start REPL
            if (!CanRunInteractive())
            {
                return 0;
            }

            Profile effectiveProfile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
            ITerminal terminal = CreateInteractiveTerminal();
            using var terminalScope = terminal as IDisposable;
            using var repl = new Repl(request.ProjectRoot, settings, effectiveProfile, terminal, clientFactory: ClientFactoryOverride, profileName: profileName, initialMode: request.Mode ?? AgentMode.Ask, diagnosticsBuffer: request.DiagnosticsBuffer);
            return repl.RunAsync().GetAwaiter().GetResult();
        }

        // Resume validation runs before the REPL (and even without one) so that its errors exit 2.
        // Until the resumed session is bound, the REPL holds a placeholder profile; Resume picks the real one.
        Profile initialProfile = request.Profile
            ?? settings.Profiles?.GetValueOrDefault(profileName)
            ?? new Profile();
        ITerminal resumeTerminal = CreateInteractiveTerminal();
        using var resumeTerminalScope = resumeTerminal as IDisposable;
        using (var repl = new Repl(request.ProjectRoot, settings, initialProfile, resumeTerminal, clientFactory: ClientFactoryOverride, profileName: profileName, deferRepoMap: true, diagnosticsBuffer: request.DiagnosticsBuffer))
        {
            // An explicit --mode wins; otherwise the latest recorded mode is restored.
            if (!repl.Resume(request.ResumeId, request.ProfileName, request.Mode))
            {
                return 2;
            }

            if (!CanRunInteractive())
            {
                return 0;
            }

            return repl.RunAsync().GetAwaiter().GetResult();
        }
    }
}
