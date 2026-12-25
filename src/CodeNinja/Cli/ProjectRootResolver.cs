namespace CodeNinja.Cli;

public class ProjectRootResolver(IProcessRunner processRunner)
{
    private readonly IProcessRunner _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));

    public async Task<string> ResolveProjectRootAsync(string? currentWorkingDirectory, CancellationToken cancellationToken)
    {
        var envRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        var cwd = currentWorkingDirectory ?? (!string.IsNullOrEmpty(envRoot) ? envRoot : Directory.GetCurrentDirectory());

        if (ExecutablePaths.Find(ExecutablePaths.Git) is not { } git)
        {
            return Path.GetFullPath(cwd);
        }

        var result = await _processRunner.RunAsync(git, "rev-parse --show-toplevel", cwd, cancellationToken);
        if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            var gitRoot = result.StandardOutput.Trim();

            if (Directory.Exists(gitRoot))
            {
                return Path.GetFullPath(gitRoot);
            }
        }

        return Path.GetFullPath(cwd);
    }
}
