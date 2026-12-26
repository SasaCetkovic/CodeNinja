namespace CodeNinja.Cli;

public class ProjectRootResolver
{
    public ProjectRootResolver(IProcessRunner processRunner) => ArgumentNullException.ThrowIfNull(processRunner);

    public Task<string> ResolveProjectRootAsync(string? currentWorkingDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var envRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        var cwd = currentWorkingDirectory ?? (!string.IsNullOrEmpty(envRoot) ? envRoot : Directory.GetCurrentDirectory());
        var root = ProjectTrust.Canonical(cwd);

        // Neither git nor its config is trusted yet. A .git file (worktrees/submodules) marks a
        // boundary, not a pointer to a project whose trust or instructions should be inherited.
        for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
        {
            if (Path.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return Task.FromResult(dir.FullName);
            }
        }

        // Keep plain directories' absolute tool and display paths. Trust and session identity
        // are always computed separately from the physical path.
        return Task.FromResult(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)));
    }
}
