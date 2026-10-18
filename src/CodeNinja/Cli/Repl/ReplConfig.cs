using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

/// <summary>
///     <c>/config</c> and its alias <c>/settings</c>: lists the configurable settings (<see cref="SettingsEditor.Catalog" />)
///     with their effective value and source, shows one key in each layer, and sets or unsets a key in the user file, or
///     with <c>--project</c> or <c>--local</c> in the project's. A change to a live key (<c>context.warnPercent</c>,
///     <c>handoff.testCommands</c>, <c>hooks.maxStopContinuations</c>, <c>editor.variable</c>) replaces that one value in
///     the session's settings at once; every other key applies from the next start. Display-only: nothing reaches the
///     model, the transcript or the session file, and it needs nothing from the background startup load.
/// </summary>
public partial class Repl
{
    private const string _ConfigUsage = "Usage: /config [<key> [<value>|--unset]] [--project|--local]";
    private const string _ConfigHint = "/config <key> shows it in each layer; /config <key> <value> sets it in user settings, or with --project or --local in the project's; --unset removes it.";

    private SettingsEditor ConfigEditor => new(_projectRoot, _xdgConfigHomeOverride, _userHomeOverride);

    /// <summary>
    ///     Reads the arguments of <c>/config</c>. <c>--project</c>, <c>--local</c> and <c>--unset</c> (any case) may stand
    ///     anywhere after the command word; the key is the first other word and the value is the text from the next other
    ///     word to the last one, as typed, so a flag inside it stays part of the value.
    /// </summary>
    /// <returns>
    ///     False for a usage error: both targets, a target without a set or unset, or <c>--unset</c> without a key
    ///     or with a value.
    /// </returns>
    private static bool TryParseConfigArguments(string input, out ConfigArguments arguments)
    {
        var words = NonSpaceRun().Matches(input).Skip(1).ToArray();

        static bool IsFlag(Match word)
        {
            return word.Value.ToLowerInvariant() is "--project" or "--local" or "--unset";
        }

        var keyAt = Array.FindIndex(words, word => !IsFlag(word));
        var valueAt = keyAt < 0 ? -1 : Array.FindIndex(words, keyAt + 1, word => !IsFlag(word));
        var valueEnd = valueAt < 0 ? -1 : Array.FindLastIndex(words, word => !IsFlag(word));
        var flags = words.Where((word, i) => IsFlag(word) && (valueAt < 0 || i < valueAt || i > valueEnd))
            .Select(word => word.Value.ToLowerInvariant())
            .ToHashSet();

        var key = keyAt < 0 ? null : words[keyAt].Value;
        var value = valueAt < 0
            ? null
            : input[words[valueAt].Index..(words[valueEnd].Index + words[valueEnd].Length)];

        arguments = new ConfigArguments(key, value, ConfigTarget(flags), flags.Contains("--unset"));

        return IsValidConfigUsage(flags, arguments);
    }

    /// <summary>The settings file a <c>/config</c> change goes to: <c>--project</c>, else <c>--local</c>, else the user file.</summary>
    private static SettingsLayer ConfigTarget(HashSet<string> flags)
    {
        if (flags.Contains("--project"))
        {
            return SettingsLayer.Project;
        }

        return flags.Contains("--local") ? SettingsLayer.Local : SettingsLayer.User;
    }

    /// <summary>
    ///     Whether the arguments are a valid <c>/config</c> usage; false for a usage error: both targets, a target without a
    ///     set or unset, or <c>--unset</c> without a key or with a value.
    /// </summary>
    private static bool IsValidConfigUsage(HashSet<string> flags, ConfigArguments arguments)
    {
        var targeted = flags.Contains("--project") || flags.Contains("--local");

        return !(flags.Contains("--project") && flags.Contains("--local"))
               && !(arguments.Unset && (arguments.Key is null || arguments.Value is not null))
               && !(targeted && !arguments.Unset && arguments.Value is null);
    }

