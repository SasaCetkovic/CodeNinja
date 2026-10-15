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
        JsonSerializer.Serialize(tools.Cast<AIFunction>().Select(t => new { t.Name, t.Description, Schema = t.JsonSchema }));

    /// <summary>
    /// The metadata the mode gate decides by: each tool's access, the path arguments a write tool's scope check reads, and
    /// whether the tool owns its timeout (the shell tools and LSP, which is bounded by lsp.timeout).
    /// </summary>
    [Theory]
    [InlineData("Bash", "exec", null)]
    [InlineData("PowerShell", "exec", null)]
    [InlineData("Read", "read", null)]
    [InlineData("Grep", "read", null)]
    [InlineData("Glob", "read", null)]
    [InlineData("Search", "read", null)]
    [InlineData("Symbols", "read", null)]
    [InlineData("LSP", "read", null)]
    [InlineData("Write", "write", "file_path")]
    [InlineData("Edit", "write", "file_path")]
    [InlineData("Delete", "write", "file_path")]
    public void EveryTool_CarriesItsAccessAndPathArgs(string name, string access, string? pathArg)
    {
        var tools = Build(shell: name == "PowerShell" ? "powershell" : "bash");
        var tool = Assert.IsType<ToolFunction>(tools.Single(t => t.Name == name));

        Assert.Equal(access, ToolFunction.ToolAccess(tool));
        if (pathArg is null)
        {
            Assert.False(tool.AdditionalProperties.ContainsKey(ToolFunction.PathArgsKey));
        }
        else
        {
            Assert.Equal([pathArg], Assert.IsAssignableFrom<IEnumerable<string>>(tool.AdditionalProperties[ToolFunction.PathArgsKey]));
        }
        Assert.Equal(access == "exec" || name == "LSP", tool.ManagesOwnTimeout);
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
