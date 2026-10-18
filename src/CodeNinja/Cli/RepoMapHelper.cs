using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Search;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>A repository map as <c>BuildOrFallbackAsync</c> gives it: the map built, or the empty map and the failure that replaced it.</summary>
public sealed record RepoMapResult(RepoMapSnapshot Snapshot, Exception? Failure);

/// <summary>
///     Encapsulates repository map discovery, construction, and error fallback.
/// </summary>
public static class RepoMapHelper
{
    /// <summary>
    ///     CLI composition keeps the ignore-respecting walker outside CodeIntel and Session. Unrelated traversal
    ///     errors and unreadable files are skipped; a hard failure (e.g. a missing root) throws.
    /// </summary>
    public static async Task<RepoMapSnapshot> BuildAsync(string projectRoot, int tokenBudget, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projectRoot);
        cancellationToken.ThrowIfCancellationRequested();

        if (tokenBudget <= 0)
        {
            return RepoMapSnapshot.Empty;
        }

        var root = Path.GetFullPath(projectRoot);
        var files = await RepositoryFiles.DiscoverAsync(root, null, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        return await new RepoMapBuilder().BuildAsync(root, files, tokenBudget, cancellationToken);
    }

    /// <summary>
    ///     Runs the map factory; any non-cancellation failure prints one warning and yields an empty map.
    ///     The failure is returned so the caller can log it once a diagnostics log exists.
    /// </summary>
    public static async Task<RepoMapResult> BuildOrFallbackAsync(
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory,
        string projectRoot,
        int tokenBudget,
        Action<string> writeError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projectRoot);
        ArgumentNullException.ThrowIfNull(writeError);
        cancellationToken.ThrowIfCancellationRequested();
        factory ??= BuildAsync;
        try
        {
            var snapshot = await factory(projectRoot, tokenBudget, cancellationToken);

            return new RepoMapResult(snapshot ?? RepoMapSnapshot.Empty, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            writeError($"warning: repository map unavailable ({ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}); continuing without it");

            return new RepoMapResult(RepoMapSnapshot.Empty, ex);
        }
    }

    public static Task<RepoMapResult> BuildOrFallbackAsync(
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory,
        string projectRoot,
        int tokenBudget,
        ITerminal terminal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(terminal);

        return BuildOrFallbackAsync(factory, projectRoot, tokenBudget, terminal.WriteError, cancellationToken);
    }

    /// <summary>Logs <paramref name="failure" />, the map build's, as the session's <c>repoMapFailed</c> event.</summary>
    public static void WriteRepoMapFailure(ILogger logger, Exception failure)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(failure);
        logger.RepoMapFailed(failure.GetType().FullName, failure.Message);
    }
}
