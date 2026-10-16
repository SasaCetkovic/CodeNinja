using CodeNinja.CodeIntel;

namespace CodeNinja.Cli;

/// <summary>Builds a project's repository map within a token budget.</summary>
internal interface IRepoMapSource
{
    Task<RepoMapSnapshot> BuildAsync(string projectRoot, int tokenBudget, CancellationToken cancellationToken);
}

/// <summary>The map of the repository's ignore-respecting files (<see cref="RepoMapHelper.BuildAsync" />).</summary>
internal sealed class RepositoryRepoMapSource : IRepoMapSource
{
    public Task<RepoMapSnapshot> BuildAsync(string projectRoot, int tokenBudget, CancellationToken cancellationToken)
    {
        return RepoMapHelper.BuildAsync(projectRoot, tokenBudget, cancellationToken);
    }
}
