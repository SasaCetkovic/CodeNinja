using CodeNinja.Agents;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Mcp;
using CodeNinja.Providers;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     The composition root's one registration. <see cref="Program" /> builds the provider from it with scope validation on,
///     and tests replace a registration by adding their own after it (the last one wins). Runtime data (settings, profile,
///     session, and everything built from them) is never registered: its owner builds it, through a registered factory
///     whose <c>Create</c> takes that data when the object logs, so its logger comes from the container.
/// </summary>
public static class CodeNinjaServices
{
    /// <summary>The key of the <see cref="HttpClient" /> every Jev request goes through.</summary>
    public const string JevHttpClient = "jev";

    /// <summary>The key of the <see cref="HttpClient" /> ChatGPT token refreshes go through.</summary>
    public const string ChatGptHttpClient = "chatgpt";

    public static IServiceCollection AddCodeNinja(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The one logger factory: the session diagnostics log and the operator log file (CodeNinjaLogging). Loggers reach
        // classes only through their constructors; a log scope says which session a line belongs to.
        services.AddLogging(builder => builder.AddCodeNinjaLogging());

        // Singleton: shared mutable state, or a pooled resource the container disposes at shutdown.
        services.AddSingleton(TimeProvider.System);
        services.AddKeyedSingleton(JevHttpClient, (_, _) => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
        services.AddKeyedSingleton(ChatGptHttpClient, (_, _) =>
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = TimeSpan.FromSeconds(60)
            });
        services.AddSingleton<DisplayReadBudget>();
        services.AddSingleton(provider => new ChatGptLoginEnvironment { Time = provider.GetRequiredService<TimeProvider>() });

        // Scoped: the state of one command invocation, which runs in its own scope (CommandScopes).
        services.AddScoped<SessionSignIn>();

        // Transient: stateless services and factories, which are cheap and hold only singletons.
        services.AddTransient<IStandardStreams, ConsoleStreams>();
        services.AddTransient<IProcessRunner, DefaultProcessRunner>();
        services.AddTransient<ProjectRootResolver>();
        services.AddTransient<EnvironmentChecker>();
        services.AddTransient<IExecutableResolver, PathExecutableResolver>();
        services.AddTransient<IHookProcessExecutor, DefaultHookProcessExecutor>();
        services.AddTransient<SettingsLoader>();
        services.AddTransient<McpConnector>();
        services.AddTransient<HookRunnerFactory>();
        services.AddTransient<ToolInvokerFactory>();
        services.AddTransient<ProviderPipelineFactory>();
        services.AddTransient<SkillActivationFactory>();
        services.AddTransient<SkillDiscovery>();
        services.AddTransient<AgentTypeDiscovery>();
        // Jev is the one decision engine today; the points and their services see only Decisions.
        services.AddTransient<IDecisionEngineFactory>(provider =>
            new JevEngineFactory(provider.GetRequiredKeyedService<HttpClient>(JevHttpClient), provider.GetRequiredService<TimeProvider>()));
        services.AddTransient<DecisionRunnerFactory>();
        services.AddTransient<IChatClientFactory, ProtocolChatClientFactory>();
        services.AddTransient<ChatGptSignInFactory>();
        services.AddTransient<IRepoMapSource, RepositoryRepoMapSource>();
        services.AddTransient<ITerminalFactory, TerminalFactory>();
        services.AddTransient<ReplFactory>();
        services.AddTransient<CommandScopes>();
        services.AddTransient<CommandLineBuilder>();
        services.AddTransient<LoginCommand>();
        services.AddTransient<McpCommand>();
        services.AddTransient<PromptCommand>();
        services.AddTransient<SessionCommand>();

        return services;
    }
}
