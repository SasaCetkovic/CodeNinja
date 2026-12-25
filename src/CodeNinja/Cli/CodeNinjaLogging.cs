using CodeNinja.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace CodeNinja.Cli;

/// <summary>
///     Keep logs off stdout and stderr. The operator's <c>logging.logLevel</c> must not suppress session diagnostics.
/// </summary>
public static class CodeNinjaLogging
{
    public static ILoggingBuilder AddCodeNinjaLogging(this ILoggingBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<FileLogOptions>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, SessionLogProvider>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, FileLogProvider>());

        // Both interfaces must share the instance whose change token the factory watches.
        builder.Services.TryAddSingleton<FileLogFilterRules>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<LoggerFilterOptions>, FileLogFilterRules>(static sp => sp.GetRequiredService<FileLogFilterRules>()));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IOptionsChangeTokenSource<LoggerFilterOptions>, FileLogFilterRules>(static sp => sp.GetRequiredService<FileLogFilterRules>()));
        builder.AddFilter<SessionLogProvider>(null, LogLevel.Information);

        return builder;
    }
}

internal sealed class FileLogFilterRules : IConfigureOptions<LoggerFilterOptions>, IOptionsChangeTokenSource<LoggerFilterOptions>
{
    private readonly FileLogOptions _options;
    private CancellationTokenSource _changed = new();

    public FileLogFilterRules(FileLogOptions options)
    {
        _options = options;
        _options.Configured += OnConfigured;
    }

    public string Name => Options.DefaultName;

    public void Configure(LoggerFilterOptions options)
    {
        if (!_options.IsConfigured)
        {
            // Let the provider buffer early entries until the configured levels are known.
            options.AddFilter<FileLogProvider>(null, LogLevel.Trace);

            return;
        }

        if (_options.FilePath is null)
        {
            options.AddFilter<FileLogProvider>(null, LogLevel.None);

            return;
        }

        // .NET picks the last equally specific rule, so the default must come first.
        options.AddFilter<FileLogProvider>(null, LoggingSettings.DefaultLevel);
        foreach (var (category, level) in _options.Levels)
        {
            options.AddFilter<FileLogProvider>(category, level);
        }
    }

    public IChangeToken GetChangeToken()
    {
        return new CancellationChangeToken(Volatile.Read(ref _changed).Token);
    }

    private void OnConfigured()
    {
        using var previous = Interlocked.Exchange(ref _changed, new CancellationTokenSource());
        previous.Cancel();
    }
}
