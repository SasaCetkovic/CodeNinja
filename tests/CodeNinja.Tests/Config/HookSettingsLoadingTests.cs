using System.Text.Json;
using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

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
            var loaded = SettingsLoader.Load(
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

            var loadedWithCli = SettingsLoader.Load(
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

    [Fact]
    public void Load_WhenClaudeHooksIsFalse_OmitsClaudeHooksAcrossAllLayers()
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
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), """
            {
                "claude": {
                    "hooks": false
                },
                "hooks": {
                    "preToolUse": [ { "hooks": [ { "command": "echo project" } ] } ]
                }
            }
            """);

            var loaded = SettingsLoader.Load(
                projectRoot: projectDir,
                cliOverrides: null,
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

    [Fact]
    public void Load_WhenClaudeHooksDisabledInCliOverrides_OmitsClaudeHooks()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_hook_test_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string projectDir = Path.Combine(tempDir, "project");

        try
        {
            Directory.CreateDirectory(Path.Combine(projectDir, ".claude"));
            File.WriteAllText(Path.Combine(projectDir, ".claude", "settings.json"), """
            {
                "hooks": {
                    "PreToolUse": [ { "hooks": [ { "command": "echo claude-hook" } ] } ]
                }
            }
            """);

            Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), """
            {
                "hooks": {
                    "preToolUse": [ { "hooks": [ { "command": "echo codeninja-hook" } ] } ]
                }
            }
            """);

            var cliOverrides = new Settings(Claude: new ClaudeSettings(Hooks: false));
            var loaded = SettingsLoader.Load(
                projectRoot: projectDir,
                cliOverrides: cliOverrides,
                userHomeOverride: homeDir);

            var hooks = loaded.Hooks?.PreToolUse;
            Assert.NotNull(hooks);
            Assert.Single(hooks);
            Assert.Equal("echo codeninja-hook", hooks[0].Hooks![0].Command);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Load_ClaudeSettingsParseErrors_AreIgnoredGracefully()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_hook_test_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string projectDir = Path.Combine(tempDir, "project");

        try
        {
            Directory.CreateDirectory(Path.Combine(projectDir, ".claude"));
            File.WriteAllText(Path.Combine(projectDir, ".claude", "settings.json"), "{ invalid-json-syntax }");

            Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), """
            {
                "hooks": {
                    "preToolUse": [ { "hooks": [ { "command": "echo project" } ] } ]
                }
            }
            """);

            // Must not throw
            var loaded = SettingsLoader.Load(
                projectRoot: projectDir,
                userHomeOverride: homeDir);

            Assert.NotNull(loaded.Hooks?.PreToolUse);
            Assert.Single(loaded.Hooks!.PreToolUse!);
            Assert.Equal("echo project", loaded.Hooks.PreToolUse[0].Hooks![0].Command);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Load_InvalidJsonInCodeNinjaSettings_ThrowsSettingsValidationException()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_hook_test_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        string projectDir = Path.Combine(tempDir, "project");

        try
        {
            Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), "{ invalid-json-syntax }");

            var ex = Assert.Throws<SettingsValidationException>(() =>
                SettingsLoader.Load(projectRoot: projectDir, xdgConfigHomeOverride: xdgDir, userHomeOverride: homeDir));
            Assert.Equal(Path.Combine(projectDir, ".codeninja", "settings.json"), ex.FilePath);
            Assert.Equal("syntax", ex.Key);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Load_HookScalars_PreservedWhenHigherTierOmitsThem()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_hook_test_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        string projectDir = Path.Combine(tempDir, "project");

        try
        {
            Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
            // Project specifies askDefault and maxStopContinuations
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"), """
            {
                "hooks": {
                    "askDefault": "deny",
                    "maxStopContinuations": 5,
                    "sessionStart": [ { "hooks": [ { "command": "echo project-start" } ] } ]
                }
            }
            """);

            // Local only specifies preToolUse (omits askDefault and maxStopContinuations)
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.local.json"), """
            {
                "hooks": {
                    "preToolUse": [ { "hooks": [ { "command": "echo local-pre" } ] } ]
                }
            }
            """);

            var loaded = SettingsLoader.Load(
                projectRoot: projectDir,
                xdgConfigHomeOverride: xdgDir,
                userHomeOverride: homeDir);

            Assert.Equal("deny", loaded.Hooks?.AskDefault);
            Assert.Equal(5, loaded.Hooks?.MaxStopContinuations);
            Assert.Single(loaded.Hooks!.SessionStart!);
            Assert.Single(loaded.Hooks!.PreToolUse!);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void ResolveUserConfigPath_IgnoresEnvXdgConfigHome_WhenUserHomeOverrideProvided()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/custom/env/xdg");
            string customHome = "/my/custom/home";

            string resolved = SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride: null, userHomeOverride: customHome);

            Assert.Equal(Path.Combine(customHome, ".config", "codeninja", "settings.json"), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }

    [Fact]
    public void Load_PreservesExplicitZeroForMaxStopContinuations()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "test_zero_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".codeninja"));
            File.WriteAllText(Path.Combine(tempDir, ".codeninja", "settings.json"), """
            {
                "hooks": {
                    "maxStopContinuations": 0
                }
            }
            """);

            var loaded = SettingsLoader.Load(tempDir, xdgConfigHomeOverride: xdgDir, userHomeOverride: homeDir);
            Assert.Equal(0, loaded.Hooks?.MaxStopContinuations);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void Load_ClaudeHooks_CaseInsensitiveKeySupported()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "test_case_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        string xdgDir = Path.Combine(tempDir, "xdg_config");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".claude"));
            File.WriteAllText(Path.Combine(tempDir, ".claude", "settings.json"), """
            {
                "HOOKS": {
                    "PreToolUse": [ { "hooks": [ { "command": "echo uppercase-hooks" } ] } ]
                }
            }
            """);

            var loaded = SettingsLoader.Load(tempDir, xdgConfigHomeOverride: xdgDir, userHomeOverride: homeDir);
            Assert.NotNull(loaded.Hooks?.PreToolUse);
            Assert.Equal("echo uppercase-hooks", loaded.Hooks!.PreToolUse![0].Hooks![0].Command);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void LoadClaudeHooks_InvalidJsonSyntax_WritesWarningAndDiagnostic_ReturnsNullNonFatally()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, "{ invalid json syntax ");

            var stderr = new StringWriter();
            var diagnostics = new TestHookDiagnostics();

            var hooks = SettingsLoader.LoadClaudeHooks(tempFile, stderr, diagnostics);

            Assert.Null(hooks);

            string stderrOutput = stderr.ToString();
            Assert.Contains("Warning: Failed to parse Claude settings file", stderrOutput);
            Assert.Contains(tempFile, stderrOutput);
            Assert.Contains("(key 'hooks'):", stderrOutput);

            Assert.Single(diagnostics.Entries);
            var entry = diagnostics.Entries[0];
            Assert.Equal("hook", entry.Kind);

            var doc = JsonDocument.Parse(JsonSerializer.Serialize(entry.Fields));
            Assert.Equal(Path.GetFullPath(tempFile), doc.RootElement.GetProperty("file").GetString());
            Assert.Equal("hooks", doc.RootElement.GetProperty("key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadClaudeHooks_MismatchedFieldTypes_WritesWarningAndDiagnostic_ReturnsNullNonFatally()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "hooks": {
                    "preToolUse": [
                        {
                            "matcher": "Bash",
                            "hooks": [
                                { "command": "echo 1", "timeout": "30" }
                            ]
                        }
                    ]
                }
            }
            """);

            var stderr = new StringWriter();
            var diagnostics = new TestHookDiagnostics();

            var hooks = SettingsLoader.LoadClaudeHooks(tempFile, stderr, diagnostics);

            Assert.Null(hooks);

            string stderrOutput = stderr.ToString();
            Assert.Contains("Warning: Failed to parse Claude settings file", stderrOutput);
            Assert.Contains(tempFile, stderrOutput);
            Assert.Contains("(key 'hooks'):", stderrOutput);

            Assert.Single(diagnostics.Entries);
            var entry = diagnostics.Entries[0];
            Assert.Equal("hook", entry.Kind);

            var doc = JsonDocument.Parse(JsonSerializer.Serialize(entry.Fields));
            Assert.Equal(Path.GetFullPath(tempFile), doc.RootElement.GetProperty("file").GetString());
            Assert.Equal("hooks", doc.RootElement.GetProperty("key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData("\"not an object\"")]
    [InlineData("123")]
    [InlineData("[1, 2, 3]")]
    [InlineData("true")]
    public void LoadClaudeHooks_NonObjectHooks_WritesWarningAndDiagnostic_ReturnsNullNonFatally(string invalidHooksValue)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "hooks": {{invalidHooksValue}}
            }
            """);

            var stderr = new StringWriter();
            var diagnostics = new TestHookDiagnostics();

            var hooks = SettingsLoader.LoadClaudeHooks(tempFile, stderr, diagnostics);

            Assert.Null(hooks);

            string stderrOutput = stderr.ToString();
            Assert.Contains("Warning: Failed to parse Claude settings file", stderrOutput);
            Assert.Contains(tempFile, stderrOutput);
            Assert.Contains("(key 'hooks'):", stderrOutput);

            Assert.Single(diagnostics.Entries);
            var entry = diagnostics.Entries[0];
            Assert.Equal("hook", entry.Kind);

            var doc = JsonDocument.Parse(JsonSerializer.Serialize(entry.Fields));
            Assert.Equal(Path.GetFullPath(tempFile), doc.RootElement.GetProperty("file").GetString());
            Assert.Equal("hooks", doc.RootElement.GetProperty("key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadClaudeHooks_NonObjectRoot_WritesWarningAndDiagnostic_ReturnsNullNonFatally()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, "[ { \"hooks\": {} } ]");

            var stderr = new StringWriter();
            var diagnostics = new TestHookDiagnostics();

            var hooks = SettingsLoader.LoadClaudeHooks(tempFile, stderr, diagnostics);

            Assert.Null(hooks);

            string stderrOutput = stderr.ToString();
            Assert.Contains("Warning: Failed to parse Claude settings file", stderrOutput);
            Assert.Contains(tempFile, stderrOutput);
            Assert.Contains("(key 'hooks'):", stderrOutput);

            Assert.Single(diagnostics.Entries);
            var entry = diagnostics.Entries[0];
            Assert.Equal("hook", entry.Kind);

            var doc = JsonDocument.Parse(JsonSerializer.Serialize(entry.Fields));
            Assert.Equal(Path.GetFullPath(tempFile), doc.RootElement.GetProperty("file").GetString());
            Assert.Equal("hooks", doc.RootElement.GetProperty("key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadClaudeHooks_ValidSettingsWithoutHooks_ReturnsNull_NoWarningOrDiagnostic()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "other": true,
                "env": {
                    "FOO": "bar"
                }
            }
            """);

            var stderr = new StringWriter();
            var diagnostics = new TestHookDiagnostics();

            var hooks = SettingsLoader.LoadClaudeHooks(tempFile, stderr, diagnostics);

            Assert.Null(hooks);
            Assert.Empty(stderr.ToString());
            Assert.Empty(diagnostics.Entries);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Load_WithMalformedClaudeSettings_SucceedsNonFatally_AndEmitsWarningAndDiagnostic()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "test_malformed_claude_" + Guid.NewGuid().ToString("N"));
        string homeDir = Path.Combine(tempDir, "user_home");
        try
        {
            Directory.CreateDirectory(homeDir);
            Directory.CreateDirectory(Path.Combine(tempDir, ".claude"));
            string claudeFile = Path.Combine(tempDir, ".claude", "settings.json");
            File.WriteAllText(claudeFile, "{ malformed json: true }");

            Directory.CreateDirectory(Path.Combine(tempDir, ".codeninja"));
            File.WriteAllText(Path.Combine(tempDir, ".codeninja", "settings.json"), """
            {
                "tools": {
                    "timeoutSeconds": 45
                }
            }
            """);

            var stderr = new StringWriter();
            var diagnostics = new TestHookDiagnostics();

            var loaded = SettingsLoader.Load(tempDir, userHomeOverride: homeDir, stderr: stderr, diagnostics: diagnostics);

            Assert.NotNull(loaded);
            Assert.Equal(45, loaded.Tools?.TimeoutSeconds);

            string stderrOutput = stderr.ToString();
            Assert.Contains("Warning: Failed to parse Claude settings file", stderrOutput);
            Assert.Contains(claudeFile, stderrOutput);
            Assert.Contains("(key 'hooks'):", stderrOutput);

            Assert.Single(diagnostics.Entries);
            Assert.Equal("hook", diagnostics.Entries[0].Kind);

            var doc = JsonDocument.Parse(JsonSerializer.Serialize(diagnostics.Entries[0].Fields));
            Assert.Equal(Path.GetFullPath(claudeFile), doc.RootElement.GetProperty("file").GetString());
            Assert.Equal("hooks", doc.RootElement.GetProperty("key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private sealed class TestHookDiagnostics : IHookDiagnostics
    {
        public List<(string Kind, object Fields)> Entries { get; } = new();

        public void Write(string kind, object fields)
        {
            Entries.Add((kind, fields));
        }
    }
}
