using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class SettingsKeyPresenceAndNestedValidationTests
{
    private static Settings LoadLayers(string? userJson, string? projectJson)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_test_" + Guid.NewGuid().ToString("N"));
        string xdgDir = Path.Combine(tempDir, "xdg");
        string homeDir = Path.Combine(tempDir, "home");
        string projectDir = Path.Combine(tempDir, "project");
        Directory.CreateDirectory(Path.Combine(xdgDir, "codeninja"));
        Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
        Directory.CreateDirectory(homeDir);

        try
        {
            if (userJson != null)
            {
                File.WriteAllText(Path.Combine(xdgDir, "codeninja", "settings.json"), userJson);
            }

            if (projectJson != null)
            {
                File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), projectJson);
            }

            return SettingsLoader.Load(projectDir, xdgConfigHomeOverride: xdgDir, userHomeOverride: homeDir);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    private static SettingsValidationException AssertFileThrows(string json)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, json);
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(tempFile));
            Assert.Equal(tempFile, ex.FilePath);
            Assert.Contains(tempFile, ex.Message);
            return ex;
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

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

    [Fact]
    public void Load_HigherLayerJevPreviewFalse_DisablesLowerTrue()
    {
        var loaded = LoadLayers(
            """{ "jev": { "preview": true } }""",
            """{ "jev": { "preview": false } }""");

        Assert.False(loaded.Jev?.Preview);
    }

    [Fact]
    public void Load_HigherLayerEmptyJev_KeepsLowerValues()
    {
        var loaded = LoadLayers(
            """{ "jev": { "preview": true, "timeout": 5, "model": "m" } }""",
            """{ "jev": {} }""");

        Assert.True(loaded.Jev?.Preview);
        Assert.Equal(5, loaded.Jev?.Timeout);
        Assert.Equal("m", loaded.Jev?.Model);
    }

    [Fact]
    public void Load_JevKeysMatchCaseInsensitively()
    {
        var loaded = LoadLayers(
            """{ "jev": { "Timeout": 7 } }""",
            """{ "jev": { "PREVIEW": true } }""");

        Assert.Equal(7, loaded.Jev?.Timeout);
        Assert.True(loaded.Jev?.Preview);
        Assert.Equal("jev-latest", loaded.Jev?.Model);
    }

    [Fact]
    public void Load_NoLayerSetsJevKeys_UsesBuiltInDefaults()
    {
        var loaded = LoadLayers(
            """{ "defaultProfile": "x" }""",
            """{ "jev": {} }""");

        Assert.Equal(2, loaded.Jev?.Timeout);
        Assert.False(loaded.Jev?.Preview);
        Assert.Equal("jev-latest", loaded.Jev?.Model);
    }

    [Fact]
    public void Load_HigherLayerEmptyDecisionPoint_KeepsLowerThreshold()
    {
        var loaded = LoadLayers(
            """{ "jev": { "rerank": { "threshold": 0.7 } } }""",
            """{ "jev": { "rerank": {} } }""");

        Assert.Equal(0.7, loaded.Jev?.Rerank?.Threshold);
    }

    [Fact]
    public void Load_ClaudeKeysMergeByPresence()
    {
        var loaded = LoadLayers(
            """{ "claude": { "skills": false } }""",
            """{ "claude": { "agents": false } }""");

        Assert.False(loaded.Claude?.Skills);
        Assert.False(loaded.Claude?.Agents);
        Assert.True(loaded.Claude?.Hooks);
    }

    [Fact]
    public void Validate_HookCommandTypo_ThrowsWithIndexedPath()
    {
        var ex = AssertFileThrows("""
        { "hooks": { "preToolUse": [ { "matcher": "bash", "hooks": [ { "type": "command", "command": "x", "timout": 5 } ] } ] } }
        """);

        Assert.Equal("hooks.preToolUse[0].hooks[0].timout", ex.Key);
    }

    [Fact]
    public void Validate_HookMatcherTypo_ThrowsNamingKey()
    {
        var ex = AssertFileThrows("""
        { "hooks": { "stop": [ { "matchr": "*" } ] } }
        """);

        Assert.Equal("hooks.stop[0].matchr", ex.Key);
        Assert.Contains("matchr", ex.Message);
    }

    [Fact]
    public void Validate_HookEntryNotObject_Throws()
    {
        var ex = AssertFileThrows("""{ "hooks": { "stop": [ "echo" ] } }""");
        Assert.Equal("hooks.stop[0]", ex.Key);
    }

    [Fact]
    public void Validate_McpServerTypo_Throws()
    {
        var ex = AssertFileThrows("""
        { "mcp": { "servers": { "fs": { "comand": "npx" } } } }
        """);

        Assert.Equal("mcp.servers.fs.comand", ex.Key);
    }

    [Fact]
    public void Validate_McpServerToolsTypo_Throws()
    {
        var ex = AssertFileThrows("""
        { "mcp": { "servers": { "fs": { "command": "npx", "tools": { "alow": ["read"] } } } } }
        """);

        Assert.Equal("mcp.servers.fs.tools.alow", ex.Key);
    }

    [Fact]
    public void Validate_McpServerArgsNotStrings_Throws()
    {
        var ex = AssertFileThrows("""
        { "mcp": { "servers": { "fs": { "args": [1] } } } }
        """);

        Assert.Equal("mcp.servers.fs.args", ex.Key);
    }

    [Theory]
    [InlineData("""{ "mcp": { "servers": { "fs": "npx" } } }""", "mcp.servers.fs")]
    [InlineData("""{ "mcp": { "servers": { "fs": { "env": "x" } } } }""", "mcp.servers.fs.env")]
    [InlineData("""{ "mcp": { "servers": { "fs": { "env": { "TOKEN": 1 } } } } }""", "mcp.servers.fs.env.TOKEN")]
    [InlineData("""{ "mcp": { "servers": { "fs": { "tools": [] } } } }""", "mcp.servers.fs.tools")]
    public void Validate_McpServerWrongValueKind_Throws(string json, string expectedKey)
    {
        var ex = AssertFileThrows(json);
        Assert.Equal(expectedKey, ex.Key);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"100\"")]
    [InlineData("true")]
    public void Validate_MaxResultCharsNotPositiveInteger_Throws(string value)
    {
        var ex = AssertFileThrows($$"""{ "tools": { "maxResultChars": {{value}} } }""");

        Assert.Equal("tools.maxResultChars", ex.Key);
        Assert.Contains("positive integer", ex.Message);
    }

    [Fact]
    public void Validate_MaxResultCharsOne_Loads()
    {
        var settings = LoadFile("""{ "tools": { "maxResultChars": 1 } }""");
        Assert.Equal(1, settings.Tools?.MaxResultChars);
    }

    [Theory]
    [InlineData("""{ "profiles": { "p": { "provider": { "endpont": "http://x" } } } }""", "profiles.p.provider.endpont")]
    [InlineData("""{ "profiles": { "p": { "sampling": { "topp_": 0.9 } } } }""", "profiles.p.sampling.topp_")]
    [InlineData("""{ "jev": { "rerank": { "treshold": 0.5 } } }""", "jev.rerank.treshold")]
    [InlineData("""{ "mcp": { "server": {} } }""", "mcp.server")]
    [InlineData("""{ "hooks": { "postToolUseX": [] } }""", "hooks.postToolUseX")]
    public void Validate_NestedUnknownKey_ThrowsWithDottedPath(string json, string expectedKey)
    {
        var ex = AssertFileThrows(json);

        Assert.Equal(expectedKey, ex.Key);
        Assert.Contains("Unknown key", ex.Message);
        Assert.Contains($"'{expectedKey}'", ex.Message);
    }

    [Theory]
    [InlineData("""{ "profiles": { "p": "deepseek" } }""", "profiles.p")]
    [InlineData("""{ "hooks": { "stop": { "matcher": "*" } } }""", "hooks.stop")]
    [InlineData("""{ "hooks": { "stop": [ { "hooks": [ "echo" ] } ] } }""", "hooks.stop[0].hooks[0]")]
    public void Validate_NestedWrongShape_ThrowsNamingPath(string json, string expectedKey)
    {
        var ex = AssertFileThrows(json);

        Assert.Equal(expectedKey, ex.Key);
        Assert.Contains(expectedKey, ex.Message);
    }

    [Theory]
    [InlineData("""{ "jev": { "preview": null } }""", "jev.preview")]
    [InlineData("""{ "claude": { "skills": null } }""", "claude.skills")]
    [InlineData("""{ "defaultProfile": null }""", "defaultProfile")]
    [InlineData("""{ "tools": null }""", "tools")]
    [InlineData("""{ "profiles": { "p": null } }""", "profiles.p")]
    public void Validate_NullValue_ThrowsNamingKey(string json, string expectedKey)
    {
        var ex = AssertFileThrows(json);

        Assert.Equal(expectedKey, ex.Key);
        Assert.Contains($"'{expectedKey}'", ex.Message);
    }

    [Theory]
    [InlineData("2147483648")]
    [InlineData("3000000000")]
    [InlineData("1e3")]
    public void Validate_MaxResultCharsOutOfInt32OrNonIntegerLiteral_Throws(string value)
    {
        var ex = AssertFileThrows($$"""{ "tools": { "maxResultChars": {{value}} } }""");

        Assert.Equal("tools.maxResultChars", ex.Key);
        Assert.Contains("positive integer", ex.Message);
    }

    [Fact]
    public void Validate_MaxResultCharsInt32Max_Loads()
    {
        var settings = LoadFile("""{ "tools": { "maxResultChars": 2147483647 } }""");
        Assert.Equal(int.MaxValue, settings.Tools?.MaxResultChars);
    }

    [Fact]
    public void Load_HigherLayerClaudeSkillsTrue_OverridesLowerExplicitFalse()
    {
        var loaded = LoadLayers(
            """{ "claude": { "skills": false } }""",
            """{ "claude": { "skills": true } }""");

        Assert.True(loaded.Claude?.Skills);
    }

    [Fact]
    public void Load_HigherLayerClaudeSkillsFalse_OverridesLowerExplicitTrue()
    {
        var loaded = LoadLayers(
            """{ "claude": { "skills": true } }""",
            """{ "claude": { "skills": false } }""");

        Assert.False(loaded.Claude?.Skills);
    }

    [Fact]
    public void Load_HigherLayerJevPreviewTrue_OverridesLowerExplicitFalse()
    {
        var loaded = LoadLayers(
            """{ "jev": { "preview": false } }""",
            """{ "jev": { "preview": true } }""");

        Assert.True(loaded.Jev?.Preview);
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
