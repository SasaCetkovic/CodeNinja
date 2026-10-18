using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     Builds a <see cref="Repl" /> with the process's services: the provider-client factory, the ChatGPT sign-in
///     factory, the runner lookup, the hook process executor, the repository map source, the display-read budget, the
///     Jev <see cref="HttpClient" /> and the logger factory every session's diagnostics forward to. A REPL is built
///     asynchronously and owns disposables, so it is never resolved from the container: the caller owns the result and
///     disposes it with <c>await using</c>. A <see cref="ReplOptions" /> member that is set wins over the service it
///     stands for.
/// </summary>
internal sealed class ReplFactory(
    IChatClientFactory clientFactory,
    ChatGptSignInFactory signInFactory,
    IExecutableResolver executableResolver,
    IHookProcessExecutor hookExecutor,
    IRepoMapSource repoMapSource,
    DisplayReadBudget displayReads,
    [FromKeyedServices(CodeNinjaServices.JevHttpClient)] HttpClient jevHttpClient,
    ILoggerFactory loggerFactory)
{
    private readonly ReplServices _services = new(
        clientFactory,
        signInFactory,
        executableResolver,
        hookExecutor,
        repoMapSource,
        displayReads,
        jevHttpClient,
        loggerFactory);

    /// <summary>
    ///     Creates a <see cref="Repl" /> through <see cref="Repl.CreateAsync" />; see there for what it connects and builds.
    /// </summary>
    /// <param name="options">The optional parts; <see cref="ReplOptions.Default" /> when null.</param>
    /// <param name="cancellationToken">
    ///     Cancels the startup; the REPL's session-lifetime token stays linked to it, so cancelling it later also stops the
    ///     background load and the file listing.
    /// </param>
    public Task<Repl> CreateAsync(
        string projectRoot,
        Settings settings,
        Profile initialProfile,
        ITerminal terminal,
        ReplOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return Repl.CreateAsync(_services, projectRoot, settings, initialProfile, terminal, options, cancellationToken);
    }
}

/// <summary>The process's services a <see cref="Repl" /> is built with (<see cref="ReplFactory" />).</summary>
internal sealed record ReplServices(
    IChatClientFactory ClientFactory,
    ChatGptSignInFactory SignInFactory,
    IExecutableResolver ExecutableResolver,
    IHookProcessExecutor HookExecutor,
    IRepoMapSource RepoMapSource,
    DisplayReadBudget DisplayReads,
    HttpClient JevHttpClient,
    ILoggerFactory LoggerFactory);
