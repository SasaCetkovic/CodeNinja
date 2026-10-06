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