    private void ConfigCommand(string input)
    {
        if (!TryParseConfigArguments(input, out var arguments))
        {
            _terminal.WriteLine(_ConfigUsage);
            return;
        }

        try
        {
            if (arguments.Key is not { } key)
            {
                ListSettings();
            }
            else if (arguments.Unset)
            {
                var change = ConfigEditor.Unset(arguments.Target, key);
                ReportChange($"Removed {change.Key.Name} from {change.Path}.", change);
            }
            else if (arguments.Value is { } value)
            {
                var change = ConfigEditor.Set(arguments.Target, key, value);
                ReportChange($"Set {change.Key.Name} = {change.Value} in {change.Path}.", change);
            }
            else
            {
                ShowSetting(SettingsEditor.Require(key));
            }
        }
        catch (SettingsEditException ex)
        {
            _terminal.WriteError(DisplayText.Safe(ex.Message));
        }
    }

    private void ListSettings()
    {
        var rows = ConfigEditor.List();
        var width = rows.Max(row => row.Key.Name.Length);
        foreach (var row in rows)
        {
            _terminal.WriteLine(DisplayText.Safe($"{row.Key.Name.PadRight(width)}  {row.Value}  ({LayerName(row.Source)})"));
        }

        _terminal.WriteLine(_ConfigHint);
    }

    private void ShowSetting(SettingsKey key)
    {
        var (layers, effective) = ConfigEditor.Show(key);
        _terminal.WriteLine(DisplayText.Safe($"{key.Name} = {effective.Value} ({LayerName(effective.Source)})"));
        _terminal.WriteLine(DisplayText.Safe($"  {LayerName(SettingsLayer.Default),-7}  {key.Default}"));
        foreach (var layer in layers)
        {
            var ignored = layer.Ignored ? "  (ignored: only user settings can turn Jev on)" : string.Empty;
            _terminal.WriteLine(DisplayText.Safe($"  {LayerName(layer.Layer),-7}  {layer.Value}  {layer.Path}{ignored}"));
        }
    }

    private void ReportChange(string line, SettingsChange change)
    {
        var applied = change.Key.Live && change.Effective is { } effective && ApplyLiveSetting(change.Key, effective);
        _terminal.WriteLine(DisplayText.Safe(line + (applied ? " Applied now." : " Applies from the next start.")));
        if (change.OverriddenBy is { } path)
        {
            _terminal.WriteError(DisplayText.Safe($"note: {path} also sets {change.Key.Name}, and its value applies."));
        }
    }

    /// <summary>
    ///     Replaces the one live value <paramref name="key" /> names in the session's settings with its value in
    ///     <paramref name="effective" />; every other value, profiles included, stays as the session started. A new
    ///     <c>context.warnPercent</c> above the current fill re-arms the context warning, as a <c>/profile</c> switch does.
    /// </summary>
    private bool ApplyLiveSetting(SettingsKey key, Settings effective)
    {
        _settings = key.Name switch
        {
            "context.warnPercent" => _settings with
            {
                Context = (_settings.Context ?? new ContextSettings()) with { WarnPercent = effective.Context?.WarnPercent }
            },
            "handoff.testCommands" => _settings with
            {
                Handoff = (_settings.Handoff ?? new HandoffSettings()) with { TestCommands = effective.Handoff?.TestCommands }
            },
            "hooks.maxStopContinuations" => _settings with
            {
                Hooks = (_settings.Hooks ?? new HookSettings()) with { MaxStopContinuations = effective.Hooks?.MaxStopContinuations }
            },
            "editor.variable" => _settings with
            {
                Editor = (_settings.Editor ?? new EditorSettings()) with { Variable = effective.Editor?.Variable }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(key), key.Name, "Not a live setting.")
        };

        if (key.Name == "context.warnPercent")
        {
            RearmContextWarningBelowThreshold();
        }

        return true;
    }

    /// <summary>The settings the <c>/config</c> key suggestions show: the files' effective values, else the session's.</summary>
    private Settings ConfigSuggestionSettings()
    {
        try
        {
            return ConfigEditor.Effective();
        }
        catch (SettingsEditException)
        {
            return _settings;
        }
    }

    private static string LayerName(SettingsLayer layer)
    {
        return layer.ToString().ToLowerInvariant();
    }

    /// <summary>The words after the command word: the key, the value text as typed, the target file and <c>--unset</c>.</summary>
    internal readonly record struct ConfigArguments(string? Key, string? Value, SettingsLayer Target, bool Unset);

    [GeneratedRegex(@"\S+")]
    private static partial Regex NonSpaceRun();
}
