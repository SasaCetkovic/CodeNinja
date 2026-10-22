using System.Runtime.Versioning;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The hidden <c>codeninja claude-relay hook</c> command through <c>Program.Main</c>: it is left out of <c>--help</c>, and
/// with no relay to reach it prints nothing and exits 0, or with <c>--chat-only-bash</c> denies a <c>PreToolUse</c>.
/// </summary>
[Collection("SequentialCli")]
[UnsupportedOSPlatform("windows")]
public sealed class ClaudeRelayCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-relay-cli-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private const string PreToolUse = """{"session_id":"s","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}""";

    [Fact]
    public async Task Help_DoesNotListTheHiddenCommand()
    {
        var result = await ProgramHarness.RunAsync(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("claude-relay", result.Stdout);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "deny")]
    public async Task TheHook_WithNoRelay_FailsOpen_UnlessBashServesTheChatAlone(bool chatOnlyBash, string expected)
    {
        string[] args = ["claude-relay", "hook", "--socket", Path.Combine(_root, "gone.sock"), "--token", "t"];

        var result = await ProgramHarness.RunAsync(chatOnlyBash ? [.. args, "--chat-only-bash"] : args, pipedStdin: PreToolUse);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        if (expected.Length == 0)
            Assert.Equal(string.Empty, result.Stdout);
        else
            Assert.Equal(ClaudeRelayProtocol.Deny(ClaudeRelayCommand.NoShellReason), result.Stdout);
    }
}
