using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Config;

/// <summary>
/// MCP servers across the settings layers and the project's native <c>.mcp.json</c>: native definitions replace whole
/// servers, a native server with an unknown key is skipped (and hides same-name lower servers), case-only duplicates are
/// rejected, and server names reach warnings and diagnostics as safe labels.
/// </summary>
public sealed class McpSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mcp-config-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private string Write(string relative, string json)
    {
        string path = Path.GetFullPath(relative, _root);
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
        var settings = SinkLoggers.UnloggedSettings.Load(Path.Combine(_root, "project"),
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
        Assert.Equal(7, SinkLoggers.UnloggedSettings.Load(Path.Combine(_root, "project"),
            xdgConfigHomeOverride: Path.Combine(_root, "xdg"), userHomeOverride: Path.Combine(_root, "home")).Mcp!.ConnectTimeout);
    }

    private Settings LoadProject(Settings? cli = null, TextWriter? stderr = null, IDiagnosticsSink? diagnostics = null) =>
        (diagnostics is null ? SinkLoggers.UnloggedSettings : new SettingsLoader(diagnostics.LoggerFor<SettingsLoader>())).Load(Path.Combine(_root, "project"), cliOverrides: cli,
            xdgConfigHomeOverride: Path.Combine(_root, "xdg"), userHomeOverride: Path.Combine(_root, "home"),
            stderr: stderr ?? TextWriter.Null);

    [Fact]
    public void ExposureSurvivesServerAndTimeoutOverridesIncludingNativeMcp()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"exposure":"discovery"}}""");
        Write("project/.codeninja/settings.json", """{"mcp":{"connectTimeout":20}}""");
        Write("project/.mcp.json", """{"mcpServers":{"fixture":{"command":"test"}}}""");
        Assert.Equal("discovery", LoadProject().Mcp!.Exposure);
        Write("project/.codeninja/settings.local.json", """{"mcp":{"exposure":"direct"}}""");
        var mcp = LoadProject().Mcp!;
        Assert.Equal("direct", mcp.Exposure);
        Assert.Equal(20, mcp.ConnectTimeout);
        Assert.Equal("test", mcp.Servers!["fixture"].Command);
    }

    [Theory]
    [InlineData("\"Discovery\"")]
    [InlineData("\"unknown\"")]
    [InlineData("null")]
    [InlineData("true")]
    public void InvalidExposureIsRejectedBeforeStartup(string value)
    {
        Write("project/.codeninja/settings.json", "{\"mcp\":{\"exposure\":" + value + "}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcp.exposure", ex.Key);
        Assert.Contains("direct", ex.Message);
        Assert.Contains("discovery", ex.Message);
    }

    [Fact]
    public void SkippedNativeServerSuppressesSameNameLowerLayersAndKeepsPeers()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"user"},"userPeer":{"command":"u"}}}}""");
        Write("project/.codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"project"},"projectPeer":{"command":"p"}}}}""");
        Write("project/.codeninja/settings.local.json", """{"mcp":{"servers":{"s":{"command":"local"},"localPeer":{"command":"l"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"s":{"command":"native","oauth":{}},"nativePeer":{"command":"n"}}}""");
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var servers = LoadProject(new(Mcp: new(Servers: new() { ["s"] = new(Command: "cli") })), stderr, diagnostics).Mcp!.Servers!;
        Assert.False(servers.ContainsKey("s"));
        Assert.Equal(["localPeer", "nativePeer", "projectPeer", "userPeer"], servers.Keys.Order());
        Assert.Contains("'s'", stderr.ToString());
        Assert.Contains("'oauth'", stderr.ToString());
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        Assert.Contains("\"reason\":\"unknown-key\"", diagnostics.Text);
        Assert.Contains("\"server\":\"s\"", diagnostics.Text);
        Assert.Contains("\"key\":\"oauth\"", diagnostics.Text);
    }

    [Fact]
    public void NativeServerWithUnknownKeyIsSkippedWithWarningAndPeersLoad()
    {
        Write("project/.mcp.json", """
{"mcpServers":{"foreign":{"command":"tool","oauth":{"clientId":"secret-id"}},"ok":{"command":"server","readOnlyHint":true}}}
""");
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var settings = LoadProject(stderr: stderr, diagnostics: diagnostics);
        Assert.Equal(["ok"], settings.Mcp!.Servers!.Keys);
        Assert.Contains("'foreign'", stderr.ToString());
        Assert.Contains("'oauth'", stderr.ToString());
        Assert.DoesNotContain("secret-id", stderr.ToString());
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        Assert.DoesNotContain("secret-id", diagnostics.Text);

        // A type error in an otherwise known key stays strict.
        Write("project/.mcp.json", """{"mcpServers":{"foreign":{"oauth":{}},"bad":{"command":4}}}""");
        Assert.Throws<SettingsValidationException>(() => LoadProject());
    }

    [Fact]
    public void CaseOnlySettingsDuplicateIsRejectedWithLowerMcp()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"other":{"command":"o"}}}}""");
        string path = Write("project/.codeninja/settings.local.json",
            """{"mcp":{"servers":{"GitHub":{"command":"a"},"github":{"command":"b"}}}}""");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcp.servers.github", ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'github'", ex.Message);
        Assert.Contains("'GitHub'", ex.Message);
    }

    // Quoted JSON server name: é, BEL (U+0007), b, C1 CSI (U+009B), c; its safe label is "é_b_c".
    private const string ControlKey = "\"é\\u0007b\\u009bc\"";

    [Fact]
    public void NativeSkipWarningAndDiagnosticsNeutralizeControlCharsInServerName()
    {
        Write("project/.mcp.json", "{\"mcpServers\":{" + ControlKey + ":{\"command\":\"x\",\"o\\u009b\\u202eauth\":{}}}}");
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var mcp = LoadProject(stderr: stderr, diagnostics: diagnostics).Mcp;
        Assert.True(mcp?.Servers is null or { Count: 0 });
        Assert.Contains("'é_b_c'", stderr.ToString());
        Assert.Contains("'o__auth'", stderr.ToString());
        AssertSafeLabelText(stderr.ToString().TrimEnd('\r', '\n'));
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        using var record = JsonDocument.Parse(diagnostics.Text);
        Assert.Equal("é_b_c", record.RootElement.GetProperty("server").GetString());
        Assert.Equal("o__auth", record.RootElement.GetProperty("key").GetString());
    }

    // Rejects every control (Cc) and format (Cf) scalar, including supplementary ones such as tag characters.
    internal static void AssertSafeLabelText(string text)
    {
        for (int i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(text, i);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format)
                Assert.Fail($"{category} character U+{char.ConvertToUtf32(text, i):X4} at index {i}");
        }
    }

    private sealed class Sink : IDiagnosticsSink
    {
        public List<string> Kinds { get; } = [];
        public string Text { get; private set; } = "";
        public void Write(string kind, JsonObject fields) { Kinds.Add(kind); Text += JsonSerializer.Serialize(fields, TestJson.Options); }
        public void Write(string kind, IDiagnosticFields fields) => Write(kind, fields.ToJsonObject());
    }
}
