using System.Text;
using CodeNinja.Config;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Tests.Config;

/// <summary>The shared frontmatter reader and definition-file walk (B6).</summary>
public sealed class FrontmatterTests : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly string _root = Directory.CreateTempSubdirectory("cn-frontmatter-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("---\nname: a\n---\nbody", "name: a\n", "body")]
    [InlineData("\uFEFF---\r\nname: a\r\nx: 1\r\n---\r\nbody\r\n", "name: a\nx: 1\n", "body\r\n")]
    [InlineData("---\n---\n", "", "")]
    [InlineData("---\nname: a\n---", "name: a\n", "")]
    public void Split_FindsTheHeaderAndBody(string text, string header, string body)
    {
        var split = Frontmatter.Split(text);

        Assert.Equal(FrontmatterStatus.Found, split.Status);
        Assert.Equal(header, split.Header);
        Assert.Equal(body, text[(int)split.BodyStart..]);
    }

    [Theory]
    [InlineData("", FrontmatterStatus.Missing)]
    [InlineData("name: a\n---\n", FrontmatterStatus.Missing)]
    [InlineData("--- \nname: a\n---\n", FrontmatterStatus.Missing)]
    [InlineData("---\nname: a\n", FrontmatterStatus.Unclosed)]
    [InlineData("---\nname: a\n----\n--- \n", FrontmatterStatus.Unclosed)]
    public void Split_ReportsAMissingOrUnclosedBlock(string text, FrontmatterStatus status)
    {
        Assert.Equal(status, Frontmatter.Split(text).Status);
    }

    [Fact]
    public void ReadHeader_ReadsOnlyThroughTheClosingLine_AndNeverDecodesTheBody()
    {
        var path = Path.Combine(_root, "SKILL.md");
        var bytes = new List<byte>();
        bytes.AddRange("---\r\nname: é\r\n---\r\n"u8.ToArray());
        bytes.AddRange(new byte[] { 0xFF, 0xFE, 0xFD });
        File.WriteAllBytes(path, bytes.ToArray());

        var split = Frontmatter.ReadHeader(path, StrictUtf8);

        Assert.Equal(FrontmatterStatus.Found, split.Status);
        Assert.Equal("name: é\n", split.Header);
        Assert.Equal(bytes.Count - 3, split.BodyStart);
    }

    [Fact]
    public void ReadHeader_HeaderLongerThanOneChunk_IsReadWhole()
    {
        var path = Path.Combine(_root, "long.md");
        var description = new string('x', 20_000);
        File.WriteAllText(path, $"---\nname: a\ndescription: {description}\n---\nbody");

        var split = Frontmatter.ReadHeader(path, StrictUtf8);

        Assert.Equal($"name: a\ndescription: {description}\n", split.Header);
    }

    [Fact]
    public void ReadHeader_InvalidUtf8InTheHeader_Throws()
    {
        var path = Path.Combine(_root, "bad.md");
        File.WriteAllBytes(path, [.. "---\nname: "u8.ToArray(), 0xFF, .. "\n---\n"u8.ToArray()]);

        Assert.Throws<DecoderFallbackException>(() => Frontmatter.ReadHeader(path, StrictUtf8));
    }

    [Theory]
    [InlineData("name: a\n", FrontmatterStatus.Missing)]
    [InlineData("---\nname: a\n", FrontmatterStatus.Unclosed)]
    public void ReadHeader_ReportsAMissingOrUnclosedBlock(string text, FrontmatterStatus status)
    {
        var path = Path.Combine(_root, "x.md");
        File.WriteAllText(path, text);

        Assert.Equal(status, Frontmatter.ReadHeader(path, StrictUtf8).Status);
    }

    [Fact]
    public void Mapping_ParsesOneMapping_AndRefusesAnythingElse()
    {
        var mapping = Frontmatter.Mapping("name: a\n");
        Assert.Equal("a", ((YamlScalarNode)mapping.Children[new YamlScalarNode("name")]).Value);

        Assert.Equal("frontmatter must be a YAML mapping", Assert.Throws<FormatException>(() => Frontmatter.Mapping("- a\n")).Message);
        Assert.Throws<FormatException>(() => Frontmatter.Mapping(""));
    }

    [Fact]
    public void Walk_VisitsMatchingFilesInOrdinalOrder_SkipsLinkedFolders_AndReportsFailures()
    {
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        Directory.CreateDirectory(Path.Combine(_root, "a", "nested"));
        File.WriteAllText(Path.Combine(_root, "b", "x.md"), "");
        File.WriteAllText(Path.Combine(_root, "a", "nested", "y.md"), "");
        File.WriteAllText(Path.Combine(_root, "a", "skip.txt"), "");
        File.WriteAllText(Path.Combine(_root, "a", "fail.md"), "");
        var outside = Directory.CreateTempSubdirectory("cn-frontmatter-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "linked.md"), "");
            if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(_root, "c"), outside);

            var loaded = new List<string>();
            var warnings = new List<(string, string)>();
            DefinitionFiles.Walk(_root, "not a folder", p => p.EndsWith(".md", StringComparison.Ordinal), p =>
            {
                if (Path.GetFileName(p) == "fail.md") throw new FormatException("broken");
                loaded.Add(Path.GetRelativePath(_root, p));
            }, (p, reason) => warnings.Add((Path.GetRelativePath(_root, p), reason)));

            Assert.Equal([Path.Combine("a", "nested", "y.md"), Path.Combine("b", "x.md")], loaded);
            Assert.Equal([(Path.Combine("a", "fail.md"), "broken")], warnings);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void Walk_MissingRootIsSilent_AndAFileRootIsReported()
    {
        var warnings = new List<(string, string)>();
        DefinitionFiles.Walk(Path.Combine(_root, "missing"), "not a folder", _ => true, _ => { }, (p, r) => warnings.Add((p, r)));
        Assert.Empty(warnings);

        var file = Path.Combine(_root, "file");
        File.WriteAllText(file, "");
        DefinitionFiles.Walk(file, "not a folder", _ => true, _ => { }, (p, r) => warnings.Add((p, r)));
        Assert.Equal([(file, "not a folder")], warnings);
    }
}
