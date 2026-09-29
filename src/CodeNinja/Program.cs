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

        var rootCommand = CommandLineBuilder.BuildRootCommand((projectRoot, settings, profile) =>
        {
            Console.WriteLine($"CodeNinja initialized for repository: {projectRoot}");

            // In non-interactive environments (such as unit tests redirecting stdout), do not start REPL
            if (Console.IsOutputRedirected)
            {
                return;
            }

            Profile effectiveProfile = profile ?? ProfileResolver.ResolveProfile(settings, settings.DefaultProfile ?? BuiltInProfiles.Glm53);
            var terminal = new ConsoleTerminal();
            var repl = new Repl(projectRoot, settings, effectiveProfile, terminal);
            repl.RunAsync().GetAwaiter().GetResult();
        });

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
}
