using CodeNinja.Agents;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Mcp;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Pins the composition root, <see cref="CodeNinjaServices.AddCodeNinja"/>: it builds with scope validation, each
/// registration has the lifetime its rule gives it, logging is added with exactly CodeNinja's two providers, a captive
/// <see cref="SessionSignIn"/> fails the build, a later registration wins, disposing the provider disposes the shared
/// <see cref="HttpClient"/>s, and runner discovery without a resolver finds nothing. It resolves the command line, so it
/// runs in the <c>SequentialCli</c> collection.
/// </summary>
[Collection("SequentialCli")]
public sealed class CodeNinjaServicesTests
{
    private static readonly ServiceProviderOptions Validated = new() { ValidateScopes = true, ValidateOnBuild = true };

    public static TheoryData<Type, object?, ServiceLifetime> Registrations => new()
    {
        { typeof(TimeProvider), null, ServiceLifetime.Singleton },
        { typeof(HttpClient), CodeNinjaServices.JevHttpClient, ServiceLifetime.Singleton },
        { typeof(HttpClient), CodeNinjaServices.ChatGptHttpClient, ServiceLifetime.Singleton },
        { typeof(DisplayReadBudget), null, ServiceLifetime.Singleton },
        { typeof(ChatGptLoginEnvironment), null, ServiceLifetime.Singleton },
        { typeof(SessionSignIn), null, ServiceLifetime.Scoped },
        { typeof(IStandardStreams), null, ServiceLifetime.Transient },
        { typeof(IProcessRunner), null, ServiceLifetime.Transient },
        { typeof(ProjectRootResolver), null, ServiceLifetime.Transient },
        { typeof(EnvironmentChecker), null, ServiceLifetime.Transient },
        { typeof(IExecutableResolver), null, ServiceLifetime.Transient },
        { typeof(IHookProcessExecutor), null, ServiceLifetime.Transient },
        { typeof(SettingsLoader), null, ServiceLifetime.Transient },
        { typeof(McpConnector), null, ServiceLifetime.Transient },
        { typeof(HookRunnerFactory), null, ServiceLifetime.Transient },
        { typeof(ToolInvokerFactory), null, ServiceLifetime.Transient },
        { typeof(JevDecisionsFactory), null, ServiceLifetime.Transient },
        { typeof(ProviderPipelineFactory), null, ServiceLifetime.Transient },
        { typeof(SkillActivationFactory), null, ServiceLifetime.Transient },
        { typeof(SkillDiscovery), null, ServiceLifetime.Transient },
        { typeof(AgentTypeDiscovery), null, ServiceLifetime.Transient },
        { typeof(IChatClientFactory), null, ServiceLifetime.Transient },
        { typeof(ChatGptSignInFactory), null, ServiceLifetime.Transient },
        { typeof(IRepoMapSource), null, ServiceLifetime.Transient },
        { typeof(ITerminalFactory), null, ServiceLifetime.Transient },
        { typeof(ReplFactory), null, ServiceLifetime.Transient },
        { typeof(CommandScopes), null, ServiceLifetime.Transient },
        { typeof(CommandLineBuilder), null, ServiceLifetime.Transient },
        { typeof(LoginCommand), null, ServiceLifetime.Transient },
        { typeof(McpCommand), null, ServiceLifetime.Transient },
        { typeof(PromptCommand), null, ServiceLifetime.Transient },
        { typeof(SessionCommand), null, ServiceLifetime.Transient },
    };

    [Theory]
    [MemberData(nameof(Registrations))]
    public void EachRegistration_HasTheLifetimeOfItsRule_AndResolvesInAScope(Type service, object? key, ServiceLifetime lifetime)
    {
        var services = new ServiceCollection().AddCodeNinja();

        var descriptor = Assert.Single(services, d => d.ServiceType == service && Equals(d.ServiceKey, key));
        Assert.Equal(lifetime, descriptor.Lifetime);

        using var provider = services.BuildServiceProvider(Validated);
        using var scope = provider.CreateScope();
        Assert.NotNull(key is null
            ? scope.ServiceProvider.GetRequiredService(service)
            : scope.ServiceProvider.GetRequiredKeyedService(service, key));
    }

    [Fact]
    public void AddCodeNinja_RegistersOnlyTheTable_AndLogging()
    {
        var services = new ServiceCollection().AddCodeNinja();

        Assert.Equal(Registrations.Count() + new ServiceCollection().AddLogging(builder => builder.AddCodeNinjaLogging()).Count, services.Count);
    }

    [Fact]
    public void Loggers_Resolve_FromOneFactory_WithTheSessionLogAndTheFileLog()
    {
        using var provider = new ServiceCollection().AddCodeNinja().BuildServiceProvider(Validated);
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILogger<CodeNinjaServicesTests>>());
        Assert.Same(provider.GetRequiredService<ILoggerFactory>(), scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        Assert.Equal([typeof(SessionLogProvider), typeof(FileLogProvider)], provider.GetServices<ILoggerProvider>().Select(p => p.GetType()));
        Assert.Same(provider.GetRequiredService<FileLogOptions>(), scope.ServiceProvider.GetRequiredService<FileLogOptions>());
    }

