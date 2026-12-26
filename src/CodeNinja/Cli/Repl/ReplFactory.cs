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

// REPL creation is asynchronous and the caller owns disposal, so the container provides a factory.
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

    // The session stays linked to cancellationToken after startup. Canceling it also stops
    // background loading and file listing.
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
        var harness = HarnessPolicy.Resolve(settings, options.InitialMode);
        if (harness.ToolNames is not null || settings.Restricted)
        {
            // No custom tool name can select MCP. Don't launch hidden servers in the background.
            settings = settings with { Mcp = null };
        }
        if (settings.Restricted)
        {
            // Never replay previously trusted messages, pending hooks, handoffs or agent chat into a
            // restricted session (or vice versa). Resumes stay in the same trust partition.
            options = options with
            {
                SessionFolder = SessionPaths.GetSessionFolder(projectRoot) + ".restricted",
                BackgroundLoad = false,
                RepoMap = CodeIntel.RepoMapSnapshot.Empty
            };
        }

        Repl.RejectBothClientFactories(options);
        cancellationToken.ThrowIfCancellationRequested();

        var logContext = options.LogContext ?? new SessionLogContext();
        using var logScope = logger.BeginScope(logContext);

        // Don't make the interactive prompt wait for MCP servers.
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

            var snapshot = harness.MapTokens == 0 ? CodeIntel.RepoMapSnapshot.Empty : options.RepoMap;
            Exception? repoMapFailure = null;
            var sessionFolder = options.SessionFolder ?? SessionPaths.GetSessionFolder(projectRoot);
            if (snapshot is null && !options.DeferRepoMap && !options.BackgroundLoad)
            {
                var sensitiveFiles = SensitiveFiles.FromSettings(projectRoot, settings);
                var mapFactory = options.RepoMapFactory ?? ((root, budget, token) => repoMapSource.BuildAsync(root, budget, sensitiveFiles, sessionFolder, token));
                (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(
                    mapFactory,
                    projectRoot,
                    harness.MapTokens,
                    terminal,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Capture the /diff baseline before the session file can appear in it. A resume reuses
            // the original baseline, and a background load captures its own.
            var baselineTree = settings.Restricted || options.DeferRepoMap || options.BackgroundLoad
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
                new Repl.AsyncStartup(harness, repoMapFailure, ownsConnections, baselineTree, OwnsLogContext: options.LogContext is null, connectLater));
        }
        catch (Exception ex)
        {
            if (ownsConnections && connections is not null)
            {
                await Repl.ReleaseConnectionsAfterFailureAsync(connections, ex, cancellationToken);
            }

            // A supplied log context still belongs to the caller.
            if (options.LogContext is null)
            {
                logContext.Dispose();
            }

            throw;
        }

        // Cancellation during construction leaves the REPL's linked lifetime token canceled.
        if (!cancellationToken.IsCancellationRequested)
        {
            return repl;
        }

        await repl.DisposeAsync();
        cancellationToken.ThrowIfCancellationRequested();

        return repl;
    }
}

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
