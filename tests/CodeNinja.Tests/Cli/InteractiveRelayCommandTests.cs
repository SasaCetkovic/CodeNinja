using System.Runtime.Versioning;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The hidden <c>codeninja interactive-relay hook</c> command through <c>Program.Main</c>: it is left out of <c>--help</c>, and
/// with no relay to reach it prints nothing and exits 0, or with <c>--chat-only-bash</c> denies a <c>PreToolUse</c>.
/// </summary>
[Collection("SequentialCli")]
[UnsupportedOSPlatform("windows")]
public sealed class InteractiveRelayCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-relay-cli-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private const string PreToolUse = """{"session_id":"s","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}""";

    [Fact]
    public async Task Help_DoesNotListTheHiddenCommand()
    {
        var result = await ProgramHarness.RunAsync(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("interactive-relay", result.Stdout);
        Assert.DoesNotContain("claude-relay", result.Stdout);
    }

    [Theory]
    [InlineData("interactive-relay", false)]
    [InlineData("interactive-relay", true)]
    [InlineData("claude-relay", true)]
    public async Task TheHook_WithNoRelay_FailsOpen_UnlessBashServesTheChatAlone(string command, bool chatOnlyBash)
    {
        string[] args = [command, "hook", "--socket", Path.Combine(_root, "gone.sock"), "--token", "t"];

        var result = await ProgramHarness.RunAsync(chatOnlyBash ? [.. args, "--chat-only-bash"] : args, pipedStdin: PreToolUse);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.Equal(chatOnlyBash ? InteractiveRelayProtocol.Deny(InteractiveRelayCommand.NoShellReason) : string.Empty, result.Stdout);
    }
}
