using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Session;
using CodeNinja.Tests.Tools;

namespace CodeNinja.Tests.Config;

public sealed class VerifySettingsTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("verify-settings-");
    private string Project => Path.Combine(_temp.FullName, "checkout");
    private string Xdg => Path.Combine(_temp.FullName, "xdg");
    private string Home => Path.Combine(_temp.FullName, "home");
    private string ProjectPath => SettingsLoader.ResolveProjectConfigPath(Project);
    private string LocalPath => SettingsLoader.ResolveProjectConfigPath(Project, local: true);

    public void Dispose() => _temp.Delete(recursive: true);

    private Settings Load() => SinkLoggers.UnloggedSettings.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home);

    private static void Put(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void DefaultsOff_AndMergesModeAndSolutionSeparately()
    {
        Assert.Null(Load().Tools?.Verify);
        Assert.Equal(new VerifyToolSettings("off"), SettingsLoader.ParseSettingsText("seed", UserSettingsFile.DefaultContent()).Tools?.Verify);
        var userPath = SettingsLoader.ResolveUserConfigPath(Xdg, Home);
        Put(userPath, """{"tools":{"verify":{"solution":"nested/one.slnx"}}}""");
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live"}}}""");
        Put(Path.Combine(Project, "nested", "one.slnx"), "<Solution />");

        Assert.Equal(new VerifyToolSettings("live", "nested/one.slnx"), Load().Tools?.Verify);

        Put(LocalPath, """{"tools":{"verify":{"mode":"off"}}}""");
        File.Delete(Path.Combine(Project, "nested", "one.slnx"));
        Assert.Equal(new VerifyToolSettings("off", "nested/one.slnx"), Load().Tools?.Verify);
    }

    [Theory]
    [InlineData("""{"mode":"snapshot"}""", "tools.verify.mode")]
    [InlineData("""{"mode":"LIVE"}""", "tools.verify.mode")]
    [InlineData("""{"solution":""}""", "tools.verify.solution")]
    [InlineData("""{"solution":"up/../one.sln"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"/checkout/one.slnx"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"C:one.sln"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"nested\\one.sln"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"nested/one.csproj"}""", "tools.verify.solution")]
    public void InvalidLayer_ReportsExactKey(string verify, string key)
    {
        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", "{\"tools\":{\"verify\":" + verify + "}}"));
        Assert.Equal(key, error.Key);
    }

    [Fact]
    public void LiveRequiresAnExistingRegularSolution_AndAttributesErrorsToTheRecipe()
    {
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live"}}}""");
        Put(LocalPath, """{"tools":{"maxRepairs":1}}""");
        var missing = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal(("tools.verify.solution", ProjectPath), (missing.Key, missing.FilePath));

        Put(LocalPath, """{"tools":{"verify":{"solution":"missing.sln"}}}""");
        var absent = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal(("tools.verify.solution", LocalPath), (absent.Key, absent.FilePath));
        Directory.CreateDirectory(Path.Combine(Project, "missing.sln"));
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [SymlinkFact]
    public void LiveRejectsLinksAtAnyRecipeComponent()
    {
        var target = _temp.CreateSubdirectory("outside").FullName;
        var solution = Path.Combine(target, "one.sln");
        Put(solution, "");
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"one.sln"}}}""");
        File.CreateSymbolicLink(Path.Combine(Project, "one.sln"), solution);
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);

        Directory.CreateSymbolicLink(Path.Combine(Project, "nested"), target);
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"nested/one.sln"}}}""");
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [Fact]
    public void LiveRejectsHardLinkedSolutions()
    {
        var target = Path.Combine(_temp.FullName, "outside.slnx");
        Put(target, "<Solution />");
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"one.slnx"}}}""");
        File.CreateHardLink(Path.Combine(Project, "one.slnx"), target);
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [PlatformFact(Needs.Unix)]
    public async Task LiveRejectsFifosWithoutOpeningThem()
    {
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"one.sln"}}}""");
        await TestFifo.CreateAsync(Path.Combine(Project, "one.sln"));
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [Fact]
    public void Editor_RequiresRestart_AndLeavesAValidRecipeIntactOnError()
    {
        var editor = new SettingsEditor(Project, Xdg, Home);
        var mode = SettingsEditor.Require("tools.verify.mode");
        var solution = SettingsEditor.Require("tools.verify.solution");
        Assert.False(mode.Live);
        Assert.False(solution.Live);
        Assert.Equal("\"off\"", editor.Show(mode).Effective.Value);
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, mode.Name, "live"));
        Assert.False(File.Exists(ProjectPath));

        Put(Path.Combine(Project, "one.sln"), "");
        editor.Set(SettingsLayer.Project, solution.Name, "one.sln");
        editor.Set(SettingsLayer.Project, mode.Name, "live");
        Assert.Throws<SettingsEditException>(() => editor.Unset(SettingsLayer.Project, solution.Name));
        Assert.Equal(new VerifyToolSettings("live", "one.sln"), Load().Tools?.Verify);
    }

    [Fact]
    public void Harness_ExposesVerifyOnlyForTrustedOptInAndEffectiveShell()
    {
        var live = new Settings(Tools: new ToolSettings(Shell: "bash", Verify: new VerifyToolSettings("live", "one.sln")));
        var standard = HarnessPolicy.Resolve(live, AgentMode.Edit);
        Assert.True(standard.Includes("Verify"));
        Assert.True(standard.VerifyEnabled);
        Assert.Null(standard.ToolNames);
        Assert.False(HarnessPolicy.Resolve(new Settings(), AgentMode.Edit).Includes("Verify"));
        Assert.False(HarnessPolicy.Resolve(live with { Restricted = true }, AgentMode.Edit).Includes("Verify"));
        Assert.False(HarnessPolicy.Resolve(live with { Harness = new HarnessSettings("lean") }, AgentMode.Edit).Includes("Verify"));

        var custom = live with { Harness = new HarnessSettings("custom", Tools: ["Read", "Bash", "Verify"]) };
        Assert.True(HarnessPolicy.Resolve(custom, AgentMode.Edit).Includes("Verify"));
        var off = custom with { Tools = new ToolSettings(Shell: "bash", Verify: new VerifyToolSettings("off")) };
        Assert.DoesNotContain("Verify", HarnessPolicy.Resolve(off, AgentMode.Edit).ToolNames!);
        var noShell = live with { Harness = new HarnessSettings("custom", Tools: ["Read", "Verify"]) };
        Assert.Contains("selected shell (Bash)", Assert.Throws<SettingsValidationException>(() => HarnessPolicy.Resolve(noShell, AgentMode.Edit)).Reason);
    }
}
