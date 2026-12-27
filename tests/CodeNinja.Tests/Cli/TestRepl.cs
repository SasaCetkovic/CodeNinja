using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Builds a <see cref="Repl"/> the way production does, through <see cref="ReplFactory"/>, resolved from one provider
/// the tests share. Tests that need a runner pass <see cref="ReplOptions.ResolveExecutable"/> for a fake script.
/// Don't contact the operator's Herdr or tmux pane; only see a pane when a test supplies its environment.
/// </summary>
internal static class TestRepl
{
    private static readonly ServiceProvider Services = new ServiceCollection()
        .AddCodeNinja()
        .AddOfflineDefaults()
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    /// <summary>The factory of the shared provider, with <see cref="Repl"/>'s creation signature.</summary>
    public static Task<Repl> CreateAsync(string projectRoot, Settings settings, Profile initialProfile, ITerminal terminal,
        ReplOptions? options = null, CancellationToken cancellationToken = default) =>
        Services.GetRequiredService<ReplFactory>()
            .CreateAsync(projectRoot, settings, initialProfile, terminal,
                (options ?? ReplOptions.Default) with
                {
                    HerdrEnvironment = options?.HerdrEnvironment ?? (_ => null),
                    TmuxEnvironment = options?.TmuxEnvironment ?? (_ => null)
                }, cancellationToken);
}

/// <summary>Both CLI entry points use these defaults before any explicit test doubles are registered.</summary>
internal static class OfflineServices
{
    public static IServiceCollection AddOfflineDefaults(this IServiceCollection services) => services
        .AddTransient<IExecutableResolver, NoExecutables>()
        .AddTransient<IChatClientFactory, OfflineClients>()
        .AddKeyedSingleton(CodeNinjaServices.JevHttpClient, (_, _) => new HttpClient(new NoNetwork()))
        .AddKeyedSingleton(CodeNinjaServices.ChatGptHttpClient, (_, _) => new HttpClient(new NoNetwork()))
        .AddSingleton(_ => new ChatGptLoginEnvironment { HttpHandler = new NoNetwork(), IsBrowserAvailable = () => false });

    // Exercise normal client construction and validation, but never send a provider request.
    private sealed class OfflineClients : IChatClientFactory
    {
        public IChatClient Create(Profile profile, ISet<string> sessionCallIds, ChatGptSignIn? chatGptSignIn) =>
            Repl.CreateDefaultClient(profile, sessionCallIds, new NoNetwork(), chatGptSignIn);
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected provider request. Inject a test client or handler.");
    }

    private sealed class NoExecutables : IExecutableResolver
    {
        public string? Resolve(string name) => null;
    }
}
