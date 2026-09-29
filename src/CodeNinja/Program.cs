using System.Runtime.InteropServices;
using CodeNinja.Cli;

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

        var rootCommand = CommandLineBuilder.BuildRootCommand(projectRoot =>
        {
            Console.WriteLine($"CodeNinja initialized for repository: {projectRoot}");
        });

        return rootCommand.Parse(args).Invoke();
    }
}
