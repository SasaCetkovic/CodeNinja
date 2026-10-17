using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja;

/// <summary>
/// The entry point and the root of the composition: it builds one <see cref="ServiceProvider"/> from
/// <see cref="CodeNinjaServices.AddCodeNinja"/>, with scope validation on, resolves the command line and invokes it.
/// </summary>
public static class Program
{
    public static Task<int> Main(string[] args) => RunAsync(args, configureServices: null);

    /// <summary>
    /// <see cref="Main(string[])"/> with its test seams. It owns the application's shutdown token: a fresh one, or one linked to
    /// <paramref name="cancellationToken"/> when that can be canceled. System.CommandLine hands every command action a
    /// token linked to it, and drops that link when the invocation returns; the shutdown token itself is canceled just
    /// before <c>Main</c> returns. Work an action starts is canceled by the action itself: the session action cancels its
    /// own token before it returns (<see cref="SessionCommand.RunAsync"/>). The provider, and with it every singleton
    /// such as the shared <see cref="HttpClient"/>s, is disposed after that, whatever the exit code.
    /// </summary>
    /// <param name="configureServices">Runs after <see cref="CodeNinjaServices.AddCodeNinja"/>, so a registration it adds wins.</param>
    internal static async Task<int> RunAsync(string[] args, Action<IServiceCollection>? configureServices, CancellationToken cancellationToken = default)
    {
        using var shutdown = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();

        var services = new ServiceCollection().AddCodeNinja();
        configureServices?.Invoke(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        return await RunMainAsync(args, provider.GetRequiredService<CommandLineBuilder>(), provider.GetRequiredService<IStandardStreams>(), shutdown);
    }

    /// <summary>
    /// Parses and invokes the command line with <paramref name="shutdown"/>'s token, then cancels that token. By then the
    /// invocation has returned and System.CommandLine has dropped its link, so the cancel reaches only what was linked to
    /// the shutdown token directly.
    /// </summary>
    private static async Task<int> RunMainAsync(string[] args, CommandLineBuilder commandLine, IStandardStreams streams, CancellationTokenSource shutdown)
    {
        try
        {
            return await commandLine.InvokeAsync(args, shutdown.Token);
        }
        catch (Exception ex) when (ExitFor(ex) is { } exit)
        {
            if (exit.Message is not null)
            {
                await streams.Error.WriteLineAsync(exit.Message);
            }

            return exit.Code;
        }
        finally
        {
            await shutdown.CancelAsync();
        }
    }

    /// <summary>
    /// The exit of a failure that reaches <see cref="Main(string[])"/> or the session action: a
    /// cancellation, and Ctrl+C on an empty line (<see cref="SessionInterruptedException"/>), exit 1 with no message; a
    /// settings error, an unset <c>${VAR}</c> or an unknown profile prints its message and exits 2. The same failure
    /// wrapped one level deep counts too. Anything else is null and propagates.
    /// </summary>
    internal static ExitFailure? ExitFor(Exception ex) => ex switch
    {
        OperationCanceledException or SessionInterruptedException => new ExitFailure(1, null),
        SettingsValidationException or UnsetEnvironmentVariableException or KeyNotFoundException => new ExitFailure(2, ex.Message),
        { InnerException: OperationCanceledException } => new ExitFailure(1, null),
        { InnerException: SettingsValidationException or UnsetEnvironmentVariableException or KeyNotFoundException } => new ExitFailure(2, ex.InnerException.Message),
        _ => null
    };
}
