using CodeNinja.Agents;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Mcp;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     Builds a <see cref="Repl" /> with the process's services: the provider-client factory, the ChatGPT sign-in
///     factory, the runner lookup, the repository map source, the services and factories of everything that logs (hook
///     runners, tool invokers, decision runners, provider decorators, skill activations, agent and skill discovery), the MCP
///     connector, and the REPL's own logger. A REPL is built asynchronously and owns
///     disposables, so it is never resolved from the container: the caller owns the result and disposes it with
///     <c>await using</c>. A <see cref="ReplOptions" /> member that is set wins over the service it stands for.
/// </summary>
internal sealed class ReplFactory(
    IChatClientFactory clientFactory,
    ChatGptSignInFactory signInFactory,
    IExecutableResolver executableResolver,
    IRepoMapSource repoMapSource,
    HookRunnerFactory hookRunners,
    ToolInvokerFactory toolInvokers,
    DecisionRunnerFactory decisions,
    ProviderPipelineFactory providerPipelines,
    SkillActivationFactory skillActivations,
    SkillDiscovery skillDiscovery,
    AgentTypeDiscovery agentDiscovery,
    McpConnector mcpConnector,
    ILogger<Repl> logger)
{
    private readonly ReplServices _services = new(
        clientFactory,
        signInFactory,
        executableResolver,
        repoMapSource,
        hookRunners,
        toolInvokers,
        decisions,
        providerPipelines,
        skillActivations,
        skillDiscovery,
        agentDiscovery);

    /// <summary>
    ///     Creates a <see cref="Repl" />, the only way to build one: connects the MCP servers (unless
    ///     <see cref="ReplOptions.McpConnections" /> are given, or the start loads in the background, whose REPL connects
    ///     them in that load), builds the repository map and captures the new session's <c>/diff</c> baseline (unless the
    ///     start defers the map or loads it in the background), all without blocking, then composes the tools and the
    ///     session. For example, null <see cref="ReplOptions.Prompts" /> means the
    ///     shipped prompt text only. The caller disposes the REPL with <c>await using</c>. It all runs in the log scope of the
    ///     REPL's root <see cref="SessionLogContext" /> (<see cref="ReplOptions.LogContext" />, or a new one), which the MCP
    ///     servers' stderr readers and the background load keep. A context made here is the REPL's, which disposes it; a
    ///     given one stays its owner's.
    /// </summary>
    /// <param name="options">The optional parts; <see cref="ReplOptions.Default" /> when null.</param>
    /// <param name="cancellationToken">
    ///     Cancels the startup; the REPL's session-lifetime token stays linked to it, so cancelling it later also stops the
    ///     background load and the file listing.
    /// </param>
    public async Task<Repl> CreateAsync(
        string projectRoot,
        Settings settings,
        Profile initialProfile,
        ITerminal terminal,
        ReplOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(initialProfile);
        ArgumentNullException.ThrowIfNull(terminal);
        options ??= ReplOptions.Default;
        Repl.RejectBothClientFactories(options);
        cancellationToken.ThrowIfCancellationRequested();

        var logContext = options.LogContext ?? new SessionLogContext();
        using var logScope = logger.BeginScope(logContext);

        // The REPL owns, and releases, only the connections made here, or by itself: an interactive new session with servers
        // connects them in the background, so its prompt does not wait for them.
        var ownsConnections = options.McpConnections is null;
        Func<Action<string>, CancellationToken, Task<McpConnections>>? connectLater =
            ownsConnections && options.BackgroundLoad && settings.Mcp?.Servers is { Count: > 0 }
                ? (warning, token) => mcpConnector.ConnectAsync(projectRoot, settings.Mcp, warning, token)
                : null;
        var connections = options.McpConnections ?? (connectLater is null
            ? await mcpConnector.ConnectAsync(projectRoot, settings.Mcp, terminal.WriteError, cancellationToken)
            : null);

        Repl repl;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var snapshot = options.RepoMap;
            Exception? repoMapFailure = null;
            var sessionFolder = options.SessionFolder ?? SessionPaths.GetSessionFolder(projectRoot);
            if (snapshot is null && !options.DeferRepoMap && !options.BackgroundLoad)
            {
                var sensitiveFiles = SensitiveFiles.FromSettings(projectRoot, settings);
                var mapFactory = options.RepoMapFactory ?? ((root, budget, token) => repoMapSource.BuildAsync(root, budget, sensitiveFiles, sessionFolder, token));
                (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(
                    mapFactory,
                    projectRoot,
                    settings.CodeIntel?.RepoMapTokens ?? 4096,
                    terminal,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // A new session's /diff baseline, before anything can create its file. A deferred start has none yet: a
            // resume adopts the resumed session's, and a background load captures it before adoption.
            var baselineTree = options.DeferRepoMap || options.BackgroundLoad
                ? null
                : await Repl.CaptureBaselineAsync(projectRoot, sessionFolder, terminal, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            repl = new Repl(
                _services,
                logger,
                projectRoot,
                settings,
                initialProfile,
                terminal,
                options with { RepoMap = snapshot, LogContext = logContext, McpConnections = connections },
                cancellationToken,
                new Repl.AsyncStartup(repoMapFailure, ownsConnections, baselineTree, OwnsLogContext: options.LogContext is null, connectLater));
        }
        catch (Exception ex)
        {
            if (ownsConnections && connections is not null)
            {
                await Repl.ReleaseConnectionsAfterFailureAsync(connections, ex, cancellationToken);
            }

            // A context made here belongs to the REPL that was not made; a given one stays its owner's.
            if (options.LogContext is null)
            {
                logContext.Dispose();
            }

            throw;
        }

        // Canceled while the REPL was being composed: its lifetime is over before it began, so it is no session to run.
        if (!cancellationToken.IsCancellationRequested)
        {
            return repl;
        }

        await repl.DisposeAsync();
        cancellationToken.ThrowIfCancellationRequested();

        return repl;
    }
}

/// <summary>The process's services a <see cref="Repl" /> is built with (<see cref="ReplFactory" />).</summary>
internal sealed record ReplServices(
    IChatClientFactory ClientFactory,
    ChatGptSignInFactory SignInFactory,
    IExecutableResolver ExecutableResolver,
    IRepoMapSource RepoMapSource,
    HookRunnerFactory HookRunners,
    ToolInvokerFactory ToolInvokers,
    DecisionRunnerFactory Decisions,
    ProviderPipelineFactory ProviderPipelines,
    SkillActivationFactory SkillActivations,
    SkillDiscovery SkillDiscovery,
    AgentTypeDiscovery AgentDiscovery);
