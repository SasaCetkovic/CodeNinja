using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Settings error text is printed safely (DW-130, DW-137) and unpaired UTF-16 surrogate escapes in key names or string
/// values, including at any depth of a profile's <c>extras</c>, are settings errors naming the containing key (DW-129,
/// DW-139). JSON in these tests is file text, so <c>\ud800</c>, <c>\u0007</c>, <c>\u001b</c> and <c>\u202e</c> are
/// JSON escapes.
/// </summary>
public sealed class SettingsErrorTextTests : IDisposable
{
    private const string NameMessage = "A key name in this object contains an unpaired UTF-16 surrogate escape";
    private const string ValueMessage = "Value contains an unpaired UTF-16 surrogate escape";

    // Directory name with BEL (U+0007), RLO (U+202E) and LF; its label is "p_q_r s".
    private const string UnsafeDir = "p\u0007q\u202er\ns";
    private const string UnsafeDirLabel = "p_q_r s";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-settings-text-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private string Project => Path.Combine(_root, "project");

    private string Write(string relative, string json, string? projectRoot = null)
    {
        string path = Path.Combine(projectRoot ?? Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    private Settings LoadProject(string? projectRoot = null, TextWriter? stderr = null,
        IHookDiagnostics? diagnostics = null) =>
        SettingsLoader.Load(projectRoot ?? Project,
            xdgConfigHomeOverride: Path.Combine(_root, "xdg"), userHomeOverride: Path.Combine(_root, "home"),
            stderr: stderr ?? TextWriter.Null, diagnostics: diagnostics);

    // Loads .mcp.json through SettingsLoader.Load or through SettingsLoader.LoadProjectMcpFile.
    private Action LoadNative(bool viaLoad, string path) => viaLoad
        ? () => LoadProject()
        : () => SettingsLoader.LoadProjectMcpFile(path, TextWriter.Null);

    private static SettingsValidationException AssertError(Action load, string path, string key)
    {
        var ex = Assert.Throws<SettingsValidationException>(load);
        Assert.Equal(key, ex.Key);
        Assert.Equal(path, ex.FilePath);
        McpSettingsTests.AssertSafeLabelText(ex.Message);
        return ex;
    }

    private static void AssertExactError(Action load, string path, string key, string message)
    {
        var ex = AssertError(load, path, key);
        Assert.Equal($"Error in settings file '{path}': {message} (key '{key}')", ex.Message);
    }

    [Theory]
    [InlineData(true, """{"mcpServers":{"a\ud800":{"command":"c"}}}""", "mcpServers")]
    [InlineData(true, """{"a\ud800":{}}""", "root")]
    [InlineData(true, """{"mcpServers":{"s":{"command":"c","x\ud800":1}}}""", "mcpServers.s")]
    [InlineData(true, """{"mcpServers":{"s":{"command":"c","env":{"E\ud800":"v"}}}}""", "mcpServers.s.env")]
    [InlineData(true, """{"mcpServers":{"s":{"command":"c","tools":{"a\ud800":[]}}}}""", "mcpServers.s.tools")]
    [InlineData(false, """{"mcpServers":{"a\ud800":{"command":"c"}}}""", "mcpServers")]
    [InlineData(false, """{"a\ud800":{}}""", "root")]
    [InlineData(false, """{"mcpServers":{"s":{"command":"c","x\ud800":1}}}""", "mcpServers.s")]
    [InlineData(false, """{"mcpServers":{"s":{"command":"c","env":{"E\ud800":"v"}}}}""", "mcpServers.s.env")]
    [InlineData(false, """{"mcpServers":{"s":{"command":"c","tools":{"a\ud800":[]}}}}""", "mcpServers.s.tools")]
    public void NativeLoneSurrogateNameNamesContainingKey(bool viaLoad, string json, string key)
    {
        string path = Write(".mcp.json", json);
        AssertExactError(LoadNative(viaLoad, path), path, key, NameMessage);
    }

    [Theory]
    [InlineData("""{"a\ud800":1}""", "root")]
    [InlineData("""{"mcp":{"servers":{"a\ud800":{"command":"c"}}}}""", "mcp.servers")]
    [InlineData("""{"profiles":{"p\ud800":{}}}""", "profiles")]
    [InlineData("""{"hooks":{"Stop":[{"hooks":[{"c\ud800":1}]}]}}""", "hooks.Stop[0].hooks[0]")]
    [InlineData("""{"tools":{"k\ud800":1}}""", "tools")]
    [InlineData("""{"tools":{"bash":{"k\ud800":1}}}""", "tools.bash")]
    [InlineData("""{"search":{"k\ud800":1}}""", "search")]
    [InlineData("""{"claude":{"k\ud800":1}}""", "claude")]
    [InlineData("""{"codeIntel":{"k\ud800":1}}""", "codeIntel")]
    [InlineData("""{"jev":{"k\ud800":1}}""", "jev")]
    [InlineData("""{"jev":{"search":{"k\ud800":1}}}""", "jev.search")]
    [InlineData("""{"jev":{"search":{"rerank":{"k\ud800":1}}}}""", "jev.search.rerank")]
    [InlineData("""{"hooks":{"k\ud800":1}}""", "hooks")]
    [InlineData("""{"hooks":{"Stop":[{"k\ud800":1}]}}""", "hooks.Stop[0]")]
    [InlineData("""{"profiles":{"p":{"k\ud800":1}}}""", "profiles.p")]
    [InlineData("""{"profiles":{"p":{"provider":{"k\ud800":1}}}}""", "profiles.p.provider")]
    [InlineData("""{"profiles":{"p":{"sampling":{"k\ud800":1}}}}""", "profiles.p.sampling")]
    [InlineData("""{"providers":{"k\ud800":1}}""", "providers")]
    [InlineData("""{"mcp":{"k\ud800":1}}""", "mcp")]
    [InlineData("""{"mcp":{"servers":{"s":{"k\ud800":1}}}}""", "mcp.servers.s")]
    [InlineData("""{"mcp":{"servers":{"s":{"env":{"k\ud800":"v"}}}}}""", "mcp.servers.s.env")]
    [InlineData("""{"mcp":{"servers":{"s":{"tools":{"k\ud800":[]}}}}}""", "mcp.servers.s.tools")]
    public void SettingsLoneSurrogateNameNamesContainingKey(string json, string key)
    {
        string path = Write(".codeninja/settings.json", json);
        AssertExactError(() => LoadProject(), path, key, NameMessage);
    }

    [Theory]
    [InlineData("""{"hooks":{"askDefault":"\ud800"}}""", "hooks.askDefault")]
    [InlineData("""{"profiles":{"p":{"editFormat":"\ud800"}}}""", "profiles.p.editFormat")]
    [InlineData("""{"tools":{"bash":{"readOnlyPrefixes":["\ud800"]}}}""", "tools.bash.readOnlyPrefixes")]
    public void SettingsLoneSurrogateValueNamesItsKey(string json, string key)
    {
        string path = Write(".codeninja/settings.json", json);
        AssertExactError(() => LoadProject(), path, key, ValueMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeLoneSurrogateValueNamesServerAndJsonPath(bool viaLoad)
    {
        string path = Write(".mcp.json", """{"mcpServers":{"s":{"command":"\ud800"}}}""");
        var ex = AssertError(LoadNative(viaLoad, path), path, "mcpServers.s");
        Assert.StartsWith($"Error in settings file '{path}': ", ex.Message);
        Assert.Contains("Path: $.command", ex.Message);
        Assert.EndsWith(" (key 'mcpServers.s')", ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkippedNativeServerNeverReadsNamesAfterItsFirstUnknownKey(bool viaLoad)
    {
        string path = Write(".mcp.json", """{"mcpServers":{"s":{"oauth":{},"x\ud800":1},"t":{"command":"c"}}}""");
        var stderr = new StringWriter();
        var servers = viaLoad
            ? LoadProject(stderr: stderr).Mcp!.Servers!
            : SettingsLoader.LoadProjectMcpFile(path, stderr).Servers!;
        Assert.Equal(["t"], servers.Keys);
        Assert.Equal("c", servers["t"].Command);
        Assert.Equal($"warning: MCP server 's' in '{path}' has unknown key 'oauth'; continuing without it",
            stderr.ToString().TrimEnd('\r', '\n'));
    }

    [Fact]
    public void DeserializationFallbackLabelsJsonPath()
    {
        string path = Write(".codeninja/settings.json",
            """{"mcp":{"servers":{"x\u0007\u202ey":{"command":"\ud800"}}}}""");
        var ex = AssertError(() => LoadProject(), path, "$.mcp.servers.x__y.command");
        Assert.Contains("Path: $.mcp.servers.x__y.command ", ex.Message);
        Assert.EndsWith(" (key '$.mcp.servers.x__y.command')", ex.Message);
    }

    [Fact]
    public void RootUnknownKeyIsLabelled()
    {
        string path = Write(".codeninja/settings.json", """{"mcp\u001b[2J":1}""");
        AssertExactError(() => LoadProject(), path, "mcp_[2J", "Unknown key 'mcp_[2J'");
    }

    [Theory]
    [InlineData("tools", """{"tools":{"k\u001b":1}}""")]
    [InlineData("tools.bash", """{"tools":{"bash":{"k\u001b":1}}}""")]
    [InlineData("search", """{"search":{"k\u001b":1}}""")]
    [InlineData("claude", """{"claude":{"k\u001b":1}}""")]
    [InlineData("codeIntel", """{"codeIntel":{"k\u001b":1}}""")]
    [InlineData("jev", """{"jev":{"k\u001b":1}}""")]
    [InlineData("jev.search", """{"jev":{"search":{"k\u001b":1}}}""")]
    [InlineData("jev.search.rerank", """{"jev":{"search":{"rerank":{"k\u001b":1}}}}""")]
    [InlineData("hooks", """{"hooks":{"k\u001b":1}}""")]
    [InlineData("hooks.Stop[0]", """{"hooks":{"Stop":[{"k\u001b":1}]}}""")]
    [InlineData("hooks.Stop[0].hooks[0]", """{"hooks":{"Stop":[{"hooks":[{"k\u001b":1}]}]}}""")]
    [InlineData("profiles.p", """{"profiles":{"p":{"k\u001b":1}}}""")]
    [InlineData("profiles.p.provider", """{"profiles":{"p":{"provider":{"k\u001b":1}}}}""")]
    [InlineData("profiles.p.sampling", """{"profiles":{"p":{"sampling":{"k\u001b":1}}}}""")]
    [InlineData("providers", """{"providers":{"k\u001b":1}}""")]
    public void SectionUnknownKeyIsLabelled(string section, string json)
    {
        string path = Write(".codeninja/settings.json", json);
        AssertExactError(() => LoadProject(), path, section + ".k_", "Unknown key 'k_'");
    }

    [Fact]
    public void ValueQuotedInMessageIsLabelled()
    {
        string path = Write(".codeninja/settings.json", """{"hooks":{"askDefault":"a\u202e"}}""");
        AssertExactError(() => LoadProject(), path, "hooks.askDefault",
            "'a_' is not supported; askDefault must be 'allow' or 'deny'");
    }

    [Fact]
    public void FilePathIsLabelledInMessageAndKeptRawInFilePath()
    {
        string projectRoot = Path.Combine(_root, UnsafeDir);
        string path = Write(".codeninja/settings.json", """{"bogus":1}""", projectRoot);
        var ex = AssertError(() => LoadProject(projectRoot), path, "bogus");
        string label = Path.Combine(_root, UnsafeDirLabel, ".codeninja", "settings.json");
        Assert.Equal($"Error in settings file '{label}': Unknown key 'bogus' (key 'bogus')", ex.Message);
    }

    [Fact]
    public void SkipWarningAndRecordLabelFilePath()
    {
        string projectRoot = Path.Combine(_root, UnsafeDir);
        Write(".mcp.json", """{"mcpServers":{"s":{"command":"c","oauth":{}}}}""", projectRoot);
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var mcp = LoadProject(projectRoot, stderr, diagnostics).Mcp;
        Assert.True(mcp?.Servers is null or { Count: 0 });

        string label = Path.Combine(_root, UnsafeDirLabel, ".mcp.json");
        string warning = stderr.ToString().TrimEnd('\r', '\n');
        Assert.Contains($" in '{label}' ", warning);
        McpSettingsTests.AssertSafeLabelText(warning);

        var (kind, record) = Assert.Single(diagnostics.Records);
        Assert.Equal("mcp", kind);
        Assert.Equal(label, record.GetProperty("file").GetString());
        foreach (var field in record.EnumerateObject())
            McpSettingsTests.AssertSafeLabelText(field.Value.GetString()!);
    }

    // DW-139: every key name and string value at any depth of a profile's extras is read at load.
    [Theory]
    [InlineData("""{"profiles":{"p":{"extras":{"x\ud800":1}}}}""", "profiles.p.extras", NameMessage)]
    [InlineData("""{"profiles":{"p":{"extras":{"x":"\ud800"}}}}""", "profiles.p.extras.x", ValueMessage)]
    [InlineData("""{"profiles":{"p":{"extras":{"x":{"y\ud800":1}}}}}""", "profiles.p.extras.x", NameMessage)]
    [InlineData("""{"profiles":{"p":{"extras":{"x":{"y":"\ud800"}}}}}""", "profiles.p.extras.x.y", ValueMessage)]
    [InlineData("""{"profiles":{"p":{"extras":{"x":["ok","\ud800"]}}}}""", "profiles.p.extras.x[1]", ValueMessage)]
    [InlineData("""{"profiles":{"p":{"extras":{"x":[{"y\ud800":1}]}}}}""", "profiles.p.extras.x[0]", NameMessage)]
    [InlineData("""{"profiles":{"p":{"extras":{"x":[[{"y":"\ud800"}]]}}}}""", "profiles.p.extras.x[0][0].y",
        ValueMessage)]
    [InlineData("""{"profiles":{"p\u0007":{"extras":{"x\u001b":"\ud800"}}}}""", "profiles.p_.extras.x_", ValueMessage)]
    [InlineData("""{"profiles":{"p":{"bogus":1,"extras":{"x":"\ud800"}}}}""", "profiles.p.bogus",
        "Unknown key 'bogus'")]
    public void ExtrasLoneSurrogateIsSettingsErrorNamingItsKey(string json, string key, string message)
    {
        string path = Write(".codeninja/settings.json", json);
        AssertExactError(() => LoadProject(), path, key, message);
    }

    [Fact]
    public void ValidExtrasLoadUnchanged()
    {
        Write(".codeninja/settings.json",
            """{"profiles":{"p":{"extras":{"a\u0007":"b\u202e","n":[1,true,null,{"e":"\ud83d\ude00"}],"z":{}}}}}""");
        var extras = LoadProject().Profiles!["p"].Extras!;
        Assert.Equal(["a\u0007", "n", "z"], extras.Keys);
        Assert.Equal("\"b\\u202e\"", ((JsonElement)extras["a\u0007"]!).GetRawText());
        Assert.Equal("[1,true,null,{\"e\":\"\\ud83d\\ude00\"}]", ((JsonElement)extras["n"]!).GetRawText());
        Assert.Equal("{}", ((JsonElement)extras["z"]!).GetRawText());
    }

    // DW-192: two profile names in one file that differ only in letter case are a settings error naming both.
    [Fact]
    public void CaseOnlyProfileDuplicateInProjectFileIsRejected()
    {
        string path = Write(".codeninja/settings.json",
            """{"profiles":{"Kimi K3":{"modelId":"a"},"KIMI K3":{"modelId":"b"}}}""");
        AssertExactError(() => LoadProject(), path, "profiles.KIMI K3",
            "Profile name 'KIMI K3' differs only in letter case from 'Kimi K3'");
    }

    [Fact]
    public void CaseOnlyProfileDuplicateInUserFileIsRejected()
    {
        string path = Write("codeninja/settings.json",
            """{"profiles":{"Kimi K3":{"modelId":"a"},"KIMI K3":{"modelId":"b"}}}""", Path.Combine(_root, "xdg"));
        AssertExactError(() => LoadProject(), path, "profiles.KIMI K3",
            "Profile name 'KIMI K3' differs only in letter case from 'Kimi K3'");
    }

    [Fact]
    public void CaseOnlyProfileDuplicateErrorSanitizesProfileNames()
    {
        string path = Write(".codeninja/settings.json",
            """{"profiles":{"a\u001bb":{"modelId":"a"},"A\u001bB":{"modelId":"b"}}}""");
        var ex = AssertError(() => LoadProject(), path, "profiles.A_B");
        Assert.Equal(
            $"Error in settings file '{path}': Profile name 'A_B' differs only in letter case from 'a_b' (key 'profiles.A_B')",
            ex.Message);
        Assert.DoesNotContain('\u001b', ex.Message);
    }

    [Fact]
    public void SameProfileSpellingTwiceInOneFileIsAcceptedAndLastWins()
    {
        Write(".codeninja/settings.json", """{"profiles":{"p":{"modelId":"first"},"p":{"modelId":"second"}}}""");
        Assert.Equal("second", LoadProject().Profiles!["p"].ModelId);
    }

    [Fact]
    public void CaseOnlyProfileOverrideAcrossFilesIsAcceptedWithHighestSpelling()
    {
        Write("codeninja/settings.json", """{"profiles":{"Kimi K3":{"modelId":"user"}}}""",
            Path.Combine(_root, "xdg"));
        Write(".codeninja/settings.json", """{"profiles":{"KIMI K3":{"modelId":"project"}}}""");
        var profiles = LoadProject().Profiles!;
        Assert.Contains("KIMI K3", profiles.Keys);
        Assert.DoesNotContain("Kimi K3", profiles.Keys);
        Assert.Equal("project", profiles["KIMI K3"].ModelId);
    }

    // DW-137: the .claude hooks parse warning and its hook record label the path and the reason.
    [Fact]
    public void ClaudeHooksWarningAndRecordLabelPathAndReason()
    {
        string projectRoot = Path.Combine(_root, UnsafeDir);
        Write(".claude/settings.json", """{"hooks":[]}""", projectRoot);
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        LoadProject(projectRoot, stderr, diagnostics);

        string label = Path.Combine(_root, UnsafeDirLabel, ".claude", "settings.json");
        const string reason = "Property 'hooks' must be a JSON object.";
        Assert.Equal($"Warning: Failed to parse Claude settings file '{label}' (key 'hooks'): {reason}",
            stderr.ToString().TrimEnd('\r', '\n'));

        var (kind, record) = Assert.Single(diagnostics.Records);
        Assert.Equal("hook", kind);
        Assert.Equal(label, record.GetProperty("file").GetString());
        Assert.Equal("hooks", record.GetProperty("key").GetString());
        Assert.Equal(reason, record.GetProperty("error").GetString());
        foreach (var field in record.EnumerateObject())
            McpSettingsTests.AssertSafeLabelText(field.Value.GetString()!);
    }

    // Story 9.1: the ignored project Jev key's warning, its settings-warning record and the hint label their paths.
    [Fact]
    public void JevBrakeWarningHintAndRecordLabelPaths()
    {
        string projectRoot = Path.Combine(_root, UnsafeDir);
        Write(".codeninja/settings.json", """{"jev":{"enabled":true}}""", projectRoot);
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        SettingsLoader.Load(projectRoot, xdgConfigHomeOverride: Path.Combine(_root, "xdg", UnsafeDir),
            userHomeOverride: Path.Combine(_root, "home"), stderr: stderr, diagnostics: diagnostics);

        string label = Path.Combine(_root, UnsafeDirLabel, ".codeninja", "settings.json");
        string userLabel = Path.Combine(_root, "xdg", UnsafeDirLabel, "codeninja", "settings.json");
        string[] lines = stderr.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            [
                $"warning: ignoring 'jev.enabled' in '{label}': only user settings can turn Jev on",
                $"hint: this project recommends Jev; to turn it on, set \"jev\": {{ \"enabled\": true }} in {userLabel}"
            ],
            lines);
        foreach (string line in lines)
            McpSettingsTests.AssertSafeLabelText(line);

        var (kind, record) = Assert.Single(diagnostics.Records);
        Assert.Equal("settings-warning", kind);
        Assert.Equal(label, record.GetProperty("file").GetString());
        McpSettingsTests.AssertSafeLabelText(record.GetProperty("file").GetString()!);
    }

    [Fact]
    public void ClaudeHooksWarningLabelsRawPathInExceptionMessage()
    {
        string projectRoot = Path.Combine(_root, UnsafeDir);
        string claudeDir = Path.Combine(projectRoot, ".claude");
        Directory.CreateDirectory(claudeDir);
        // A dangling symlink exists for File.Exists, but reading it throws FileNotFoundException naming the raw path.
        File.CreateSymbolicLink(Path.Combine(claudeDir, "settings.json"), Path.Combine(claudeDir, "missing.json"));
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        LoadProject(projectRoot, stderr, diagnostics);

        string label = Path.Combine(_root, UnsafeDirLabel, ".claude", "settings.json");
        string warning = stderr.ToString().TrimEnd('\r', '\n');
        Assert.StartsWith($"Warning: Failed to parse Claude settings file '{label}' (key 'hooks'): ", warning);
        string reason = warning[warning.IndexOf("(key 'hooks'): ", StringComparison.Ordinal)..];
        Assert.Contains(label, reason);
        McpSettingsTests.AssertSafeLabelText(warning);

        var (kind, record) = Assert.Single(diagnostics.Records);
        Assert.Equal("hook", kind);
        Assert.Equal(label, record.GetProperty("file").GetString());
        Assert.Contains(label, record.GetProperty("error").GetString());
        foreach (var field in record.EnumerateObject())
            McpSettingsTests.AssertSafeLabelText(field.Value.GetString()!);
    }

    private sealed class Sink : IHookDiagnostics
    {
        public List<(string Kind, JsonElement Fields)> Records { get; } = [];
        public void Write(string kind, object fields) =>
            Records.Add((kind, JsonSerializer.SerializeToElement(fields)));
    }
}
