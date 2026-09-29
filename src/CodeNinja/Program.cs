using System.Runtime.InteropServices;
using CodeNinja.Cli;
using CodeNinja.Config;

namespace CodeNinja;

public class Program
{
    public static int Main(string[] args)
    {
        // Check Windows first: v1 supports Linux and macOS only (NFR1, AD-17)
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Console.Error.WriteLine("CodeNinja v1 supports Linux and macOS only. On Windows, please use WSL (Windows Subsystem for Linux).");
            return 2;
        }

        // Check if this is a standalone version request
        bool isVersionRequest = args.Length == 1 && (args[0] == "--version" || args[0] == "-v");

        // If not a version request, check prerequisites at startup
        if (!isVersionRequest)
        {
            var envChecker = new EnvironmentChecker();
            var checkResult = envChecker.CheckEnvironment();
            if (!checkResult.Success)
            {
                Console.Error.WriteLine(checkResult.ErrorMessage);
                return checkResult.ExitCode;
            }
        }

        var rootCommand = CommandLineBuilder.BuildRootCommand(Run);

        try
        {
            return rootCommand.Parse(args).Invoke();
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
        catch (Exception ex) when (ex.InnerException is SettingsValidationException || ex.InnerException is UnsetEnvironmentVariableException)
        {
            Console.Error.WriteLine(ex.InnerException.Message);
            return 2;
        }
    }

    private static int Run(CliRequest request)
    {
        Console.WriteLine($"CodeNinja initialized for repository: {request.ProjectRoot}");

        var settings = request.Settings;
        string profileName = request.ProfileName ?? settings.DefaultProfile ?? BuiltInProfiles.Glm53;

        if (!request.Resume)
        {
            // In non-interactive environments (such as unit tests redirecting stdout), do not start REPL
            if (Console.IsOutputRedirected)
            {
                return 0;
            }

            Profile effectiveProfile = request.Profile ?? ProfileResolver.ResolveProfile(settings, profileName);
            using var terminal = new ConsoleTerminal();
            using var repl = new Repl(request.ProjectRoot, settings, effectiveProfile, terminal, profileName: profileName);
            return repl.RunAsync().GetAwaiter().GetResult();
        }

        // Resume validation runs before the REPL (and even without one) so that its errors exit 2.
        // Until the resumed session is bound, the REPL holds a placeholder profile; Resume picks the real one.
        Profile initialProfile = request.Profile
            ?? settings.Profiles?.GetValueOrDefault(profileName)
            ?? new Profile();
        using var resumeTerminal = new ConsoleTerminal();
        using (var repl = new Repl(request.ProjectRoot, settings, initialProfile, resumeTerminal, profileName: profileName))
        {
            if (!repl.Resume(request.ResumeId, request.ProfileName))
            {
                return 2;
            }

            if (Console.IsOutputRedirected)
            {
                return 0;
            }

            return repl.RunAsync().GetAwaiter().GetResult();
        }
    }
}
