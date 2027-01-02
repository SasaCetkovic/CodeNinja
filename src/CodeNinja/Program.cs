using CodeNinja.Cli;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja;

public static class Program
{
    public static Task<int> Main(string[] args)
    {
        HerdrOsc.CaptureToken();
        return RunAsync(args, configureServices: null);
    }

    internal static async Task<int> RunAsync(string[] args, Action<IServiceCollection>? configureServices, CancellationToken cancellationToken = default)
    {
        using var shutdown = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();

        var services = new ServiceCollection().AddCodeNinja();
        // Register test overrides last so they win when resolving a single service.
        configureServices?.Invoke(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        return await RunMainAsync(args, provider.GetRequiredService<CommandLineBuilder>(), provider.GetRequiredService<IStandardStreams>(), shutdown);
    }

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
            // System.CommandLine has already unlinked the action's token. Each action must cancel its own work before returning.
            await shutdown.CancelAsync();
        }
    }

    internal static ExitFailure? ExitFor(Exception ex) => ex switch
    {
        OperationCanceledException or SessionInterruptedException => new ExitFailure(1, null),
        SettingsValidationException or UnsetEnvironmentVariableException or KeyNotFoundException => new ExitFailure(2, ex.Message),
        { InnerException: OperationCanceledException } => new ExitFailure(1, null),
        { InnerException: SettingsValidationException or UnsetEnvironmentVariableException or KeyNotFoundException } => new ExitFailure(2, ex.InnerException.Message),
        _ => null
    };
}
