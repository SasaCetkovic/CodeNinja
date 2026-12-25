using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

public sealed partial class FileLogOptions
{
    private const string _CannotOpen = "cannot be opened for writing: ";
    private readonly HashSet<string> _warnedReadableByOthers = new(StringComparer.Ordinal);
    private volatile Snapshot _current = Snapshot.Unconfigured;

    public event Action? Configured;

    public bool IsConfigured => _current.IsConfigured;

    public string? FilePath => _current.FilePath;

    public IReadOnlyList<(string? Category, LogLevel Level)> Levels => _current.Levels;

    public string? Configure(LoggingSettings? settings)
    {
        return Configure(settings, out _);
    }

    /// <summary>A permissions warning does not disable logging. Only a returned error does.</summary>
    public string? Configure(LoggingSettings? settings, out string? warning)
    {
        warning = null;
        var (path, problem) = ResolvePath(settings?.File);
        if (path is not null && Probe(path, out warning) is { } cannotOpen)
        {
            (path, problem) = (null, cannotOpen);
        }

        _current = new Snapshot(true, path, Rules(settings?.LogLevel));
        Configured?.Invoke();

        return problem;
    }

    /// <summary>
    ///     Entries buffered before configuration bypassed the logger factory's filters. Match its rule selection:
    ///     longest category wins, with ties going to the last rule.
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

    /// <summary>Report an unwritable path during configuration rather than at the first log entry.</summary>
    private string? Probe(string path, out string? warning)
    {
        warning = null;
        var existed = File.Exists(path);
        try
        {
            using var probe = FileLogFile.Open(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return _CannotOpen + ex.Message;
        }

        if (existed && FileLogFile.ModeReadableByOthers(path) is { } mode)
        {
            lock (_warnedReadableByOthers)
            {
                if (_warnedReadableByOthers.Add(path))
                {
                    warning = $"readable by others (mode {mode}); CodeNinja does not change it";
                }
            }
        }

        return null;
    }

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
