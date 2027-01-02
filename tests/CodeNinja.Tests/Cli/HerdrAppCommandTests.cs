using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class HerdrAppCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-herdr-").FullName;
    private readonly string? _original = Environment.GetEnvironmentVariable("HERDR_APP_HOME");
    private string Home => Path.Combine(_root, "app home");
    private string Mod => Path.Combine(Home, "mods", "codeninja");
    private string Programs => Path.Combine(Home, "programs.json");

    public HerdrAppCommandTests() => Environment.SetEnvironmentVariable("HERDR_APP_HOME", Home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HERDR_APP_HOME", _original);
        Directory.Delete(_root, recursive: true);
    }

    private static async Task Run(string verb, bool success = true)
    {
        var result = await ProgramHarness.RunAsync(["integration", verb, "herdr-app"], trustProject: false);
        if (success) Assert.True(result.ExitCode == 0, result.Stderr);
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("failed", result.Stderr);
        }
    }

    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();

    [Fact]
    public void UsesAbsoluteOverridesOnlyAndFallsBackToProfileDotConfigOnEveryPlatform()
    {
        using var config = new HermeticUserConfig(_root);
        Assert.Equal(Home, HerdrAppCommand.AppHome());
        Environment.SetEnvironmentVariable("HERDR_APP_HOME", "project");
        Assert.Equal(Path.Combine(config.ConfigHome, "herdr-app"), HerdrAppCommand.AppHome());
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "relative");
        Assert.Equal(Path.Combine(config.Home, ".config", "herdr-app"), HerdrAppCommand.AppHome());
    }

    [Fact]
    public async Task InstallMergesUserTableAndEmbedsUndockedModWithIcon_UninstallOnlyRemovesOwnedData()
    {
        const string user = """{"programs":{"custom":{"run":["my-tool"]}},"shells":["xonsh"],"extra":{"keep":"✓"}}""";
        var live = Directory.CreateDirectory(Path.Combine(Home, "codeninja-live")).FullName;
        var ping = Path.Combine(live, "ping");
        File.WriteAllText(ping, "live");
        File.WriteAllText(Programs, user);
        await Run("install");
        var launcher = Read(Programs)["programs"]!["codeninja"]!;
        Assert.Equal("CodeNinja", launcher["name"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(new JsonArray("codeninja"), launcher["run"]));
        Assert.Equal("mods/codeninja/codeninja.svg", launcher["icon"]!.GetValue<string>());
        Assert.Contains("<svg", File.ReadAllText(Path.Combine(Mod, "codeninja.svg")));
        Assert.NotEmpty(File.ReadAllText(Path.Combine(Mod, "bridge.js")));
        Assert.NotEmpty(File.ReadAllText(Path.Combine(Mod, "main.js")));
        Assert.Equal("none", Read(Path.Combine(Mod, "mod.json"))["place"]!.GetValue<string>());

        var installed = File.ReadAllBytes(Programs);
        await Run("install");
        await Run("update");
        Assert.Equal(installed, File.ReadAllBytes(Programs));
        await Run("uninstall");
        await Run("uninstall");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(user), Read(Programs)));
        Assert.False(Directory.Exists(Mod));
        Assert.Equal("live", File.ReadAllText(ping));
    }

    [Fact]
    public async Task UpdateReplacesAnOlderManagedVersionAndRestoresMissingAssets_NotUserFiles()
    {
        await Run("install");
        var main = Path.Combine(Mod, "main.js");
        var current = File.ReadAllBytes(main);
        var marker = Path.Combine(Mod, ".codeninja.json");
        var manifest = Read(marker);
        File.WriteAllText(main, "old version");
        manifest["files"]!["main.js"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(main)));
        File.WriteAllText(marker, TestJson.Serialize(manifest));
        File.Delete(Path.Combine(Mod, "bridge.js"));
        var extra = Path.Combine(Mod, "personal.js");
        File.WriteAllText(extra, "mine");

        await Run("update");
        Assert.Equal(current, File.ReadAllBytes(main));
        Assert.True(File.Exists(Path.Combine(Mod, "bridge.js")));
        await Run("uninstall");
        Assert.False(File.Exists(Programs));
        Assert.Equal(extra, Assert.Single(Directory.GetFiles(Mod)));
        Assert.Equal("mine", File.ReadAllText(extra));
    }

    [Fact]
    public async Task UpdatesPreserveCustomLaunchArgumentsWithoutTakingOwnershipOfThem()
    {
        await Run("install");
        var root = Read(Programs);
        root["programs"]!["codeninja"]!["run"] = new JsonArray("/usr/bin/env", "DOTNET_GCgen0size=2000000", "CodeNinja", "--mode", "edit");
        var custom = TestJson.Serialize(root);
        File.WriteAllText(Programs, custom);
        var bridge = Path.Combine(Mod, "bridge.js");
        File.Delete(bridge);
        await Run("update");
        Assert.True(File.Exists(bridge));
        await Run("install");
        Assert.Equal(custom, File.ReadAllText(Programs));
        await Run("uninstall", success: false);
        Assert.Equal(custom, File.ReadAllText(Programs));
        root["programs"]!["codeninja"]!["run"] = new JsonArray("codeninja");
        File.WriteAllText(Programs, TestJson.Serialize(root));
        await Run("uninstall");
        Assert.False(File.Exists(Programs));
    }

    [Fact]
    public async Task ReinstallPreservesGeneratedEditorFilesLeftAfterUninstall()
    {
        await Run("install");
        var types = Path.Combine(Mod, "gpui-kit.d.ts");
        var config = Path.Combine(Mod, "jsconfig.json");
        File.WriteAllText(types, "// generated");
        File.WriteAllText(config, "{}");
        await Run("uninstall");
        Assert.False(File.Exists(Path.Combine(Mod, "main.js")));
        await Run("install");
        Assert.True(File.Exists(Path.Combine(Mod, "main.js")));
        Assert.Equal("// generated", File.ReadAllText(types));
        Assert.Equal("{}", File.ReadAllText(config));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"programs":null}""")]
    [InlineData("""{"programs":{},"programs":{}}""")]
    [InlineData("""{"programs":{"codeninja":{"name":"Mine"}}}""")]
    [InlineData("""{"programs":{"CodeNinja":{"run":["mine"]}}}""")]
    public async Task RefusesMalformedOrConflictingProgramsBeforeInstallingAnything(string user)
    {
        Directory.CreateDirectory(Home);
        File.WriteAllText(Programs, user);
        await Run("install", success: false);
        Assert.Equal(user, File.ReadAllText(Programs));
        Assert.False(Directory.Exists(Mod));
    }

    [Fact]
    public async Task ASecondCaseVariantBlocksUpdatesButUninstallLeavesItAlone()
    {
        await Run("install");
        var root = Read(Programs);
        var custom = JsonNode.Parse("""{"run":["mine"]}""");
        root["programs"]!["CODENINJA"] = custom;
        File.WriteAllText(Programs, TestJson.Serialize(root));
        var icon = Path.Combine(Mod, "codeninja.svg");
        File.Delete(icon);

        await Run("update", success: false);
        Assert.False(File.Exists(icon));
        Assert.True(JsonNode.DeepEquals(root, Read(Programs)));
        await Run("uninstall");
        var entry = Assert.Single(Read(Programs)["programs"]!.AsObject());
        Assert.Equal("CODENINJA", entry.Key);
        Assert.True(JsonNode.DeepEquals(custom, entry.Value));
    }

    [Fact]
    public async Task NeverAdoptsAnExistingMod()
    {
        Directory.CreateDirectory(Mod);
        var mine = Path.Combine(Mod, "main.js");
        File.WriteAllText(mine, "personal");
        await Run("install", success: false);
        Assert.Equal("personal", File.ReadAllText(mine));
        Assert.False(File.Exists(Programs));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProtectsLocalEditsBeforeUpdatingOrUninstallingAnyFile(bool launcher)
    {
        await Run("install");
        var edited = launcher ? Programs : Path.Combine(Mod, "main.js");
        var content = launcher ? """{"programs":{"codeninja":{"run":["my-ninja"]}}}""" : "my mod";
        File.WriteAllText(edited, content);
        var icon = Path.Combine(Mod, "codeninja.svg");
        File.Delete(icon);

        await Run("update", success: false);
        Assert.False(File.Exists(icon));
        await Run("uninstall", success: false);
        Assert.Equal(content, File.ReadAllText(edited));
        Assert.True(File.Exists(Path.Combine(Mod, "bridge.js")));
        Assert.True(File.Exists(Programs));
    }

    [SymlinkFact]
    public async Task RejectsLinkedModDirectoryAndLauncherEvenWhenDestinationIsMissing()
    {
        Directory.CreateDirectory(Home);
        var target = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var link = Path.Combine(Home, "mods");
        Directory.CreateSymbolicLink(link, target);
        await Run("install", success: false);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Directory.Delete(link);
        File.CreateSymbolicLink(Programs, Path.Combine(target, "missing.json"));
        await Run("install", success: false);
        Assert.NotNull(new FileInfo(Programs).LinkTarget);
        Assert.False(Directory.Exists(Mod));
        File.Delete(Programs);
        Directory.CreateDirectory(Mod);
        File.CreateSymbolicLink(Path.Combine(Mod, "jsconfig.json"), Path.Combine(target, "missing.json"));
        await Run("install", success: false);
        Assert.False(File.Exists(Programs));
    }
}
