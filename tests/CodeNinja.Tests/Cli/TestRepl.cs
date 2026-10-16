using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Builds a <see cref="Repl"/> the way production does, through <see cref="ReplFactory"/>, resolved from one provider
/// the tests share: <see cref="CodeNinjaServices.AddCodeNinja"/> with an <see cref="IExecutableResolver"/> that finds
/// nothing, so no test discovers or starts a real <c>claude</c> or <c>agy</c>. Tests that need a runner pass
/// <see cref="ReplOptions.ResolveExecutable"/> for a fake script.
/// </summary>
internal static class TestRepl
{
    private static readonly ServiceProvider Services = new ServiceCollection()
        .AddCodeNinja()
        .AddTransient<IExecutableResolver, NoExecutables>()
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    /// <summary>The factory of the shared provider, with <see cref="Repl"/>'s creation signature.</summary>
    public static Task<Repl> CreateAsync(string projectRoot, Settings settings, Profile initialProfile, ITerminal terminal,
        ReplOptions? options = null, CancellationToken cancellationToken = default) =>
        Services.GetRequiredService<ReplFactory>()
            .CreateAsync(projectRoot, settings, initialProfile, terminal, options, cancellationToken);

    private sealed class NoExecutables : IExecutableResolver
    {
        public string? Resolve(string name) => null;
    }
}
