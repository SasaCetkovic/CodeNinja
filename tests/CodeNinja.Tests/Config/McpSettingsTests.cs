using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

public sealed class McpSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mcp-config-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private string Write(string relative, string json)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void NativeProjectDefinitionsReplaceWholeServersAfterLayersAndTimeoutMergesByPresence()
    {
        Write("xdg/codeninja/settings.json", """
{"mcp":{"connectTimeout":23,"servers":{"replace":{"command":"user","args":["lower"],"env":{"LOWER":"yes"},"tools":{"deny":["hidden"]}},"keep":{"url":"https://example.invalid/mcp","type":"http","headers":{"Authorization":"token"}}}}}
""");
        Write("project/.codeninja/settings.json", """{"mcp":{"servers":{"project":{"command":"project"}}}}""");
        Write("project/.codeninja/settings.local.json", """{"mcp":{"servers":{"replace":{"command":"local"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"replace":{"type":"stdio","command":"native","args":["${ARG}"],"env":{"NATIVE":"${VALUE}"}}}}""");
        var settings = SettingsLoader.Load(Path.Combine(_root, "project"),
            cliOverrides: new(Mcp: new(Servers: new() { ["replace"] = new(Command: "cli") })),
            xdgConfigHomeOverride: Path.Combine(_root, "xdg"), userHomeOverride: Path.Combine(_root, "home"));
        var mcp = Assert.IsType<McpSettings>(settings.Mcp);
        Assert.Equal(23, mcp.ConnectTimeout);
        Assert.Equal(3, mcp.Servers!.Count);
        Assert.Equal("native", mcp.Servers["replace"].Command);
        Assert.Null(mcp.Servers["replace"].Tools);
        Assert.False(mcp.Servers["replace"].Env!.ContainsKey("LOWER"));
        Assert.Equal("token", mcp.Servers["keep"].Headers!["Authorization"]);
        Write("project/.codeninja/settings.local.json", """{"mcp":{"connectTimeout":7}}""");
        Assert.Equal(7, SettingsLoader.Load(Path.Combine(_root, "project"),
            xdgConfigHomeOverride: Path.Combine(_root, "xdg"), userHomeOverride: Path.Combine(_root, "home")).Mcp!.ConnectTimeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("\"10\"")]
    [InlineData("null")]
    [InlineData("true")]
    public void TimeoutRequiresPositiveInt32Seconds(string timeout)
    {
        string path = Write("settings.json", "{\"mcp\":{\"connectTimeout\":" + timeout + "}}");
        Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(path));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"mcpServers\":[]}")]
    [InlineData("{\"mcpServers\":{\"server\":null}}")]
    [InlineData("{\"mcpServers\":{\"server\":{\"type\":4}}}")]
    [InlineData("{\"mcpServers\":{\"server\":{\"headers\":{\"X\":4}}}}")]
    [InlineData("{\"mcpServers\":{\"server\":{\"args\":[1]}}}")]
    [InlineData("{\"mcpServers\":{\"server\":{\"env\":{\"X\":null}}}}")]
    [InlineData("{\"mcpServers\":{\"server\":{\"tools\":{\"allow\":true}}}}")]
    [InlineData("{\"unknown\":{}}")]
    [InlineData("{")]
    public void NativeDocumentsUseStrictSyntaxKeyAndTypeValidation(string json)
    {
        string path = Write(".mcp.json", json);
        Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadProjectMcpFile(path, TextWriter.Null));
    }

    [Fact]
    public void NativeServerWithUnknownKeyIsSkippedWithWarningAndPeersLoad()
    {
        string path = Write(".mcp.json", """
{"mcpServers":{"foreign":{"command":"tool","oauth":{"clientId":"secret-id"}},"ok":{"command":"server","readOnlyHint":true}}}
""");
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var settings = SettingsLoader.LoadProjectMcpFile(path, stderr, diagnostics);
        Assert.Equal(["ok"], settings.Servers!.Keys);
        Assert.Contains("MCP server 'foreign'", stderr.ToString());
        Assert.Contains("unknown key 'oauth'", stderr.ToString());
        Assert.DoesNotContain("secret-id", stderr.ToString());
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        Assert.DoesNotContain("secret-id", diagnostics.Text);

        // A type error in an otherwise known key stays strict.
        Write(".mcp.json", """{"mcpServers":{"foreign":{"oauth":{}},"bad":{"command":4}}}""");
        Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadProjectMcpFile(path, TextWriter.Null));
    }

    [Fact]
    public void OmittedTimeoutStaysNullableAndLegacyServersRemainCompatible()
    {
        string path = Write("settings.json", """{"mcp":{"servers":{"legacy":{"command":"server","args":[],"access":"read","readOnlyHint":true,"tools":{"allow":[],"deny":["raw"]}}}}}""");
        var settings = SettingsLoader.LoadAndValidateSettingsFile(path);
        Assert.Null(settings.Mcp!.ConnectTimeout);
        Assert.Equal(10, McpSettings.DefaultConnectTimeout);
        Assert.Null(settings.Mcp.Servers!["legacy"].Type);
        Assert.Empty(settings.Mcp.Servers["legacy"].Tools!.Allow!);
    }

    private sealed class Sink : IHookDiagnostics
    {
        public List<string> Kinds { get; } = [];
        public string Text { get; private set; } = "";
        public void Write(string kind, object fields) { Kinds.Add(kind); Text += JsonSerializer.Serialize(fields); }
    }
}
