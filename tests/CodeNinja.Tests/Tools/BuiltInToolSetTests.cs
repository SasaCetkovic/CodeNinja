using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class BuiltInToolSetTests
{
    private static IReadOnlyList<AITool> Build(string? editFormat = null, string shell = "bash") =>
        PromptAssembler.BuildToolsParameter(BuiltInTools.Create("/tmp/repo", new Settings(Tools: new ToolSettings(Shell: shell)), editFormat));

    private static string CanonicalJson(IEnumerable<AITool> tools) =>
        JsonSerializer.Serialize(tools.Cast<AIFunction>().Select(t => new { t.Name, t.Description, Schema = t.JsonSchema }), TestJson.Options);

    /// <summary>
    /// The metadata the mode gate decides by: each tool's access, the path arguments a write tool's scope check reads, and
    /// whether the tool owns its timeout (the shell tools and LSP, which is bounded by lsp.timeout).
    /// </summary>
    [Theory]
    [InlineData("Bash", ToolAccess.Exec, null)]
    [InlineData("Zsh", ToolAccess.Exec, null)]
    [InlineData("PowerShell", ToolAccess.Exec, null)]
    [InlineData("Read", ToolAccess.Read, null)]
    [InlineData("Grep", ToolAccess.Read, null)]
    [InlineData("Glob", ToolAccess.Read, null)]
    [InlineData("Search", ToolAccess.Read, null)]
    [InlineData("Symbols", ToolAccess.Read, null)]
    [InlineData("LSP", ToolAccess.Read, null)]
    [InlineData("Write", ToolAccess.Write, "file_path")]
    [InlineData("Edit", ToolAccess.Write, "file_path")]
    [InlineData("Delete", ToolAccess.Write, "file_path")]
    public void EveryTool_CarriesItsAccessAndPathArgs(string name, ToolAccess access, string? pathArg)
    {
        var tools = Build(shell: access == ToolAccess.Exec ? name.ToLowerInvariant() : "bash");
        var tool = Assert.IsType<ToolFunction>(tools.Single(t => t.Name == name));

        Assert.Equal(access, ToolFunction.GetAccess(tool));
        if (pathArg is null)
        {
            Assert.False(tool.AdditionalProperties.ContainsKey(ToolFunction.PathArgsKey));
        }
        else
        {
            Assert.Equal([pathArg], Assert.IsAssignableFrom<IEnumerable<string>>(tool.AdditionalProperties[ToolFunction.PathArgsKey]));
        }
        Assert.Equal(access == ToolAccess.Exec || name == "LSP", tool.ManagesOwnTimeout);
    }

    [Fact]
    public void UnsetShell_ExposesOnlyThePlatformDefault()
    {
        var expected = OperatingSystem.IsMacOS() ? "Zsh" : OperatingSystem.IsWindows() ? "PowerShell" : "Bash";
        Assert.Equal(expected.ToLowerInvariant(), Shells.PlatformDefault());
        Assert.Equal(expected, BuiltInTools.ShellToolName(null));
        var tools = BuiltInTools.Create(Path.GetTempPath(), DefaultSettings.Get());
        Assert.Equal(expected, Assert.Single(tools, t => t.Name is "Bash" or "Zsh" or "PowerShell").Name);
    }

    [Theory]
    [InlineData("generated")]
    [InlineData("generated/code.cs")]
    public async Task Grep_RespectsIgnoreSettingForExplicitPathsWithoutGlobOrType(string scope)
    {
        string root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-grep-ignore-").FullName);
        try
        {
            File.WriteAllText(Path.Combine(root, ".ignore"), "generated/\n");
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "generated")).FullName, "code.cs");
            File.WriteAllText(file, "class Needle {}\n");
            var tools = BuiltInTools.Create(root, new Settings(Search: new SearchSettings(RespectIgnore: true)));
            var grep = Assert.IsType<ToolFunction>(tools.Single(t => t.Name == GrepTool.Name));
            var args = new AIFunctionArguments { ["pattern"] = "Needle", ["path"] = scope };

            Assert.Equal("No matches found", await grep.InvokeAsync(args));
            args["respectIgnore"] = false;
            Assert.Equal(file, await grep.InvokeAsync(args));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Read_TakesItsFullReadLimitFromToolsReadMaxFullChars()
    {
        // 1,500 lines of 100 characters: 150,000, over the 100,000 default and under a 200,000 setting.
        string file = Path.Combine(Path.GetTempPath(), "cn-read-limit-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllLines(file, Enumerable.Range(1, 1500).Select(i => $"line{i:D4}".PadRight(100, '-')));
        try
        {
            async Task<string> FullRead(ToolSettings tools)
            {
                var read = (AIFunction)BuiltInTools.Create("/tmp/repo", new Settings(Tools: tools)).Single(t => t.Name == ReadTool.Name);
                return Assert.IsType<string>(await read.InvokeAsync(new AIFunctionArguments { ["file_path"] = file, ["full"] = true }, CancellationToken.None));
            }

            Assert.StartsWith("error:", await FullRead(new ToolSettings()));
            var whole = await FullRead(new ToolSettings(Read: new ReadToolSettings(MaxFullChars: 200_000)));
            Assert.Equal(1500, whole.TrimEnd('\n').Split('\n').Length);
            Assert.EndsWith("  1500\tline1500".PadRight(107, '-') + "\n", whole);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void TwoBuilds_AreByteStable_AndHashTheSame()
    {
        var first = Build();
        var second = Build(EditFormats.SearchReplace);
        var parts = new PrefixParts("v", "i");

        Assert.Equal(CanonicalJson(first), CanonicalJson(second));
        Assert.Equal(PrefixHashes.Compute(first, parts).Tools, PrefixHashes.Compute(second, parts).Tools);
        Assert.DoesNotContain("cn.", CanonicalJson(first));
    }
}
