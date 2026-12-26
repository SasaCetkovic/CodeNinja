using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Cli;

/// <summary>A fresh scope keeps <see cref="SessionSignIn" /> from leaking across command invocations.</summary>
internal sealed class CommandScopes(IServiceScopeFactory scopeFactory)
{
    public Task<int> RunAsync<THandler>(Func<THandler, Task<int>> action) where THandler : notnull =>
        RunAsync<THandler, int>(action);

    public async Task<TResult> RunAsync<THandler, TResult>(Func<THandler, Task<TResult>> action) where THandler : notnull
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var scope = scopeFactory.CreateAsyncScope();

        return await action(scope.ServiceProvider.GetRequiredService<THandler>());
    }
}
