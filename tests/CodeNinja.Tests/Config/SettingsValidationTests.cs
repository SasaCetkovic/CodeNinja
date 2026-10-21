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
    [InlineData("""{ "agents": { "runners": { "reviewer": "claude", "*": "gemini" } } }""", "agents.runners.*")]
    [InlineData("""{ "agents": { "routing": { "policy": "cheapest" } } }""", "agents.routing.policy")]
    [InlineData("""{ "agents": { "routing": { "deniedProviders": [""] } } }""", "agents.routing.deniedProviders")]
    [InlineData("""{ "agents": { "routing": { "ceiling": 1 } } }""", "agents.routing.ceiling")]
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
    [InlineData("""{ "profiles": [ { "name": "sub", "type": "main", "provider": "chatgpt", "model": "m", "protocol": "chat-completions" } ] }""",
        "profiles[0].protocol")]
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

    /// <summary>
    /// The I/O matrix's invalid-element row: each broken <c>profiles</c> element fails naming the file and
    /// <c>profiles[&lt;i&gt;].&lt;key&gt;</c>, and the keys of the old object form get a hint.
    /// </summary>
    [Theory]
    [InlineData("""{ "type": "main", "provider": "zhipu", "model": "m" }""", "profiles[1].name", "Missing required key 'profiles[1].name'")]
    [InlineData("""{ "name": " ", "type": "main", "provider": "zhipu", "model": "m" }""", "profiles[1].name", "non-blank")]
    [InlineData("""{ "name": "x", "provider": "zhipu", "model": "m" }""", "profiles[1].type", "Missing required key")]
    [InlineData("""{ "name": "x", "type": "Main", "provider": "zhipu", "model": "m" }""", "profiles[1].type", "Expected 'main' or 'sub'")]
    [InlineData("""{ "name": "x", "type": "main", "model": "m" }""", "profiles[1].provider", "Missing required key")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu" }""", "profiles[1].model", "Missing required key")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "acme", "model": "m" }""", "profiles[1].provider",
        "Unknown provider 'acme'; expected 'zhipu', 'deepseek', 'moonshot', 'dashscope', 'fireworks', 'anthropic', 'chatgpt', 'claude', 'agy', 'codex' or 'opencode', or set 'endpoint' for a custom provider")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "codex" }""", "profiles[1].type", "type must be 'sub'")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "claude", "endpoint": "https://e" }""", "profiles[1].endpoint", "not allowed")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "agy", "model": "m", "loopLimit": 3 }""", "profiles[1].loopLimit", "not allowed")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "opencode", "effort": "high" }""", "profiles[1].model", "variant")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "codex", "model": " " }""", "profiles[1].model", "non-blank")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "claude", "effort": "" }""", "profiles[1].effort", "non-blank")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "opencode", "model": "", "effort": "high" }""", "profiles[1].model", "non-blank")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "acme", "model": "m", "endpoint": " " }""", "profiles[1].endpoint", "non-blank")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "chatgpt", "model": "m", "apiKey": "k" }""", "profiles[1].apiKey", "codeninja login chatgpt")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "chatgpt", "model": "m", "protocol": "anthropic" }""", "profiles[1].protocol", "needs protocol 'responses'")]
    [InlineData("""{ "name": "A", "type": "main", "provider": "zhipu", "model": "m" }""", "profiles[1].name", "already used by profiles[0]")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "cost": "cheap" }""", "profiles[1].cost",
        "Expected 'subscription', 'economy', 'standard' or 'premium'")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "modelId": "m" }""", "profiles[1].modelId", "'modelId' is now 'model'")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "reasoningEffort": "high" }""", "profiles[1].reasoningEffort",
        "'reasoningEffort' is now 'effort'")]
    [InlineData("""{ "name": "x", "type": "main", "provider": { "endpoint": "https://e" }, "model": "m" }""", "profiles[1].provider",
        "'provider' is now a provider name")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "protocol": "grpc" }""", "profiles[1].protocol", "not supported")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "mode": "edit" }""", "profiles[1].mode", "Unknown key 'mode'")]
    [InlineData("""[]""", "profiles[1]", "Expected Object value")]
    public void AnInvalidProfileElement_FailsNamingItsIndexedKey(string element, string key, string reason)
    {
        var ex = Assert.Throws<SettingsValidationException>(() =>
            LoadFile($$"""{ "profiles": [ { "name": "a", "type": "main", "provider": "zhipu", "model": "m" }, {{element}} ] }"""));

        Assert.Equal(key, ex.Key);
        Assert.Contains(reason, ex.Reason);
    }

    /// <summary>The I/O matrix's old-object-form row: the message says profiles are an array of named objects and points to the README.</summary>
    [Fact]
    public void TheOldObjectForm_FailsAtProfiles_PointingToTheReadme()
    {
        var ex = Assert.Throws<SettingsValidationException>(() =>
            LoadFile("""{ "profiles": { "x": { "modelId": "m", "provider": { "endpoint": "https://e" } } } }"""));

        Assert.Equal("profiles", ex.Key);
        Assert.Equal("profiles are now an array of objects, each with a 'name' (see 'Model profiles' in README.md; " +
                     "'codeninja profiles defaults' prints the shipped ones)", ex.Reason);
    }

    [Fact]
    public void ValidProfileElements_Load_InFileOrder_WithEveryKey()
    {
        var settings = LoadFile("""
            { "profiles": [
              { "name": "fast", "type": "sub", "provider": "deepseek", "model": "deepseek-flash", "effort": "high", "cost": "economy",
                "description": "Quick edits." },
              { "name": "mine", "type": "main", "provider": "acme", "endpoint": "https://acme.example/v1", "apiKey": "${ACME_KEY}",
                "model": "acme-1", "protocol": "Responses", "sampling": { "temperature": 0.5 }, "promptVariant": "glm",
                "editFormat": "searchReplace", "extras": { "top_k": 5 }, "contextWindow": 1000, "loopLimit": 2 },
              { "name": "cx", "type": "sub", "provider": "codex" },
              { "name": "oc", "type": "sub", "provider": "opencode", "model": "fireworks-ai/x", "effort": "high" },
              { "name": "sol", "type": "main", "provider": "chatgpt", "model": "gpt", "protocol": "responses" },
              { "name": "sol-blank", "type": "main", "provider": "chatgpt", "model": "gpt", "protocol": " " }
            ] }
            """);

        Assert.Equal(["fast", "mine", "cx", "oc", "sol", "sol-blank"], settings.Profiles!.Select(p => p.Name));

        // A blank protocol keeps the chatgpt provider's.
        Assert.Equal(Profile.ResponsesProtocol, ProfileResolver.ResolveProfile(settings.Profiles![5]).Protocol);
        Assert.Equal(new Profile("fast", "sub", "deepseek", "deepseek-flash", "high", "economy", "Quick edits."), settings.Profiles![0]);
        var mine = settings.Profiles![1];
        Assert.Equal(("acme", "https://acme.example/v1", "${ACME_KEY}", "Responses", 1000, 2),
            (mine.Provider, mine.Endpoint, mine.ApiKey, mine.Protocol, mine.ContextWindow, mine.LoopLimit));
        Assert.True(settings.Profiles[2].IsHarness);
        Assert.True(settings.Profiles[2].IsSub);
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
