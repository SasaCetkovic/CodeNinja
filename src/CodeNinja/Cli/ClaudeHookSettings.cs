using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeNinja.Cli;

/// <summary>
///     The <c>--settings</c> value an interactive <c>claude</c> child starts with: Claude Code hooks for
///     <c>SessionStart</c>, <c>UserPromptSubmit</c>, <c>PostToolUse</c> (matcher <c>*</c>), <c>PreToolUse</c> (matcher
///     <c>Bash</c>), <c>Stop</c> and <c>StopFailure</c> (which ends a turn that failed, such as on an API error, instead of
///     <c>Stop</c>), each running <c>&lt;CodeNinja's own command&gt; claude-relay hook --socket &lt;path&gt;
///     --token &lt;token&gt;</c> (plus <c>--chat-only-bash</c> for a type whose <c>tools</c> leave out <c>Bash</c>), every
///     word POSIX-quoted, with a <c>timeout</c> of 600 s for <c>Stop</c>, whose answer waits for the <c>SubagentStop</c>
///     hooks, and 30 s for the others. Claude Code merges them with the user's own hooks, which still run.
/// </summary>
internal static class ClaudeHookSettings
{
    /// <summary>The <c>timeout</c>, in seconds, of the <c>Stop</c> hook.</summary>
    public const int StopTimeoutSeconds = 600;

    /// <summary>The <c>timeout</c>, in seconds, of every other hook.</summary>
    public const int TimeoutSeconds = 30;

    /// <summary>The hook events, in the order they are written, and each one's matcher (null for none).</summary>
    private static readonly (string Event, string? Matcher)[] _events =
    [
        ("SessionStart", null),
        ("UserPromptSubmit", null),
        ("PostToolUse", "*"),
        ("PreToolUse", "Bash"),
        ("Stop", null),
        ("StopFailure", null)
    ];

    /// <summary>The settings JSON, one line.</summary>
    /// <param name="ownCommand">The command line that starts this CodeNinja (<see cref="TmuxPanes.OwnCommand" />).</param>
    /// <param name="socketPath">The relay's socket.</param>
    /// <param name="token">The child's token.</param>
    /// <param name="chatOnlyBash">Whether <c>Bash</c> serves only <c>codeninja-chat</c>, so an unreachable relay denies it.</param>
    public static string Build(IReadOnlyList<string> ownCommand, string socketPath, string token, bool chatOnlyBash)
    {
        ArgumentNullException.ThrowIfNull(ownCommand);
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        ArgumentException.ThrowIfNullOrEmpty(token);

        List<string> words = [.. ownCommand, ClaudeRelayCommand.Name, ClaudeRelayCommand.HookName, "--socket", socketPath, "--token", token];
        if (chatOnlyBash)
        {
            words.Add(ClaudeRelayCommand.ChatOnlyBashOption);
        }

        var command = ShellQuote.Join(words);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("hooks");
            foreach (var (name, matcher) in _events)
            {
                writer.WriteStartArray(name);
                writer.WriteStartObject();
                if (matcher is not null)
                {
                    writer.WriteString("matcher", matcher);
                }

                writer.WriteStartArray("hooks");
                writer.WriteStartObject();
                writer.WriteString("type", "command");
                writer.WriteString("command", command);
                writer.WriteNumber("timeout", name == "Stop" ? StopTimeoutSeconds : TimeoutSeconds);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
