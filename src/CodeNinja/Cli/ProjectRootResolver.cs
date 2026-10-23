namespace CodeNinja.Cli;

/// <summary>Finds the project root, probing git through <paramref name="processRunner" />.</summary>
public class ProjectRootResolver(IProcessRunner processRunner)
{
    private readonly IProcessRunner _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));

    /// <summary>
    ///     The project root: <c>git rev-parse --show-toplevel</c> run in <paramref name="currentWorkingDirectory" />
    ///     (else <c>CODENINJA_PROJECT_ROOT</c>, else the current directory), or that directory itself outside a repository
    ///     or without git in a folder of <c>PATH</c> (<see cref="ExecutablePaths" />).
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was canceled.</exception>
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
