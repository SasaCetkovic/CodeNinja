namespace CodeNinja.Cli;

public class ProjectRootResolver
{
    private readonly IProcessRunner _processRunner;

    public ProjectRootResolver(IProcessRunner? processRunner = null)
    {
        _processRunner = processRunner ?? new DefaultProcessRunner();
    }

    public string ResolveProjectRoot(string? currentWorkingDirectory = null)
    {
        string? envRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        var cwd = currentWorkingDirectory ?? (!string.IsNullOrEmpty(envRoot) ? envRoot : Directory.GetCurrentDirectory());

        var result = _processRunner.Run("git", "rev-parse --show-toplevel", cwd);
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
