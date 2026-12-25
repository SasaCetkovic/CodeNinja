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
///     Pass runtime data to factories so the container can supply loggers without owning settings, profiles or sessions.
/// </summary>
public static class CodeNinjaServices
{
    public const string JevHttpClient = "jev";

    public const string ChatGptHttpClient = "chatgpt";

    public static IServiceCollection AddCodeNinja(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddLogging(builder => builder.AddCodeNinjaLogging());

        services.AddSingleton(TimeProvider.System);
        services.AddKeyedSingleton(JevHttpClient, (_, _) => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
        services.AddKeyedSingleton(ChatGptHttpClient, (_, _) =>
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = TimeSpan.FromSeconds(60)
            });
        services.AddSingleton<DisplayReadBudget>();
        services.AddSingleton(provider => new ChatGptLoginEnvironment { Time = provider.GetRequiredService<TimeProvider>() });

        services.AddScoped<SessionSignIn>();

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
        // Keep decision points independent of Jev.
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
