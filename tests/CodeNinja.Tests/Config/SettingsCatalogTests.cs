using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Lsp;
using CodeNinja.Tests.Lsp;

namespace CodeNinja.Tests.Config;

/// <summary>The catalog displays JSON defaults except for keys without a value or limit.</summary>
public sealed class SettingsCatalogTests
{
    [Fact]
    public void AnnotatedReference_LoadsAndMatchesTheShippedDefinitionsAndCatalogDefaults()
    {
        var referencePath = LspPresetExamples.ReferencePath;
        var reference = SettingsLoader.LoadSettingsFile(referencePath);
        var servers = reference.Settings.Lsp!.Servers!;
        Assert.Equal(LspSettings.BuiltInServerIds, servers.Keys);
        foreach (var server in LspServers.BuiltIn)
        {
            var entry = servers[server.Id];
            Assert.Equal(server.Command, entry.Command);
            Assert.Equal(server.Args, entry.Args);
            Assert.Null(entry.LanguageIds);
            Assert.Null(entry.RootMarkers);
        }

        foreach (var section in new[] { "Profiles", "Providers" })
        {
            var path = Path.Combine(Path.GetDirectoryName(referencePath)!, "src", "CodeNinja", "Config", $"Default{section}.json");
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
    public void AnnotatedReference_OptionalServersCanBeEnabledTogether()
    {
        var settings = LspPresetExamples.Load();
        Assert.Equal(20, settings.Servers!.Count);
        var servers = LspServers.Resolve(settings);
        (string Extension, string Id, string LanguageId, string Command, string[] Args)[] examples =
        [
            (".sh", "bash", "shellscript", "bash-language-server", ["start"]),
            (".cpp", "clangd", "cpp", "clangd", ["--background-index"]),
            (".scss", "css", "scss", "vscode-css-language-server", ["--stdio"]),
            (".dart", "dart", "dart", "dart", ["language-server", "--protocol=lsp"]),
            (".htm", "html", "html", "vscode-html-language-server", ["--stdio"]),
            (".java", "java", "java", "jdtls", ["-data", "${serverTempDir}"]),
            (".jsonc", "json", "jsonc", "vscode-json-language-server", ["--stdio"]),
            (".kts", "kotlin", "kotlin", "kotlin-lsp", ["--stdio"]),
            (".lua", "lua", "lua", "lua-language-server", []),
            (".php", "php", "php", "intelephense", ["--stdio"]),
            (".R", "r", "r", "R", ["--no-echo", "--no-restore", "-e", "languageserver::run()"]),
            (".rb", "ruby", "ruby", "ruby-lsp", []),
            (".sql", "sql", "sql", "sqls", []),
            (".swift", "swift", "swift", "sourcekit-lsp", []),
            (".yml", "yaml", "yaml", "yaml-language-server", ["--stdio"])
        ];
        foreach (var (extension, id, languageId, command, args) in examples)
        {
            var server = servers[extension];
            Assert.Equal(id, server.Id);
            Assert.Equal(languageId, server.LanguageIdOf("file" + extension));
            Assert.Equal(command, server.Command);
            Assert.Equal(args, server.Args);
        }

        foreach (var name in new[] { ".yamllint", ".yamllint.yml", ".yamllint.yaml" }) Assert.True(servers[".yaml"].IsRootMarker(name));

        // The nearest marker wins, so a module build file would split the workspace.
        Assert.False(servers[".cpp"].IsRootMarker("CMakeLists.txt"));
        Assert.True(servers[".cpp"].IsRootMarker("compile_commands.json"));
        foreach (var extension in new[] { ".java", ".kt" })
        {
            Assert.False(servers[extension].IsRootMarker("pom.xml"));
            Assert.False(servers[extension].IsRootMarker("build.gradle"));
            Assert.True(servers[extension].IsRootMarker("settings.gradle.kts"));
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
        foreach (var key in new[] { "herdr.metadata", "herdr.panes" })
        {
            Assert.Equal("false", SettingsEditor.Find(key)!.Default);
            Assert.False(SettingsEditor.Find(key)!.Live);
        }
        Assert.Equal("\"balanced\"", SettingsEditor.Find("agents.routing.policy")!.Default);
        foreach (var runner in new[] { "claude", "agy" })
        {
            Assert.Equal("false", SettingsEditor.Find($"agents.{runner}.interactive")!.Default);
            Assert.False(SettingsEditor.Find($"agents.{runner}.interactive")!.Live);
            Assert.Equal("30", SettingsEditor.Find($"agents.{runner}.idleMinutes")!.Default);
            Assert.False(SettingsEditor.Find($"agents.{runner}.idleMinutes")!.Live);
        }
        Assert.Equal("7", SettingsEditor.Find("agents.questions.timeoutMinutes")!.Default);
        Assert.False(SettingsEditor.Find("agents.questions.timeoutMinutes")!.Live);
        Assert.Equal("3", SettingsEditor.Find("agents.questions.maxPerWindow")!.Default);
        Assert.False(SettingsEditor.Find("agents.questions.maxPerWindow")!.Live);
        foreach (string point in new[] { "claude.dialog", "agy.dialog", "input.escalate", "input.reply" })
        {
            Assert.Equal("0.7", SettingsEditor.Find($"jev.{point}.threshold")!.Default);
            Assert.Equal("true", SettingsEditor.Find($"jev.{point}.enabled")!.Default);
            Assert.False(SettingsEditor.Find($"jev.{point}.threshold")!.Live);
            Assert.False(SettingsEditor.Find($"jev.{point}.enabled")!.Live);
        }
    }
}
