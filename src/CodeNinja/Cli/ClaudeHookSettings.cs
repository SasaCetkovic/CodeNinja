using System.Text.Json;

namespace CodeNinja.Cli;

/// <summary>Claude Code merges <c>--settings</c> hooks with the user's own hooks, so both sets still run.</summary>
internal static class ClaudeHookSettings
{
    private static readonly (string Event, string? Matcher)[] _events =
    [
        ("SessionStart", null),
        ("UserPromptSubmit", null),
        ("PostToolUse", "*"),
        ("PreToolUse", "Bash"),
        ("Stop", null),
        // Failed turns emit StopFailure instead of Stop.
        ("StopFailure", null)
    ];

    public static string Build(IReadOnlyList<string> ownCommand, string socketPath, string token, bool chatOnlyBash)
    {
        ArgumentNullException.ThrowIfNull(ownCommand);
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        ArgumentException.ThrowIfNullOrEmpty(token);

        List<string> words = [.. ownCommand, InteractiveRelayCommand.Name, InteractiveRelayCommand.HookName, "--socket", socketPath, "--token", token];
        if (chatOnlyBash)
        {
            words.Add(InteractiveRelayCommand.ChatOnlyBashOption);
        }

        var command = ShellQuote.Join(words);
        var hooks = new Dictionary<string, ClaudeHookMatcherDto[]>(_events.Length, StringComparer.Ordinal);
        foreach (var (name, matcher) in _events)
        {
            var timeout = name == "Stop" ? InteractiveRelayCommand.StopTimeoutSeconds : InteractiveRelayCommand.TimeoutSeconds;
            hooks[name] = [new ClaudeHookMatcherDto(matcher, [new ClaudeHookCommandDto("command", command, timeout)])];
        }

        return JsonSerializer.Serialize(new ClaudeSettingsPayloadDto(hooks), CliJsonContext.Relaxed.ClaudeSettingsPayloadDto);
    }
}
