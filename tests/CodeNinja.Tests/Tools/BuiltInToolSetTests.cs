using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class BuiltInToolSetTests
{
    private static IReadOnlyList<AITool> Build(string? editFormat = null) =>
        PromptAssembler.BuildToolsParameter(BuiltInTools.Create("/tmp/repo", new Settings(), editFormat));

    private static string CanonicalJson(IEnumerable<AITool> tools) =>
        JsonSerializer.Serialize(tools.Cast<AIFunction>().Select(t => new { t.Name, t.Description, Schema = t.JsonSchema }));

    [Fact]
    public void ToolSet_IsSortedByName()
    {
        Assert.Equal(["Edit", "Glob", "Grep", "Read", "Write"], Build().Select(t => t.Name));
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    public void WriteTools_CarryWriteAccessAndPathArgs(string name)
    {
        var tool = Assert.IsAssignableFrom<AIFunction>(Build().Single(t => t.Name == name));

        Assert.Equal("write", tool.AdditionalProperties[ToolFunction.AccessKey]);
        Assert.Equal(["file_path"], Assert.IsAssignableFrom<IEnumerable<string>>(tool.AdditionalProperties[ToolFunction.PathArgsKey]));
        Assert.Equal("write", ToolFunction.ToolAccess(tool));
    }

    [Fact]
    public void ReadTools_HaveNoPathArgs()
    {
        foreach (var tool in Build().Cast<AIFunction>().Where(t => t.Name is "Read" or "Grep" or "Glob"))
        {
            Assert.Equal("read", ToolFunction.ToolAccess(tool));
            Assert.False(tool.AdditionalProperties.ContainsKey(ToolFunction.PathArgsKey));
        }
    }

    [Fact]
    public void ToolAccess_MissingMetadata_IsExec()
    {
        Assert.Equal("exec", ToolFunction.ToolAccess(AIFunctionFactory.Create(() => "x", "plain")));
    }

    [Fact]
    public void TwoBuilds_AreByteStable_AndHashTheSame()
    {
        var first = Build();
        var second = Build(EditFormats.SearchReplace);

        Assert.Equal(CanonicalJson(first), CanonicalJson(second));
        Assert.Equal(PrefixHashes.Compute(first, "v", "i").Tools, PrefixHashes.Compute(second, "v", "i").Tools);
        Assert.DoesNotContain("cn.", CanonicalJson(first));
    }

    [Theory]
    [InlineData("diff")]
    [InlineData("str_replace")]
    [InlineData("")]
    public void UnsupportedEditFormat_Throws(string editFormat)
    {
        Assert.Throws<ArgumentException>(() => BuiltInTools.Create("/tmp/repo", new Settings(), editFormat));
    }
}
