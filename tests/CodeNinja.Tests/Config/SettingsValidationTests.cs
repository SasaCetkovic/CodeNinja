using CodeNinja.Config;
using CodeNinja.Exceptions;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Strict settings validation: one invalid file per error class fails naming the file and the dotted key path, and a
/// valid file with hooks and an MCP server loads as written.
/// </summary>
public class SettingsValidationTests
{
    private static Settings LoadFile(string json)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, json);
            return SettingsLoader.LoadAndValidateSettingsFile(tempFile);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    // Syntax error.
    [InlineData("""{ "tools": { """, "syntax")]
    // Unknown key at the root and in a nested object.
    [InlineData("""{ "unrecognizedKey": "someValue" }""", "unrecognizedKey")]
    [InlineData("""{ "tools": { "unexpectedSetting": 42 } }""", "tools.unexpectedSetting")]
    // Wrong value type, and null for a key.
    [InlineData("""{ "search": { "respectIgnore": "not_a_boolean" } }""", "search.respectIgnore")]
    [InlineData("""{ "tools": null }""", "tools")]
    // Out of range: a percentage, a positive integer and a non-negative integer.
    [InlineData("""{ "context": { "warnPercent": 101 } }""", "context.warnPercent")]
    [InlineData("""{ "tools": { "maxResultChars": 0 } }""", "tools.maxResultChars")]
    [InlineData("""{ "providers": { "maxRepairs": -1 } }""", "providers.maxRepairs")]
    // A list of commands holding an empty one.
    [InlineData("""{ "handoff": { "testCommands": [""] } }""", "handoff.testCommands")]
    // Not one of the allowed values, also as an entry of a named map.
    [InlineData("""{ "hooks": { "askDefault": "block" } }""", "hooks.askDefault")]
    [InlineData("""{ "agents": { "runners": { "reviewer": "claude", "*": "codex" } } }""", "agents.runners.*")]
    [InlineData("""{ "editor": { "variable": "visual" } }""", "editor.variable")]
    [InlineData("""{ "tmux": { "enabled": "yes" } }""", "tmux.enabled")]
    [InlineData("""{ "tmux": { "statusPane": 1 } }""", "tmux.statusPane")]
    [InlineData("""{ "tmux": { "panes": true } }""", "tmux.panes")]
    // The chat limits: positive integers, and a wake budget from 0 to 1000.
    [InlineData("""{ "chat": { "maxMessageChars": 0 } }""", "chat.maxMessageChars")]
    [InlineData("""{ "chat": { "maxMessages": -1 } }""", "chat.maxMessages")]
    [InlineData("""{ "chat": { "maxDeliveryMessages": "20" } }""", "chat.maxDeliveryMessages")]
    [InlineData("""{ "chat": { "maxWakeRuns": 1001 } }""", "chat.maxWakeRuns")]
    [InlineData("""{ "chat": { "maxWakeRuns": -1 } }""", "chat.maxWakeRuns")]
    [InlineData("""{ "chat": { "wakeRuns": 1 } }""", "chat.wakeRuns")]
    // A path through an array names the index.
    [InlineData("""{ "hooks": { "preToolUse": [ { "matcher": "bash", "hooks": [ { "type": "command", "command": "x", "timout": 5 } ] } ] } }""",
        "hooks.preToolUse[0].hooks[0].timout")]
    // A typo in an MCP server definition.
    [InlineData("""{ "mcp": { "servers": { "fs": { "comand": "npx" } } } }""", "mcp.servers.fs.comand")]
    // A language server id that is not built in, an entry without its command, a zero timeout and a case-only id clash.
    [InlineData("""{ "lsp": { "servers": { "cobol": { "command": "cobol-ls" } } } }""", "lsp.servers.cobol")]
    [InlineData("""{ "lsp": { "servers": { "go": { "args": ["serve"] } } } }""", "lsp.servers.go.command")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": " " } } } }""", "lsp.servers.go.command")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "gopls", "env": {} } } } }""", "lsp.servers.go.env")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "a" }, "Go": { "command": "b" } } } }""", "lsp.servers.Go")]
    [InlineData("""{ "lsp": { "timeout": 0 } }""", "lsp.timeout")]
    // A combination of profile keys that cannot work: the ChatGPT sign-in needs the Responses protocol.
    [InlineData("""{ "profiles": { "sub": { "protocol": "chat-completions", "provider": { "auth": "chatgpt" } } } }""",
        "profiles.sub.provider.auth")]
    public void LoadAndValidateSettingsFile_EachErrorClass_ThrowsNamingFileAndKey(string json, string expectedKey)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, json);

            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(tempFile));

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal(expectedKey, ex.Key);
            Assert.Contains(tempFile, ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void ChatLimits_InRange_Load_AndZeroWakeRunsIsAllowed()
    {
        var chat = LoadFile("""{ "chat": { "maxMessageChars": 1, "maxMessages": 2, "maxDeliveryMessages": 3, "maxWakeRuns": 0 } }""").Chat!;

        Assert.Equal(new ChatSettings(1, 2, 3, 0), chat);
        Assert.Equal(1000, LoadFile("""{ "chat": { "maxWakeRuns": 1000 } }""").Chat!.EffectiveMaxWakeRuns);
        Assert.Equal(ChatSettings.DefaultMaxDeliveryMessages, LoadFile("""{ "chat": {} }""").Chat!.EffectiveMaxDeliveryMessages);
    }

    // tmux.enabled and tmux.statusPane are booleans: a string, a number or null is the usual settings error.
    [Theory]
    [InlineData("enabled", "\"yes\"")]
    [InlineData("enabled", "\"true\"")]
    [InlineData("enabled", "1")]
    [InlineData("enabled", "null")]
    [InlineData("statusPane", "\"yes\"")]
    [InlineData("statusPane", "\"true\"")]
    [InlineData("statusPane", "1")]
    [InlineData("statusPane", "null")]
    public void TmuxSwitch_NotABoolean_IsRejected(string key, string value)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""{ "tmux": { "{{key}}": {{value}} } }"""));

        Assert.Equal($"Expected boolean value for key 'tmux.{key}'", ex.Reason);
        Assert.Equal("tmux." + key, ex.Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TmuxSwitches_ABoolean_Loads(bool value)
    {
        string json = value ? "true" : "false";
        Assert.Equal(value, LoadFile($$"""{ "tmux": { "enabled": {{json}} } }""").Tmux!.Enabled);
        var statusOnly = LoadFile($$"""{ "tmux": { "statusPane": {{json}} } }""").Tmux!;
        Assert.Equal(value, statusOnly.StatusPane);
        Assert.Null(statusOnly.Enabled);
        Assert.Null(LoadFile("""{ "tmux": {} }""").Tmux!.Enabled);
        Assert.Null(LoadFile("""{ "tmux": {} }""").Tmux!.StatusPane);
    }

    // editor.variable takes the two variable names exactly as they are spelled.
    [Theory]
    [InlineData("\"visual\"")]
    [InlineData("\"Editor\"")]
    [InlineData("\"NANO\"")]
    [InlineData("\"\"")]
    [InlineData("1")]
    public void EditorVariable_OtherThanEditorOrVisual_IsRejectedNamingTheTwoValues(string value)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""{ "editor": { "variable": {{value}} } }"""));

        Assert.Equal("Expected 'EDITOR' or 'VISUAL' for key 'editor.variable'", ex.Reason);
        Assert.Equal("editor.variable", ex.Key);
    }

    [Theory]
    [InlineData("EDITOR")]
    [InlineData("VISUAL")]
    public void EditorVariable_EditorOrVisual_Loads(string value)
    {
        Assert.Equal(value, LoadFile($$"""{ "editor": { "variable": "{{value}}" } }""").Editor!.Variable);
    }

    [Fact]
    public void Validate_ValidHooksAndMcpServer_RoundTrip()
    {
        var settings = LoadFile("""
        {
            "hooks": {
                "preToolUse": [
                    { "matcher": "bash", "hooks": [ { "type": "command", "command": "./check.sh", "timeout": 10 } ] }
                ]
            },
            "mcp": {
                "servers": {
                    "fs": {
                        "command": "npx",
                        "args": ["-y", "server-fs"],
                        "url": "http://localhost:1234",
                        "env": { "TOKEN": "abc" },
                        "access": "read",
                        "readOnlyHint": true,
                        "tools": { "allow": ["read_file"], "deny": ["write_file"] }
                    }
                }
            }
        }
        """);

        var entry = Assert.Single(settings.Hooks!.PreToolUse!);
        Assert.Equal("bash", entry.Matcher);
        var command = Assert.Single(entry.Hooks!);
        Assert.Equal("command", command.Type);
        Assert.Equal("./check.sh", command.Command);
        Assert.Equal(10, command.Timeout);

        var server = settings.Mcp!.Servers!["fs"];
        Assert.Equal("npx", server.Command);
        Assert.Equal(new[] { "-y", "server-fs" }, server.Args);
        Assert.Equal("http://localhost:1234", server.Url);
        Assert.Equal("abc", server.Env!["TOKEN"]);
        Assert.Equal("read", server.Access);
        Assert.True(server.ReadOnlyHint);
        Assert.Equal(new[] { "read_file" }, server.Tools!.Allow);
        Assert.Equal(new[] { "write_file" }, server.Tools!.Deny);
    }
}
