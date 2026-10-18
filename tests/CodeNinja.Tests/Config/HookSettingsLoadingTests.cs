using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Hook settings across the CodeNinja and Claude layers: the precedence order of the concatenated hooks, the
/// <c>claude.hooks</c> switch and the non-fatal handling of a Claude settings file without readable hooks.
/// </summary>
public class HookSettingsLoadingTests
{
    [Fact]
    public void Load_WithAllLayersConfigured_ConcatenatesInExactPrecedenceOrder()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_hook_test_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        string projectDir = Path.Combine(tempDir, "project");

        try
        {
            // 1. User Claude: ~/.claude/settings.json
            Directory.CreateDirectory(Path.Combine(homeDir, ".claude"));
            File.WriteAllText(Path.Combine(homeDir, ".claude", "settings.json"), """
            {
                "hooks": {
                    "PreToolUse": [
                        { "matcher": "Bash", "hooks": [ { "command": "echo user-claude" } ] }
                    ]
                }
            }
            """);

            // 2. User XDG: $XDG_CONFIG_HOME/codeninja/settings.json
            Directory.CreateDirectory(Path.Combine(xdgDir, "codeninja"));
            File.WriteAllText(Path.Combine(xdgDir, "codeninja", "settings.json"), """
            {
                "hooks": {
                    "preToolUse": [
                        { "matcher": "Bash", "hooks": [ { "command": "echo user-xdg" } ] }
                    ]
                }
            }
            """);

            // 3. Project Claude: .claude/settings.json
            Directory.CreateDirectory(Path.Combine(projectDir, ".claude"));
            File.WriteAllText(Path.Combine(projectDir, ".claude", "settings.json"), """
            {
                "hooks": {
                    "PreToolUse": [
                        { "matcher": "Bash", "hooks": [ { "command": "echo project-claude" } ] }
                    ]
                }
            }
            """);

            // 4. Project: .codeninja/settings.json
            Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), """
            {
                "hooks": {
                    "preToolUse": [
                        { "matcher": "Bash", "hooks": [ { "command": "echo project" } ] }
                    ]
                }
            }
            """);

            // 5. Project Local Claude: .claude/settings.local.json
            File.WriteAllText(Path.Combine(projectDir, ".claude", "settings.local.json"), """
            {
                "hooks": {
                    "PreToolUse": [
                        { "matcher": "Bash", "hooks": [ { "command": "echo local-claude" } ] }
                    ]
                }
            }
            """);

            // 6. Project Local: .codeninja/settings.local.json
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.local.json"), """
            {
                "hooks": {
                    "preToolUse": [
                        { "matcher": "Bash", "hooks": [ { "command": "echo local" } ] }
                    ]
                }
            }
            """);

            // Load all layers
            var loaded = SinkLoggers.UnloggedSettings.Load(
                projectRoot: projectDir,
                cliOverrides: null,
                xdgConfigHomeOverride: xdgDir,
                userHomeOverride: homeDir);

            var preToolHooks = loaded.Hooks?.PreToolUse;
            Assert.NotNull(preToolHooks);
            Assert.Equal(6, preToolHooks.Count);

            // Exact precedence order: local > local-claude > project > project-claude > user-xdg > user-claude
            Assert.Equal("echo local", preToolHooks[0].Hooks![0].Command);
            Assert.Equal("echo local-claude", preToolHooks[1].Hooks![0].Command);
            Assert.Equal("echo project", preToolHooks[2].Hooks![0].Command);
            Assert.Equal("echo project-claude", preToolHooks[3].Hooks![0].Command);
            Assert.Equal("echo user-xdg", preToolHooks[4].Hooks![0].Command);
            Assert.Equal("echo user-claude", preToolHooks[5].Hooks![0].Command);

            // With CLI flag overrides prepended
            var cliOverrides = new Settings(
                Hooks: new HookSettings(
                    PreToolUse: new List<HookMatcherEntry>
                    {
                        new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "echo cli") })
                    }
                )
            );

            var loadedWithCli = SinkLoggers.UnloggedSettings.Load(
                projectRoot: projectDir,
                cliOverrides: cliOverrides,
                xdgConfigHomeOverride: xdgDir,
                userHomeOverride: homeDir);

            var preToolCli = loadedWithCli.Hooks?.PreToolUse;
            Assert.NotNull(preToolCli);
            Assert.Equal(7, preToolCli.Count);
            Assert.Equal("echo cli", preToolCli[0].Hooks![0].Command);
            Assert.Equal("echo local", preToolCli[1].Hooks![0].Command);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Theory]
    [InlineData("project")]
    [InlineData("cli")]
    public void Load_WhenClaudeHooksIsFalse_OmitsClaudeHooksAcrossAllLayers(string where)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_hook_test_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        string projectDir = Path.Combine(tempDir, "project");

        try
        {
            Directory.CreateDirectory(Path.Combine(homeDir, ".claude"));
            File.WriteAllText(Path.Combine(homeDir, ".claude", "settings.json"), """
            {
                "hooks": {
                    "PreToolUse": [ { "hooks": [ { "command": "echo user-claude" } ] } ]
                }
            }
            """);

            Directory.CreateDirectory(Path.Combine(projectDir, ".claude"));
            File.WriteAllText(Path.Combine(projectDir, ".claude", "settings.json"), """
            {
                "hooks": {
                    "PreToolUse": [ { "hooks": [ { "command": "echo project-claude" } ] } ]
                }
            }
            """);

            Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
            string claudeKey = where == "project" ? "\"claude\": { \"hooks\": false }," : "";
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), $$"""
            {
                {{claudeKey}}
                "hooks": {
                    "preToolUse": [ { "hooks": [ { "command": "echo project" } ] } ]
                }
            }
            """);

            var loaded = SinkLoggers.UnloggedSettings.Load(
                projectRoot: projectDir,
                cliOverrides: where == "cli" ? new Settings(Claude: new ClaudeSettings(Hooks: false)) : null,
                xdgConfigHomeOverride: xdgDir,
                userHomeOverride: homeDir);

            var preToolHooks = loaded.Hooks?.PreToolUse;
            Assert.NotNull(preToolHooks);
            Assert.Single(preToolHooks);
            Assert.Equal("echo project", preToolHooks[0].Hooks![0].Command);
            Assert.False(loaded.Claude?.Hooks);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // A Claude settings file CodeNinja cannot read hooks from never fails the load: it warns on stderr and records one
    // "hook" diagnostic naming the file; one without hooks is silently skipped.
    [Theory]
    [InlineData("{ malformed json: true }", true)]
    [InlineData("""{ "hooks": { "preToolUse": [ { "matcher": "Bash", "hooks": [ { "command": "echo 1", "timeout": "30" } ] } ] } }""", true)]
    [InlineData("""{ "hooks": "not an object" }""", true)]
    [InlineData("""{ "hooks": [1, 2, 3] }""", true)]
    [InlineData("""[ { "hooks": {} } ]""", true)]
    [InlineData("""{ "other": true, "env": { "FOO": "bar" } }""", false)]
    public void Load_WithMalformedClaudeSettings_SucceedsNonFatally_AndEmitsWarningAndDiagnostic(string claudeJson, bool warns)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "test_malformed_claude_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        try
        {
            Directory.CreateDirectory(homeDir);
            Directory.CreateDirectory(Path.Combine(tempDir, ".claude"));
            string claudeFile = Path.Combine(tempDir, ".claude", "settings.json");
            File.WriteAllText(claudeFile, claudeJson);

            Directory.CreateDirectory(Path.Combine(tempDir, ".codeninja"));
            File.WriteAllText(Path.Combine(tempDir, ".codeninja", "settings.json"), """
            {
                "tools": {
                    "timeoutSeconds": 45
                }
            }
            """);

            var stderr = new StringWriter();
            var diagnostics = new TestDiagnosticsSink();

            var loaded = new SettingsLoader(diagnostics.LoggerFor<SettingsLoader>()).Load(tempDir, xdgConfigHomeOverride: xdgDir, userHomeOverride: homeDir, stderr: stderr);

            Assert.Equal(45, loaded.Tools?.TimeoutSeconds);
            Assert.Null(loaded.Hooks?.PreToolUse);
            if (!warns)
            {
                Assert.Empty(stderr.ToString());
                Assert.Empty(diagnostics.Entries);
                return;
            }

            Assert.Contains(claudeFile, stderr.ToString());
            var entry = Assert.Single(diagnostics.Entries);
            Assert.Equal("hook", entry.Kind);

            var doc = JsonDocument.Parse(JsonSerializer.Serialize(entry.Fields, TestJson.Options));
            Assert.Equal(Path.GetFullPath(claudeFile), doc.RootElement.GetProperty("file").GetString());
            Assert.Equal("hooks", doc.RootElement.GetProperty("key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private sealed class TestDiagnosticsSink : IDiagnosticsSink
    {
        public List<(string Kind, object Fields)> Entries { get; } = new();

        public void Write(string kind, JsonObject fields)
        {
            Entries.Add((kind, fields));
        }

        public void Write(string kind, IDiagnosticFields fields)
        {
            Write(kind, fields.ToJsonObject());
        }
    }
}
