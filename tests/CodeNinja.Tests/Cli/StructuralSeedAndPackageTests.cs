using System.Xml.Linq;
using Xunit;

namespace CodeNinja.Tests.Cli;

public class StructuralSeedAndPackageTests
{
    private static string FindRepoRoot()
    {
        string? dir = Directory.GetCurrentDirectory();
        while (dir != null && !File.Exists(Path.Combine(dir, "CodeNinja.slnx")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }

        return dir ?? throw new InvalidOperationException("Could not find repository root containing CodeNinja.slnx");
    }

    [Theory]
    [InlineData("Cli")]
    [InlineData("Session")]
    [InlineData("Providers")]
    [InlineData("Tools")]
    [InlineData("Hooks")]
    [InlineData("Agents")]
    [InlineData("Skills")]
    [InlineData("Mcp")]
    [InlineData("Search")]
    [InlineData("CodeIntel")]
    [InlineData("Jev")]
    [InlineData("Config")]
    [InlineData("Prompts")]
    public void StructuralSeed_All13ComponentFoldersExist(string folderName)
    {
        string root = FindRepoRoot();
        string folderPath = Path.Combine(root, "src", "CodeNinja", folderName);

        Assert.True(Directory.Exists(folderPath), $"Expected component folder '{folderName}' does not exist at {folderPath}");
    }

    [Fact]
    public void StructuralSeed_ProgramFileExists()
    {
        string root = FindRepoRoot();
        string filePath = Path.Combine(root, "src", "CodeNinja", "Program.cs");

        Assert.True(File.Exists(filePath), $"Expected entry point file 'Program.cs' does not exist at {filePath}");
    }

    [Fact]
    public void StructuralSeed_McpToolsFileExists()
    {
        string root = FindRepoRoot();
        string filePath = Path.Combine(root, "src", "CodeNinja", "Tools", "McpTools.cs");

        Assert.True(File.Exists(filePath), $"Expected tools file 'McpTools.cs' does not exist at {filePath}");
    }

    [Fact]
    public void StructuralSeed_SkillToolFactoryFileExists()
    {
        string root = FindRepoRoot();
        string filePath = Path.Combine(root, "src", "CodeNinja", "Cli", "SkillToolFactory.cs");

        Assert.True(File.Exists(filePath), $"Expected CLI file 'SkillToolFactory.cs' does not exist at {filePath}");
    }

    [Fact]
    public void CodeNinjaCsproj_PinsRequiredPackagesExactly()
    {
        string root = FindRepoRoot();
        string csprojPath = Path.Combine(root, "src", "CodeNinja", "CodeNinja.csproj");
        Assert.True(File.Exists(csprojPath), $"Project file missing: {csprojPath}");

        var doc = XDocument.Load(csprojPath);
        var packageRefs = doc.Descendants("PackageReference").ToList();

        var meai = packageRefs.FirstOrDefault(p => (string?)p.Attribute("Include") == "Microsoft.Extensions.AI");
        Assert.NotNull(meai);
        Assert.Equal("10.10.0", (string?)meai.Attribute("Version"));

        var treeSitter = packageRefs.FirstOrDefault(p => (string?)p.Attribute("Include") == "TreeSitter.DotNet");
        Assert.NotNull(treeSitter);
        Assert.Equal("1.3.0", (string?)treeSitter.Attribute("Version"));

        var sysCmd = packageRefs.FirstOrDefault(p => (string?)p.Attribute("Include") == "System.CommandLine");
        Assert.NotNull(sysCmd);
        Assert.Equal("2.0.12", (string?)sysCmd.Attribute("Version"));
    }

    [Fact]
    public void CodeNinjaCsproj_IsConfiguredAsDotNetTool()
    {
        string root = FindRepoRoot();
        string csprojPath = Path.Combine(root, "src", "CodeNinja", "CodeNinja.csproj");
        var doc = XDocument.Load(csprojPath);

        var packAsTool = doc.Descendants("PackAsTool").FirstOrDefault();
        Assert.NotNull(packAsTool);
        Assert.Equal("true", packAsTool.Value);

        var toolCommandName = doc.Descendants("ToolCommandName").FirstOrDefault();
        Assert.NotNull(toolCommandName);
        Assert.Equal("codeninja", toolCommandName.Value);
    }
}
