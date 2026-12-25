using CodeNinja.CodeIntel;

namespace CodeNinja.Cli;

internal interface IRepoMapSource
{
    Task<RepoMapSnapshot> BuildAsync(string projectRoot, int tokenBudget, CancellationToken cancellationToken);

    Task<RepoMapSnapshot> BuildAsync(
        string projectRoot,
        int tokenBudget,
        SensitiveFiles? sensitiveFiles,
        string? sessionFolder,
        CancellationToken cancellationToken)
    {
        return BuildAsync(projectRoot, tokenBudget, cancellationToken);
    }
}

internal sealed class RepositoryRepoMapSource : IRepoMapSource
{
    public Task<RepoMapSnapshot> BuildAsync(string projectRoot, int tokenBudget, CancellationToken cancellationToken)
    {
        return RepoMapHelper.BuildAsync(projectRoot, tokenBudget, cancellationToken);
    }

    public Task<RepoMapSnapshot> BuildAsync(
        string projectRoot,
        int tokenBudget,
        SensitiveFiles? sensitiveFiles,
        string? sessionFolder,
        CancellationToken cancellationToken)
    {
        return RepoMapHelper.BuildAsync(projectRoot, tokenBudget, cancellationToken, sensitiveFiles, sessionFolder);
    }
}
