using System.Globalization;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Mcp;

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

    private Settings LoadProject(Settings? cli = null, TextWriter? stderr = null, IHookDiagnostics? diagnostics = null) =>
        SettingsLoader.Load(Path.Combine(_root, "project"), cliOverrides: cli,
            xdgConfigHomeOverride: Path.Combine(_root, "xdg"), userHomeOverride: Path.Combine(_root, "home"),
            stderr: stderr ?? TextWriter.Null, diagnostics: diagnostics);

    private static Settings CliServer(string name, string command) =>
        new(Mcp: new(Servers: new() { [name] = new(Command: command) }));

    [Fact]
    public void NativeDefinitionBeatsUserLocalAndCliLayers()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"user"}}}}""");
        Write("project/.codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"project"},"projectPeer":{"command":"p"}}}}""");
        Write("project/.codeninja/settings.local.json", """{"mcp":{"servers":{"s":{"command":"local"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"s":{"command":"native"}}}""");
        var servers = LoadProject(CliServer("s", "cli")).Mcp!.Servers!;
        Assert.Equal(["projectPeer", "s"], servers.Keys.Order());
        Assert.Equal("native", servers["s"].Command);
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
        var servers = LoadProject(CliServer("s", "cli"), stderr, diagnostics).Mcp!.Servers!;
        Assert.False(servers.ContainsKey("s"));
        Assert.Equal(["localPeer", "nativePeer", "projectPeer", "userPeer"], servers.Keys.Order());
        Assert.Contains("MCP server 's'", stderr.ToString());
        Assert.Contains("unknown key 'oauth'", stderr.ToString());
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        Assert.Contains("\"reason\":\"unknown-key\"", diagnostics.Text);
        Assert.Contains("\"server\":\"s\"", diagnostics.Text);
        Assert.Contains("\"key\":\"oauth\"", diagnostics.Text);
    }

    [Fact]
    public void SkippedNativeServerSuppressesLowerLayerCaseInsensitively()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"github":{"command":"user"},"other":{"command":"o"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"GitHub":{"command":"native","oauth":{}}}}""");
        var stderr = new StringWriter();
        var servers = LoadProject(stderr: stderr).Mcp!.Servers!;
        Assert.False(servers.ContainsKey("github"));
        Assert.Equal("o", Assert.Single(servers).Value.Command);
        Assert.Contains("MCP server 'GitHub'", stderr.ToString());
    }

    [Fact]
    public void ValidNativeCaseOnlyOverrideKeepsLowerLayerSpelling()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"github":{"command":"user","args":["lower"]}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"GitHub":{"command":"native"}}}""");
        var servers = LoadProject().Mcp!.Servers!;
        var server = Assert.Single(servers);
        Assert.Equal(["github"], servers.Keys);
        Assert.Equal("native", server.Value.Command);
        Assert.Null(server.Value.Args);
        Assert.Equal("mcp__github__search", McpToolNames.Create([(server.Key, "search")])[(server.Key, "search")]);
    }

    [Fact]
    public void LayeredCaseOnlyOverridesKeepLowestLayerSpelling()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"github":{"command":"user"}}}}""");
        Write("project/.codeninja/settings.json", """{"mcp":{"servers":{"GitHub":{"command":"project"}}}}""");
        var servers = LoadProject(CliServer("GITHUB", "cli")).Mcp!.Servers!;
        Assert.Equal(["github"], servers.Keys);
        Assert.Equal("cli", servers["github"].Command);
    }

    [Fact]
    public void LaterValidNativeDuplicateWinsOverEarlierSkippedDefinition()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"user"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"s":{"command":"first","oauth":{}},"s":{"command":"second"}}}""");
        var stderr = new StringWriter();
        var servers = LoadProject(stderr: stderr).Mcp!.Servers!;
        Assert.Equal("second", Assert.Single(servers).Value.Command);
        Assert.Contains("MCP server 's'", stderr.ToString());
    }

    [Fact]
    public void LaterSkippedNativeDuplicateRemovesEarlierValidDefinition()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"user"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"s":{"command":"native"},"s":{"command":"foreign","oauth":{}}}}""");
        var mcp = LoadProject().Mcp;
        Assert.False(mcp?.Servers?.ContainsKey("s") ?? false);
    }

    [Fact]
    public void CaseOnlyNativeDuplicateIsRejectedWithoutOrdinaryMcp()
    {
        Write("project/.mcp.json", """{"mcpServers":{"GitHub":{"command":"a"},"github":{"command":"b"}}}""");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers.github", ex.Key);
        Assert.Contains("'github'", ex.Message);
        Assert.Contains("'GitHub'", ex.Message);
    }

    [Fact]
    public void CaseOnlyNativeDuplicateIsRejectedWithOrdinaryMcp()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"other":{"command":"o"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"GitHub":{"command":"a"},"github":{"command":"b"}}}""");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers.github", ex.Key);
        Assert.Contains("'github'", ex.Message);
        Assert.Contains("'GitHub'", ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CaseOnlyNativeDuplicateIsRejectedWhenOneVariantWouldBeSkipped(bool skippedFirst)
    {
        string valid = "\"github\":{\"command\":\"native\"}", skipped = "\"GitHub\":{\"command\":\"foreign\",\"oauth\":{}}";
        Write("project/.mcp.json", "{\"mcpServers\":{" + (skippedFirst ? skipped + "," + valid : valid + "," + skipped) + "}}");
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject(stderr: stderr, diagnostics: diagnostics));
        Assert.Equal(skippedFirst ? "mcpServers.github" : "mcpServers.GitHub", ex.Key);
        Assert.Empty(stderr.ToString());
        Assert.Empty(diagnostics.Kinds);
    }

    [Fact]
    public void CaseOnlyNativeDuplicateErrorSanitizesServerNames()
    {
        Write("project/.mcp.json", "{\"mcpServers\":{\"a\\u001bb\":{\"command\":\"x\"},\"A\\u001bB\":{\"command\":\"y\"}}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers.A_B", ex.Key);
        Assert.DoesNotContain('\u001b', ex.Message);
    }

    [Fact]
    public void CaseOnlySettingsDuplicateIsRejectedWithoutLowerMcp()
    {
        string path = Write("project/.codeninja/settings.json",
            """{"mcp":{"servers":{"GitHub":{"command":"a"},"github":{"command":"b"}}}}""");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcp.servers.github", ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'github'", ex.Message);
        Assert.Contains("'GitHub'", ex.Message);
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

    [Fact]
    public void CaseOnlyUserSettingsDuplicateIsRejected()
    {
        string path = Write("xdg/codeninja/settings.json",
            """{"mcp":{"servers":{"GitHub":{"command":"a"},"github":{"command":"b"}}}}""");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcp.servers.github", ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'github'", ex.Message);
        Assert.Contains("'GitHub'", ex.Message);
    }

    [Fact]
    public void CaseOnlySettingsDuplicateErrorSanitizesServerNames()
    {
        string path = Write("project/.codeninja/settings.json",
            "{\"mcp\":{\"servers\":{\"a\\u001bb\":{\"command\":\"x\"},\"A\\u001bB\":{\"command\":\"y\"}}}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcp.servers.A_B", ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'A_B'", ex.Message);
        Assert.Contains("'a_b'", ex.Message);
        Assert.DoesNotContain('\u001b', ex.Message);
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
        Assert.Contains("MCP server 'é_b_c'", stderr.ToString());
        Assert.Contains("unknown key 'o__auth'", stderr.ToString());
        AssertSafeLabelText(stderr.ToString().TrimEnd('\r', '\n'));
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        using var record = JsonDocument.Parse(diagnostics.Text);
        Assert.Equal("é_b_c", record.RootElement.GetProperty("server").GetString());
        Assert.Equal("o__auth", record.RootElement.GetProperty("key").GetString());
    }

    [Theory]
    [InlineData("a\\r\\nb\\nc\\u2028d\\u0085e\\ff", "a b c d e f")]
    [InlineData("a\\tb\\u007fc\\u0000d", "a_b_c_d")]
    public void ServerLabelTurnsLineEndingsIntoSpacesAndOtherControlCharsIntoUnderscores(string jsonName, string label)
    {
        Write("project/.mcp.json", "{\"mcpServers\":{\"" + jsonName + "\":null}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers." + label, ex.Key);
        AssertSafeLabelText(ex.Message);
    }

    [Fact]
    public void ValidServerNamesWithControlCharsAreStoredUnchanged()
    {
        Write("project/.codeninja/settings.json", "{\"mcp\":{\"servers\":{\"a\\u0007b\":{\"command\":\"x\"}}}}");
        Write("project/.mcp.json", "{\"mcpServers\":{\"c\\u009bd\":{\"command\":\"y\"}}}");
        var servers = LoadProject().Mcp!.Servers!;
        Assert.Equal(["a\u0007b", "c\u009bd"], servers.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("null", "")]
    [InlineData("""{"command":4}""", ".command")]
    public void NativeServerValidationErrorNeutralizesControlCharsInServerName(string value, string suffix)
    {
        string path = Write("project/.mcp.json", "{\"mcpServers\":{" + ControlKey + ":" + value + "}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers.é_b_c" + suffix, ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'mcpServers.é_b_c" + suffix + "'", ex.Message);
        AssertSafeLabelText(ex.Message);
    }

    [Theory]
    [InlineData("null", "")]
    [InlineData("""{"command":4}""", ".command")]
    public void SettingsServerValidationErrorNeutralizesControlCharsInServerName(string value, string suffix)
    {
        string path = Write("project/.codeninja/settings.json", "{\"mcp\":{\"servers\":{" + ControlKey + ":" + value + "}}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcp.servers.é_b_c" + suffix, ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'mcp.servers.é_b_c" + suffix + "'", ex.Message);
        AssertSafeLabelText(ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CaseOnlyDuplicateErrorNeutralizesControlCharsInServerNames(bool native)
    {
        const string servers = """{"a\u0007b\u009bc\u202ed":{"command":"x"},"A\u0007B\u009bC\u202eD":{"command":"y"}}""";
        string path = native
            ? Write("project/.mcp.json", "{\"mcpServers\":" + servers + "}")
            : Write("project/.codeninja/settings.json", "{\"mcp\":{\"servers\":" + servers + "}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal(native ? "mcpServers.A_B_C_D" : "mcp.servers.A_B_C_D", ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'A_B_C_D'", ex.Message);
        Assert.Contains("'a_b_c_d'", ex.Message);
        AssertSafeLabelText(ex.Message);
    }

    // Quoted JSON name: x, BEL (U+0007), C1 CSI (U+009B), RLO (U+202E), y; its safe label is "x___y".
    private const string UnsafeKey = "\"x\\u0007\\u009b\\u202ey\"";
    private const string UnsafeLabel = "x___y";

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

    private string WriteServer(bool native, string name, string value) => native
        ? Write("project/.mcp.json", "{\"mcpServers\":{" + name + ":" + value + "}}")
        : Write("project/.codeninja/settings.json", "{\"mcp\":{\"servers\":{" + name + ":" + value + "}}}");

    private SettingsValidationException AssertSafeLabelError(string path, string key)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal(key, ex.Key);
        Assert.Equal(path, ex.FilePath);
        Assert.Contains("'" + key + "'", ex.Message);
        AssertSafeLabelText(ex.Message);
        return ex;
    }

    [Theory]
    [InlineData(true, "env")]
    [InlineData(true, "headers")]
    [InlineData(false, "env")]
    [InlineData(false, "headers")]
    public void EnvAndHeaderNameErrorsUseSafeLabel(bool native, string field)
    {
        string path = WriteServer(native, "\"s\"", "{\"" + field + "\":{" + UnsafeKey + ":1}}");
        AssertSafeLabelError(path, (native ? "mcpServers.s." : "mcp.servers.s.") + field + "." + UnsafeLabel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToolsSubKeyErrorUsesSafeLabel(bool native)
    {
        string path = WriteServer(native, "\"s\"", "{\"tools\":{" + UnsafeKey + ":[]}}");
        var ex = AssertSafeLabelError(path, (native ? "mcpServers.s" : "mcp.servers.s") + ".tools." + UnsafeLabel);
        Assert.Contains("Unknown key '" + UnsafeLabel + "'", ex.Message);
    }

    [Fact]
    public void SettingsUnknownServerFieldErrorUsesSafeLabel()
    {
        string path = WriteServer(false, "\"s\"", "{\"command\":\"c\"," + UnsafeKey + ":1}");
        var ex = AssertSafeLabelError(path, "mcp.servers.s." + UnsafeLabel);
        Assert.Contains("Unknown key '" + UnsafeLabel + "'", ex.Message);
    }

    [Fact]
    public void SettingsMcpUnknownKeyErrorUsesSafeLabel()
    {
        string path = Write("project/.codeninja/settings.json", "{\"mcp\":{" + UnsafeKey + ":1}}");
        var ex = AssertSafeLabelError(path, "mcp." + UnsafeLabel);
        Assert.Contains("Unknown key '" + UnsafeLabel + "'", ex.Message);
    }

    [Fact]
    public void NativeRootUnknownKeyErrorUsesSafeLabel()
    {
        string path = Write("project/.mcp.json", "{" + UnsafeKey + ":{}}");
        var ex = AssertSafeLabelError(path, UnsafeLabel);
        Assert.Contains("Unknown key '" + UnsafeLabel + "'", ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ServerNameErrorUsesSafeLabelForControlAndFormatChars(bool native)
    {
        string path = WriteServer(native, UnsafeKey, "null");
        AssertSafeLabelError(path, (native ? "mcpServers." : "mcp.servers.") + UnsafeLabel);
    }

    [Fact]
    public void NativeSkipWarningAndDiagnosticsUseSafeLabelForControlAndFormatChars()
    {
        Write("project/.mcp.json", "{\"mcpServers\":{" + UnsafeKey + ":{\"command\":\"x\",\"oauth\":{}}}}");
        var stderr = new StringWriter();
        var diagnostics = new Sink();
        var mcp = LoadProject(stderr: stderr, diagnostics: diagnostics).Mcp;
        Assert.True(mcp?.Servers is null or { Count: 0 });
        Assert.Contains("MCP server '" + UnsafeLabel + "'", stderr.ToString());
        AssertSafeLabelText(stderr.ToString().TrimEnd('\r', '\n'));
        Assert.Equal("mcp", Assert.Single(diagnostics.Kinds));
        using var record = JsonDocument.Parse(diagnostics.Text);
        Assert.Equal(UnsafeLabel, record.RootElement.GetProperty("server").GetString());
    }

    [Theory]
    [InlineData("a\\u202eb\\u2066c\\u2069d", "a_b_c_d")] // RLO, LRI, PDI
    [InlineData("a\\u200bb\\u200dc\\ufeffd", "a_b_c_d")] // zero-width space, zero-width joiner, BOM
    [InlineData("a\\udb40\\udc41b", "a_b")] // tag LATIN CAPITAL LETTER A (U+E0041): one scalar, one underscore
    public void ServerLabelReplacesEachFormatScalarWithOneUnderscore(string jsonName, string label)
    {
        Write("project/.mcp.json", "{\"mcpServers\":{\"" + jsonName + "\":null}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers." + label, ex.Key);
        AssertSafeLabelText(ex.Message);
    }

    [Fact]
    public void ServerLabelKeepsPrintableNonAsciiEmojiAndCombiningMarks()
    {
        // é, U+1F600 (emoji, surrogate pair), U+0301 (combining acute), x.
        Write("project/.mcp.json", "{\"mcpServers\":{\"\u00e9\\ud83d\\ude00\\u0301x\":null}}");
        var ex = Assert.Throws<SettingsValidationException>(() => LoadProject());
        Assert.Equal("mcpServers.\u00e9\U0001F600\u0301x", ex.Key);
    }

    [Fact]
    public void ValidNamesWithControlAndFormatCharsAreStoredUnchanged()
    {
        const string json = "\\u0007\\u009b\\u202e", raw = "\u0007\u009b\u202e"; // BEL, C1 CSI, RLO
        Write("project/.codeninja/settings.json", "{\"mcp\":{\"servers\":{\"a" + json + "b\":{\"command\":\"x\"," +
            "\"env\":{\"E" + json + "\":\"v\"},\"headers\":{\"H" + json + "\":\"v\"}}}}}");
        Write("project/.mcp.json", "{\"mcpServers\":{\"c" + json + "d\":{\"command\":\"y\"," +
            "\"env\":{\"F" + json + "\":\"v\"},\"headers\":{\"G" + json + "\":\"v\"}}}}");
        var servers = LoadProject().Mcp!.Servers!;
        Assert.Equal(["a" + raw + "b", "c" + raw + "d"], servers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("E" + raw, Assert.Single(servers["a" + raw + "b"].Env!).Key);
        Assert.Equal("H" + raw, Assert.Single(servers["a" + raw + "b"].Headers!).Key);
        Assert.Equal("F" + raw, Assert.Single(servers["c" + raw + "d"].Env!).Key);
        Assert.Equal("G" + raw, Assert.Single(servers["c" + raw + "d"].Headers!).Key);
    }

    [Fact]
    public void ExactDuplicateSettingsServerNameIsAcceptedAndLastWins()
    {
        Write("project/.codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"a"},"s":{"command":"b"}}}}""");
        var servers = LoadProject().Mcp!.Servers!;
        Assert.Equal("b", Assert.Single(servers).Value.Command);
    }

    [Fact]
    public void CaseOnlySettingsVariantInDiscardedEarlierServersBlockIsNotRejected()
    {
        Write("project/.codeninja/settings.json",
            """{"mcp":{"servers":{"GitHub":{"command":"first"}},"servers":{"github":{"command":"second"}}}}""");
        var servers = LoadProject().Mcp!.Servers!;
        Assert.Equal(["github"], servers.Keys);
        Assert.Equal("second", servers["github"].Command);
    }

    [Fact]
    public void CaseOnlyVariantInDiscardedEarlierBlockIsNotRejected()
    {
        Write("project/.mcp.json", """{"mcpServers":{"GitHub":{"command":"first"}},"mcpServers":{"github":{"command":"second"}}}""");
        var servers = LoadProject().Mcp!.Servers!;
        Assert.Equal(["github"], servers.Keys);
        Assert.Equal("second", servers["github"].Command);
    }

    [Fact]
    public void SkipInEarlierMcpServersBlockDoesNotSuppressLowerLayers()
    {
        Write("xdg/codeninja/settings.json", """{"mcp":{"servers":{"s":{"command":"user"}}}}""");
        Write("project/.mcp.json", """{"mcpServers":{"s":{"command":"first","oauth":{}}},"mcpServers":{"n":{"command":"native"}}}""");
        var servers = LoadProject().Mcp!.Servers!;
        Assert.Equal(["n", "s"], servers.Keys.Order());
        Assert.Equal("user", servers["s"].Command);
        Assert.Equal("native", servers["n"].Command);
    }

    [Fact]
    public void SkippedNativeServerWithoutLowerDefinitionIsSimplyAbsent()
    {
        Write("project/.mcp.json", """{"mcpServers":{"s":{"command":"native","oauth":{}}}}""");
        var stderr = new StringWriter();
        var mcp = LoadProject(stderr: stderr).Mcp;
        Assert.False(mcp?.Servers?.ContainsKey("s") ?? false);
        Assert.Contains("unknown key 'oauth'", stderr.ToString());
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
