using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Cli;

/// <summary>
///     The per-action scope: each command action runs in its own <see cref="AsyncServiceScope" /> on a handler resolved from
///     it, so the state of one invocation (<see cref="SessionSignIn" />) lives exactly as long as the action, and the scope
///     is disposed when the action returns. Apart from <see cref="Program" />, this is the one place that resolves services.
/// </summary>
internal sealed class CommandScopes(IServiceScopeFactory scopeFactory)
{
    /// <summary>Runs <paramref name="action" /> on a <typeparamref name="THandler" /> resolved from a new scope.</summary>
    public async Task<int> RunAsync<THandler>(Func<THandler, Task<int>> action) where THandler : notnull
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var scope = scopeFactory.CreateAsyncScope();

        return await action(scope.ServiceProvider.GetRequiredService<THandler>());
    }
}
