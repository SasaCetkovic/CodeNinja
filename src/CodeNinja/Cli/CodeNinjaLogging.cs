using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace CodeNinja.Cli;

/// <summary>
///     CodeNinja's logging providers, added to the container's one logger factory: <see cref="SessionLogProvider" />, the
///     session diagnostics log, which takes the diagnostics kinds (all <c>Information</c> or higher) and is never
///     filtered by <c>logging.logLevel</c>, and <see cref="FileLogProvider" />, the operator log, whose filter rules are
///     <c>logging.logLevel</c> translated by <see cref="FileLogFilterRules" />. There is no console, debug or
///     event-source provider: stdout and stderr never get a log line.
/// </summary>
public static class CodeNinjaLogging
{
    public static ILoggingBuilder AddCodeNinjaLogging(this ILoggingBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<FileLogOptions>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, SessionLogProvider>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, FileLogProvider>());

        // One FileLogFilterRules serves both interfaces, so one change token is the one the factory watches.
        builder.Services.TryAddSingleton<FileLogFilterRules>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<LoggerFilterOptions>, FileLogFilterRules>(static sp => sp.GetRequiredService<FileLogFilterRules>()));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IOptionsChangeTokenSource<LoggerFilterOptions>, FileLogFilterRules>(static sp => sp.GetRequiredService<FileLogFilterRules>()));
        builder.AddFilter<SessionLogProvider>(null, LogLevel.Information);

        return builder;
    }
}

/// <summary>
///     <see cref="FileLogProvider" />'s filter rules, from <see cref="FileLogOptions" />, and the change token that makes the
///     logger factory read them again whenever settings are applied. Before that every level passes, so the provider can
///     hold the early entries; then no file means no entry, and otherwise <see cref="LoggingSettings.DefaultLevel" /> is
///     the rule for every category, followed by each <c>logging.logLevel</c> entry (<c>default</c> as the rule for every
///     category), so .NET's own selection (longest category prefix, one <c>*</c> wildcard, the last of equals) decides.
/// </summary>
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
            options.AddFilter<FileLogProvider>(null, LogLevel.Trace);

            return;
        }

        if (_options.FilePath is null)
        {
            options.AddFilter<FileLogProvider>(null, LogLevel.None);

            return;
        }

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
