using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>The catalog displays JSON defaults except for keys without a value or limit.</summary>
public sealed class SettingsCatalogTests
{
    [Fact]
    public void AnnotatedReference_LoadsAndMatchesTheShippedDefinitionsAndCatalogDefaults()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CodeNinja.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var reference = SettingsLoader.LoadSettingsFile(Path.Combine(root.FullName, "settings.default.jsonc"));
        foreach (var section in new[] { "Profiles", "Providers" })
        {
            var path = Path.Combine(root.FullName, "src", "CodeNinja", "Config", $"Default{section}.json");
            var key = section.ToLowerInvariant();
            Assert.True(JsonElement.DeepEquals(SettingsLoader.LoadSettingsFile(path).Raw.GetProperty(key), reference.Raw.GetProperty(key)), key);
        }

        foreach (var key in SettingsEditor.Catalog)
        {
            // Shell selection depends on the OS; options with no default are commented examples.
            if (key.Name == "tools.shell" || key.Default == "(none)") continue;
            var value = reference.Raw;
            foreach (var segment in key.Name.Split('.')) value = value.GetProperty(segment);
            var expected = key.Name == "tools.maxIterations" ? "0" : key.Default;
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), value), key.Name);
        }
    }

    [Fact]
    public void EveryCatalogDefault_ParsesAsJson_UnlessTheKeyHasNoValueOrLimit()
    {
        Assert.Equal("unlimited", SettingsEditor.Require("tools.maxIterations").Default);
        var defaults = SettingsEditor.Catalog.Where(key => key.Default != "(none)" && key.Name != "tools.maxIterations").ToList();

        Assert.NotEmpty(defaults);
        Assert.All(defaults, key =>
        {
            using var parsed = JsonDocument.Parse(key.Default);
        });
        Assert.Equal("\"allow\"", SettingsEditor.Find("hooks.askDefault")!.Default);
        Assert.Equal("[\"dotnet test\",\"npm test\",\"pytest\",\"go test\",\"cargo test\"]", SettingsEditor.Find("handoff.testCommands")!.Default);
        Assert.Equal("0.7", SettingsEditor.Find("jev.search.rerank.threshold")!.Default);
        Assert.Equal("\"EDITOR\"", SettingsEditor.Find("editor.variable")!.Default);
        Assert.Equal("false", SettingsEditor.Find("tmux.enabled")!.Default);
        Assert.Equal("false", SettingsEditor.Find("tmux.statusPane")!.Default);
        Assert.False(SettingsEditor.Find("tmux.statusPane")!.Live);
        Assert.Equal("4000", SettingsEditor.Find("chat.maxMessageChars")!.Default);
        Assert.Equal("0", SettingsEditor.Find("chat.maxMessages")!.Default);
        Assert.Equal("20", SettingsEditor.Find("chat.maxDeliveryMessages")!.Default);
        Assert.Equal("10", SettingsEditor.Find("chat.maxWakeRuns")!.Default);
        Assert.False(SettingsEditor.Find("chat.maxWakeRuns")!.Live);
        Assert.Equal("100000", SettingsEditor.Find("tools.read.maxFullChars")!.Default);
        Assert.False(SettingsEditor.Find("tools.read.maxFullChars")!.Live);
        Assert.Equal("true", SettingsEditor.Find("herdr.enabled")!.Default);
        Assert.False(SettingsEditor.Find("herdr.enabled")!.Live);
        Assert.Equal("\"balanced\"", SettingsEditor.Find("agents.routing.policy")!.Default);
        Assert.Equal("false", SettingsEditor.Find("agents.claude.interactive")!.Default);
        Assert.False(SettingsEditor.Find("agents.claude.interactive")!.Live);
        Assert.Equal("30", SettingsEditor.Find("agents.claude.idleMinutes")!.Default);
        Assert.False(SettingsEditor.Find("agents.claude.idleMinutes")!.Live);
        Assert.Equal("7", SettingsEditor.Find("agents.questions.timeoutMinutes")!.Default);
        Assert.False(SettingsEditor.Find("agents.questions.timeoutMinutes")!.Live);
        Assert.Equal("3", SettingsEditor.Find("agents.questions.maxPerWindow")!.Default);
        Assert.False(SettingsEditor.Find("agents.questions.maxPerWindow")!.Live);
        Assert.Equal("0.7", SettingsEditor.Find("jev.claude.dialog.threshold")!.Default);
        Assert.Equal("true", SettingsEditor.Find("jev.claude.dialog.enabled")!.Default);
        foreach (string point in new[] { "input.escalate", "input.reply" })
        {
            Assert.Equal("0.7", SettingsEditor.Find($"jev.{point}.threshold")!.Default);
            Assert.Equal("true", SettingsEditor.Find($"jev.{point}.enabled")!.Default);
            Assert.False(SettingsEditor.Find($"jev.{point}.threshold")!.Live);
            Assert.False(SettingsEditor.Find($"jev.{point}.enabled")!.Live);
        }
    }
}
