using System.Text.RegularExpressions;
using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>
///     Where <see cref="FileLogProvider" /> writes and at which levels: one per process, filled each time a command action
///     loads settings (<see cref="Configure" />). The levels reach the logger factory as its own filter rules for the
///     provider (the composition root translates <see cref="Levels" />), so .NET's rule selection decides each entry:
///     before <see cref="Configure" /> every level is let through, so the provider can hold the early entries; after it,
///     nothing without a file, else the settings' levels over <see cref="LoggingSettings.DefaultLevel" />.
/// </summary>
public sealed partial class FileLogOptions
{
    private volatile Snapshot _current = Snapshot.Unconfigured;

    /// <summary>Raised after <see cref="Configure" /> applied new settings.</summary>
    public event Action? Configured;

    /// <summary>Whether <see cref="Configure" /> has run.</summary>
    public bool IsConfigured => _current.IsConfigured;

    /// <summary>The log file's full path; null while unconfigured or when there is no usable <c>logging.file</c>.</summary>
    public string? FilePath => _current.FilePath;

    /// <summary>
    ///     The configured <c>logging.logLevel</c> entries, in settings order, as filter rules: a category prefix (which may
    ///     hold one <c>*</c>), or null for <c>default</c>, and its level.
    /// </summary>
    public IReadOnlyList<(string? Category, LogLevel Level)> Levels => _current.Levels;

    /// <summary>
    ///     Applies <paramref name="settings" />: the file and the levels. The file must be an absolute path or start with
    ///     <c>~/</c> (the home folder) once its <c>${VAR}</c> references are expanded; any other value means no file.
    /// </summary>
    /// <returns>Why <c>logging.file</c> cannot be used, for one warning line; null when it is unset or usable.</returns>
    public string? Configure(LoggingSettings? settings)
    {
        var (path, problem) = ResolvePath(settings?.File);
        _current = new Snapshot(true, path, Rules(settings?.LogLevel));
        Configured?.Invoke();

        return problem;
    }

    /// <summary>
    ///     Whether an entry the provider got before <see cref="Configure" />, or while it ran, is still written: the same
    ///     choice the factory's rules make (no file, nothing; otherwise the longest matching category, the last of equals,
    ///     over <see cref="LoggingSettings.DefaultLevel" />). Every later entry is chosen by the factory itself.
    /// </summary>
    internal bool Allows(string category, LogLevel level)
    {
        var current = _current;
        if (!current.IsConfigured)
        {
            return level != LogLevel.None;
        }

        if (current.FilePath is null)
        {
            return false;
        }

        (string? Category, LogLevel Level) chosen = (null, LoggingSettings.DefaultLevel);
        foreach (var rule in current.Levels)
        {
            if (Matches(rule.Category, category) && (chosen.Category is null || rule.Category is not null && rule.Category.Length >= chosen.Category.Length))
            {
                chosen = rule;
            }
        }

        return level != LogLevel.None && level >= chosen.Level;
    }

    /// <summary>A rule's category matches as .NET's does: a prefix, ignoring case, around at most one <c>*</c>.</summary>
    private static bool Matches(string? rule, string category)
    {
        if (rule is null)
        {
            return true;
        }

        var star = rule.IndexOf('*');
        var prefix = star < 0 ? rule : rule[..star];
        var suffix = star < 0 ? string.Empty : rule[(star + 1)..];

        return category.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && category.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Path, string? Problem) ResolvePath(string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return (null, null);
        }

        var unset = VariableReference().Matches(file).Select(m => m.Groups[1].Value)
            .FirstOrDefault(name => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)));
        if (unset is not null)
        {
            return (null, $"environment variable '{unset}' is not set");
        }

        var path = VariableReference().Replace(file, m => Environment.GetEnvironmentVariable(m.Groups[1].Value)!);
        if (path.StartsWith("~/", StringComparison.Ordinal) || OperatingSystem.IsWindows() && path.StartsWith(@"~\", StringComparison.Ordinal))
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }
        else if (!Path.IsPathFullyQualified(path))
        {
            return (null, "not an absolute path or one starting with ~/");
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, "not a valid path");
        }

        return Directory.Exists(path) || path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? (null, "is a directory")
            : (path, null);
    }

    /// <summary>The configured levels; a <c>default</c> entry becomes the null category.</summary>
    private static (string? Category, LogLevel Level)[] Rules(Dictionary<string, string>? levels)
    {
        var rules = new List<(string? Category, LogLevel Level)>();
        foreach (var (category, text) in levels ?? [])
        {
            if (LoggingSettings.TryParseLevel(text, out var level))
            {
                rules.Add((string.Equals(category, LoggingSettings.DefaultCategory, StringComparison.OrdinalIgnoreCase) ? null : category, level));
            }
        }

        return rules.ToArray();
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex VariableReference();

    private sealed record Snapshot(bool IsConfigured, string? FilePath, (string? Category, LogLevel Level)[] Levels)
    {
        public static readonly Snapshot Unconfigured = new(false, null, []);
    }
}