    [Fact]
    public void TheFileLogFilterRules_AreOneInstance_ForBothOptionsInterfaces_WhoseTokenChangesWhenSettingsApply()
    {
        using var provider = new ServiceCollection().AddCodeNinja().BuildServiceProvider(Validated);

        var configure = Assert.Single(provider.GetServices<IConfigureOptions<LoggerFilterOptions>>().OfType<FileLogFilterRules>());
        var source = Assert.Single(provider.GetServices<IOptionsChangeTokenSource<LoggerFilterOptions>>().OfType<FileLogFilterRules>());
        Assert.Same(configure, source);

        var token = source.GetChangeToken();
        provider.GetRequiredService<FileLogOptions>().Configure(null);
        Assert.True(token.HasChanged);
        Assert.False(source.GetChangeToken().HasChanged);
    }

    [Fact]
    public void AddingCodeNinjaLoggingTwice_AddsEachProviderOnce()
    {
        var services = new ServiceCollection().AddCodeNinja();
        services.AddLogging(builder => builder.AddCodeNinjaLogging());

        using var provider = services.BuildServiceProvider(Validated);

        Assert.Equal(2, provider.GetServices<ILoggerProvider>().Count());
    }

    [Fact]
    public async Task TheCommandLine_ResolvesInAScope_OfAValidatedProvider()
    {
        await using var provider = new ServiceCollection().AddCodeNinja().BuildServiceProvider(Validated);
        await using var scope = provider.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<CommandLineBuilder>().BuildRootCommand());
    }

    [Fact]
    public void ASessionScope_SharesItsSignIn_AndAnotherScopeHasItsOwn()
    {
        using var provider = new ServiceCollection().AddCodeNinja().BuildServiceProvider(Validated);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        Assert.Same(first.ServiceProvider.GetRequiredService<SessionSignIn>(), first.ServiceProvider.GetRequiredService<SessionSignIn>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<SessionSignIn>(), second.ServiceProvider.GetRequiredService<SessionSignIn>());
    }

    [Fact]
    public void ASingletonThatHoldsTheSessionSignIn_FailsTheBuild()
    {
        var services = new ServiceCollection().AddCodeNinja();
        services.AddSingleton<CaptiveSignIn>();

        var failure = Assert.Throws<AggregateException>(() => services.BuildServiceProvider(Validated));

        Assert.Contains(nameof(SessionSignIn), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheProductionResolver_LooksUpPath()
    {
        using var provider = new ServiceCollection().AddCodeNinja().BuildServiceProvider(Validated);

        Assert.IsType<PathExecutableResolver>(provider.GetRequiredService<IExecutableResolver>());
    }

    [Fact]
    public async Task EachRun_HasItsOwnScope_DisposedWhenTheRunReturns()
    {
        var services = new ServiceCollection().AddCodeNinja();
        services.AddScoped<DisposalProbe>();
        await using var provider = services.BuildServiceProvider(Validated);
        var scopes = provider.GetRequiredService<CommandScopes>();
        var signIns = new List<SessionSignIn>();
        DisposalProbe? probe = null;

        await scopes.RunAsync<SessionSignIn>(signIn =>
        {
            signIns.Add(signIn);
            return Task.FromResult(0);
        });
        await scopes.RunAsync<DisposalProbe>(resolved =>
        {
            probe = resolved;
            signIns.Add(resolved.SignIn);
            Assert.False(resolved.Disposed);
            return Task.FromResult(0);
        });

        Assert.NotSame(signIns[0], signIns[1]);
        Assert.True(probe!.Disposed);
    }

    [Fact]
    public void ALaterRegistration_Wins()
    {
        var services = new ServiceCollection().AddCodeNinja();
        services.AddTransient<IExecutableResolver, FakeResolver>();

        using var provider = services.BuildServiceProvider(Validated);

        Assert.IsType<FakeResolver>(provider.GetRequiredService<IExecutableResolver>());
    }

    [Fact]
    public async Task DisposingTheProvider_DisposesTheSharedHttpClients()
    {
        var provider = new ServiceCollection().AddCodeNinja().BuildServiceProvider(Validated);
        var jev = provider.GetRequiredKeyedService<HttpClient>(CodeNinjaServices.JevHttpClient);
        var chatGpt = provider.GetRequiredKeyedService<HttpClient>(CodeNinjaServices.ChatGptHttpClient);
        Assert.Equal(Timeout.InfiniteTimeSpan, jev.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(60), chatGpt.Timeout);

        await provider.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => jev.Timeout = TimeSpan.FromSeconds(1));
        Assert.Throws<ObjectDisposedException>(() => chatGpt.Timeout = TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void RunnerDiscovery_WithoutAResolver_FindsNoRunner()
    {
        var root = Directory.CreateTempSubdirectory("cn-services-").FullName;
        try
        {
            var catalog = AgentTypeCatalog.Discover(root, userHomeOverride: root);

            Assert.Null(catalog.Find(ExternalRunner.Claude));
            Assert.Null(catalog.Find(ExternalRunner.Agy));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CaptiveSignIn(SessionSignIn signIn)
    {
        public SessionSignIn SignIn { get; } = signIn;
    }

    private sealed class DisposalProbe(SessionSignIn signIn) : IDisposable
    {
        public SessionSignIn SignIn { get; } = signIn;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeResolver : IExecutableResolver
    {
        public string? Resolve(string name) => null;
    }
}
