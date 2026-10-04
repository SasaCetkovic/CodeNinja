using System.Text;
using System.Text.Json;
using CodeNinja.Prompts;
using Xunit;

namespace CodeNinja.Tests.Prompts;

/// <summary>
/// <see cref="PromptLibrary"/> over temporary folders only: seeding and upgrades, the manifest, atomic writes through
/// symbolic links, precedence, the name rule, the <c>list</c> states and <c>reset</c> (FR23, FR24).
/// </summary>
public sealed class PromptLibraryTests : IDisposable
{
    private static readonly string[] Shipped = ["deepseek", "glm", "kimi", "openai", "qwen"];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-prompts-").FullName;
    private string UserDir => Path.Combine(_root, "config", "codeninja", "prompts");
    private string ProjectDir => Path.Combine(_root, "project", ".codeninja", "prompts");
    private string ManifestPath => Path.Combine(UserDir, PromptLibrary.ManifestFileName);

    // Tests that remove folder permissions put them back themselves; a file without permissions can still be deleted.
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private PromptLibrary Library() => new(UserDir, ProjectDir);

    private static byte[] ShippedBytes(string name) => new UTF8Encoding(false).GetBytes(PromptVariants.GetVariant(name));

    private static string Hash(string text) => PromptLibrary.Hash(Encoding.UTF8.GetBytes(text));

    private Dictionary<string, string> Manifest() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(ManifestPath))!;

    private void WriteManifest(object entries)
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(entries));
    }

    private string User(string name) => Path.Combine(UserDir, name + ".md");

    private string Project(string name) => Path.Combine(ProjectDir, name + ".md");

    /// <summary>Whether this process can still read a file after its permissions were removed (it runs as root).</summary>
    private static bool PermissionsIgnored(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.EnumerateFileSystemEntries(path).ToList();
            else File.ReadAllBytes(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void ShippedNames_AreTheFiveEmbeddedVariants_InOrdinalOrder()
    {
        Assert.Equal(Shipped, PromptVariants.ShippedNames);
        Assert.All(Shipped, name => Assert.True(PromptVariants.IsShipped(name)));
        Assert.True(PromptVariants.IsShipped(" GLM "));
        Assert.True(PromptVariants.IsShipped(null));
        Assert.False(PromptVariants.IsShipped("gpt"));
    }

    [Theory]
    [InlineData("glm", true)]
    [InlineData("gpt-5.1", true)]
    [InlineData("a_b", true)]
    [InlineData("9", true)]
    [InlineData("x..y", false)]
    [InlineData("../x", false)]
    [InlineData("a/b", false)]
    [InlineData(".hidden", false)]
    [InlineData("-x", false)]
    [InlineData("_x", false)]
    [InlineData("GLM", false)]
    [InlineData("", false)]
    [InlineData("glm\n", false)]
    [InlineData("a b", false)]
    public void IsValidName_FollowsTheNameRule(string name, bool valid) => Assert.Equal(valid, PromptVariants.IsValidName(name));

    [Fact]
    public void Seed_FirstStart_WritesEveryShippedPromptWithItsBytes_AndRecordsTheirHashes()
    {
        Assert.Empty(Library().Seed());

        foreach (string name in Shipped)
        {
            Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name)));
        }
        Assert.False(File.ReadAllBytes(User("glm")).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(Shipped.ToDictionary(n => n, n => PromptLibrary.Hash(ShippedBytes(n))), Manifest());
        Assert.Matches("^[0-9a-f]{64}$", Manifest()["glm"]);
        // No temporary file is left behind.
        Assert.Equal(Shipped.Select(n => n + ".md").Append(PromptLibrary.ManifestFileName).Order(StringComparer.Ordinal),
            Directory.GetFiles(UserDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // An up-to-date folder is not rewritten.
        DateTime written = File.GetLastWriteTimeUtc(ManifestPath);
        File.SetLastWriteTimeUtc(ManifestPath, written.AddHours(-1));
        Assert.Empty(Library().Seed());
        Assert.Equal(written.AddHours(-1), File.GetLastWriteTimeUtc(ManifestPath));

        var resolved = Library().Resolve("glm");
        Assert.Equal(PromptSource.User, resolved.Source);
        Assert.Equal(User("glm"), resolved.Path);
        Assert.Equal(PromptVariants.GetVariant("glm"), resolved.Text);
    }

    [Fact]
    public void Seed_FolderIsARegularFile_WarnsOnce_AndTheBuiltInTextIsUsed()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserDir)!);
        File.WriteAllText(UserDir, "not a folder");

        var warning = Assert.Single(Library().Seed());
        Assert.StartsWith($"warning: cannot write prompt folder '{UserDir}': ", warning);
        Assert.EndsWith("; using the built-in prompts", warning);

        var resolved = Library().Resolve("glm");
        Assert.Equal(PromptSource.BuiltIn, resolved.Source);
        Assert.Null(resolved.Path);
        Assert.Equal(PromptVariants.GetVariant("glm"), resolved.Text);
        Assert.Equal("not a folder", File.ReadAllText(UserDir));
    }

    [Fact]
    public void Seed_EditedCopy_IsKept()
    {
        Library().Seed();
        File.WriteAllText(User("glm"), "MY OWN GLM PROMPT\n");

        Assert.Empty(Library().Seed());

        Assert.Equal("MY OWN GLM PROMPT\n", File.ReadAllText(User("glm")));
        Assert.Equal(PromptLibrary.Hash(ShippedBytes("glm")), Manifest()["glm"]);
        Assert.Equal(UserCopyState.Edited, Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
        Assert.Equal("MY OWN GLM PROMPT", Library().Resolve("glm").Text.Trim());
    }

    [Fact]
    public void Seed_UneditedCopyFromAnOlderRelease_IsReplacedWithTheShippedText_AndRecorded()
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "OLD SHIPPED TEXT\n");
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });

        Assert.Empty(Library().Seed());

        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(User("glm")));
        Assert.Equal(PromptLibrary.Hash(ShippedBytes("glm")), Manifest()["glm"]);
        Assert.Equal(UserCopyState.Unedited, Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
    }

    [Fact]
    public void Seed_EditedCopyFromAnOlderRelease_IsKept_AndListedAsDefaultChanged()
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "MY EDIT OF THE OLD TEXT\n");
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });

        Assert.Empty(Library().Seed());

        Assert.Equal("MY EDIT OF THE OLD TEXT\n", File.ReadAllText(User("glm")));
        Assert.Equal(Hash("OLD SHIPPED TEXT\n"), Manifest()["glm"]);
        Assert.Equal(UserCopyState.EditedDefaultChanged, Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("{\"glm\": 5}")]
    [InlineData("null")]
    public void Seed_CorruptManifest_ReadsAsEmpty_SoADifferentCopyCountsAsEdited(string manifest)
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "OLD SHIPPED TEXT\n");
        File.WriteAllBytes(User("kimi"), ShippedBytes("kimi"));
        File.WriteAllText(ManifestPath, manifest);

        Assert.Empty(Library().Seed());

        Assert.Equal("OLD SHIPPED TEXT\n", File.ReadAllText(User("glm")));
        var recorded = Manifest();
        Assert.False(recorded.ContainsKey("glm"));
        Assert.Equal(PromptLibrary.Hash(ShippedBytes("kimi")), recorded["kimi"]);
        Assert.Equal(ShippedBytes("qwen"), File.ReadAllBytes(User("qwen")));
        Assert.Equal(UserCopyState.Edited, Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
    }

    [Fact]
    public void Seed_SymlinkedCopy_IsWrittenThrough_AndTheLinkSurvives()
    {
        string dotfiles = Path.Combine(_root, "dotfiles");
        Directory.CreateDirectory(dotfiles);
        Directory.CreateDirectory(UserDir);
        string target = Path.Combine(dotfiles, "glm.md");
        File.WriteAllText(target, "OLD SHIPPED TEXT\n");
        File.CreateSymbolicLink(User("glm"), target);
        // A dangling link is a missing copy: it is created where the link points.
        string danglingTarget = Path.Combine(dotfiles, "qwen.md");
        File.CreateSymbolicLink(User("qwen"), danglingTarget);
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });

        Assert.Empty(Library().Seed());

        Assert.Equal(target, new FileInfo(User("glm")).LinkTarget);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(target));
        Assert.Equal(danglingTarget, new FileInfo(User("qwen")).LinkTarget);
        Assert.Equal(ShippedBytes("qwen"), File.ReadAllBytes(danglingTarget));
        Assert.Equal(["glm.md", "qwen.md"], Directory.GetFiles(dotfiles).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // reset writes through the link as well.
        File.WriteAllText(target, "EDITED THROUGH THE LINK\n");
        Library().Reset("glm");
        Assert.Equal(target, new FileInfo(User("glm")).LinkTarget);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(target));
    }

    [Fact]
    public void AtomicWrites_KeepTheTargetsUnixMode()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "OLD SHIPPED TEXT\n");
        File.SetUnixFileMode(User("glm"), mode);
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });

        Assert.Empty(Library().Seed());
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(User("glm")));
        Assert.Equal(mode, File.GetUnixFileMode(User("glm")));

        File.WriteAllText(User("glm"), "EDITED");
        Library().Reset("glm");
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(User("glm")));
        Assert.Equal(mode, File.GetUnixFileMode(User("glm")));
    }

    [Fact]
    public void Seed_NeverTouchesUserFilesWithNamesThatAreNotShipped()
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("gpt"), "GPT PROMPT\n");
        WriteManifest(new Dictionary<string, string> { ["gpt"] = Hash("SOMETHING ELSE") });

        Library().Seed();

        Assert.Equal("GPT PROMPT\n", File.ReadAllText(User("gpt")));
        Assert.Equal(Hash("SOMETHING ELSE"), Manifest()["gpt"]);
    }

    [Fact]
    public void Seed_APromptThatCannotBeWritten_WarnsNamingIt_AndSeedsTheRest()
    {
        Directory.CreateDirectory(User("glm"));

        var warning = Assert.Single(Library().Seed());

        Assert.StartsWith($"warning: cannot write prompt '{User("glm")}': ", warning);
        Assert.Equal(ShippedBytes("kimi"), File.ReadAllBytes(User("kimi")));
        Assert.False(Manifest().ContainsKey("glm"));
        Assert.Equal(PromptSource.BuiltIn, Library().Resolve("glm").Source);
    }

    [Fact]
    public void Seed_AManifestThatCannotBeWritten_WarnsNamingIt_AfterThePromptsAreWritten()
    {
        Directory.CreateDirectory(ManifestPath);

        var warning = Assert.Single(Library().Seed());

        Assert.StartsWith($"warning: cannot write prompt manifest '{ManifestPath}': ", warning);
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
    }

    [Fact]
    public void Seed_ReadOnlyFolder_WarnsPerPrompt_AndNeverThrows()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(UserDir);
        File.SetUnixFileMode(UserDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (PermissionsIgnoredForWrites(UserDir)) return;
            var warnings = Library().Seed();
            Assert.Equal(Shipped.Length, warnings.Count);
            Assert.All(warnings, w => Assert.StartsWith("warning: cannot write prompt '", w));
            Assert.Equal(PromptSource.BuiltIn, Library().Resolve("glm").Source);
        }
        finally
        {
            File.SetUnixFileMode(UserDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static bool PermissionsIgnoredForWrites(string directory)
    {
        string probe = Path.Combine(directory, ".probe");
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void Resolve_ProjectWinsOverUser_WhichWinsOverShipped()
    {
        var library = Library();
        Assert.Equal(PromptSource.BuiltIn, library.Resolve("glm").Source);

        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "USER GLM\n");
        var user = library.Resolve("glm");
        Assert.Equal((PromptSource.User, User("glm"), "USER GLM\n"), (user.Source, user.Path, user.Text));

        Directory.CreateDirectory(ProjectDir);
        File.WriteAllText(Project("glm"), "PROJECT GLM\n");
        var project = library.Resolve("glm");
        Assert.Equal((PromptSource.Project, Project("glm"), "PROJECT GLM\n"), (project.Source, project.Path, project.Text));

        // Names are trimmed and lowercased; null or blank means glm.
        Assert.Equal(Project("glm"), library.Resolve("  GLM ").Path);
        Assert.Equal(Project("glm"), library.Resolve(null).Path);
        Assert.Equal(Project("glm"), library.Resolve(" ").Path);

        // A new variant from the user folder; the built-in library knows no folder.
        File.WriteAllText(User("gpt"), "GPT PROMPT");
        Assert.Equal("GPT PROMPT", library.Resolve("gpt").Text);
        Assert.Equal(PromptVariants.GetVariant("glm"), PromptLibrary.BuiltIn.Resolve("glm").Text);
        Assert.Throws<UnknownPromptException>(() => PromptLibrary.BuiltIn.Resolve("gpt"));
    }

    [Fact]
    public void Resolve_ReadsFilesFreshOnEveryCall_AndKeepsTheBytes()
    {
        Directory.CreateDirectory(UserDir);
        byte[] withBom = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("FIRST")];
        File.WriteAllBytes(User("glm"), withBom);
        var library = Library();

        var first = library.Resolve("glm");
        Assert.Equal("FIRST", first.Text);
        Assert.Equal(withBom, first.Bytes);

        File.WriteAllText(User("glm"), "SECOND");
        Assert.Equal("SECOND", library.Resolve("glm").Text);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("sub/x")]
    [InlineData("x..y")]
    [InlineData(".x")]
    public void Resolve_InvalidName_IsUnknown_AndReadsNoFile(string name)
    {
        // Files the invalid names would reach if they were used as paths.
        Directory.CreateDirectory(Path.Combine(UserDir, "sub"));
        File.WriteAllText(Path.Combine(UserDir, "..", "x.md"), "OUTSIDE");
        File.WriteAllText(Path.Combine(UserDir, "sub", "x.md"), "NESTED");
        File.WriteAllText(Path.Combine(UserDir, "x..y.md"), "DOTS");
        File.WriteAllText(Path.Combine(UserDir, ".x.md"), "HIDDEN");

        var ex = Assert.Throws<UnknownPromptException>(() => Library().Resolve(name));
        Assert.StartsWith($"Unknown prompt variant '{name}': ", ex.Message);
        Assert.Throws<ArgumentException>(() => Library().UserPath(name));
        Assert.Throws<ArgumentException>(() => Library().EnsureUserCopy(name));
    }

    [Fact]
    public void UnknownName_MessageListsOnlyTheKnownFolders()
    {
        Assert.Equal($"Unknown prompt variant 'nosuch': no nosuch.md in {ProjectDir} or {UserDir}, and no shipped prompt of that name " +
            "(shipped: deepseek, glm, kimi, openai, qwen)", Assert.Throws<UnknownPromptException>(() => Library().Resolve("nosuch")).Message);
        Assert.Equal($"Unknown prompt variant 'nosuch': no nosuch.md in {UserDir}, and no shipped prompt of that name " +
            "(shipped: deepseek, glm, kimi, openai, qwen)", Assert.Throws<UnknownPromptException>(() => new PromptLibrary(UserDir, null).Resolve(" NoSuch")).Message);
        var builtIn = Assert.Throws<UnknownPromptException>(() => PromptVariants.GetVariant("nosuch"));
        Assert.Equal("Unknown prompt variant 'nosuch': no shipped prompt of that name (shipped: deepseek, glm, kimi, openai, qwen)", builtIn.Message);
        Assert.Equal("nosuch", builtIn.Name);
        Assert.IsAssignableFrom<PromptException>(builtIn);
    }

    [Fact]
    public void Resolve_FileThatCannotBeRead_RaisesPromptExceptionNamingThePath()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "LOCKED");
        File.SetUnixFileMode(User("glm"), UnixFileMode.None);
        if (PermissionsIgnored(User("glm"))) return;

        var ex = Assert.Throws<PromptException>(() => Library().Resolve("glm"));
        Assert.IsNotType<UnknownPromptException>(ex);
        Assert.StartsWith($"cannot read prompt '{User("glm")}': ", ex.Message);

        // Seeding cannot compare it, so it counts as edited and is not touched; list warns and shows it as edited.
        Assert.Empty(Library().Seed());
        var listing = Library().List();
        Assert.Equal(UserCopyState.Edited, listing.Entries.Single(e => e.Name == "glm").UserCopy);
        Assert.Contains(listing.Warnings, w => w.StartsWith($"warning: cannot read prompt '{User("glm")}'", StringComparison.Ordinal));
    }

    [Fact]
    public void List_ShowsEveryPromptWithItsSourceAndUserCopyState_InOrdinalOrder()
    {
        var library = Library();
        library.Seed();
        File.Delete(User("deepseek"));
        File.WriteAllText(User("kimi"), "EDITED KIMI");
        File.WriteAllText(User("qwen"), "EDITED QWEN");
        var manifest = Manifest();
        manifest["qwen"] = Hash("OLDER QWEN");
        WriteManifest(manifest);
        File.WriteAllText(User("gpt"), "ADDED");
        File.WriteAllText(User("Bad"), "INVALID NAME");
        File.WriteAllText(Path.Combine(UserDir, "x..y.md"), "INVALID NAME");
        File.WriteAllText(Path.Combine(UserDir, "notes.txt"), "NOT A PROMPT");
        Directory.CreateDirectory(ProjectDir);
        File.WriteAllText(Project("glm"), "PROJECT GLM");
        File.WriteAllText(Project("mine"), "PROJECT ONLY");
        File.CreateSymbolicLink(Project("dangling"), Path.Combine(_root, "nowhere.md"));

        var listing = library.List();

        Assert.Empty(listing.Warnings);
        Assert.Equal(
            [
                new PromptListEntry("deepseek", PromptSource.BuiltIn, UserCopyState.Missing),
                new PromptListEntry("glm", PromptSource.Project, UserCopyState.Unedited),
                new PromptListEntry("gpt", PromptSource.User, UserCopyState.Added),
                new PromptListEntry("kimi", PromptSource.User, UserCopyState.Edited),
                new PromptListEntry("mine", PromptSource.Project, UserCopyState.Missing),
                new PromptListEntry("openai", PromptSource.User, UserCopyState.Unedited),
                new PromptListEntry("qwen", PromptSource.User, UserCopyState.EditedDefaultChanged),
            ],
            listing.Entries);
    }

    [Fact]
    public void List_UnreadableFolder_IsSkippedWithAWarning()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(ProjectDir);
        File.WriteAllText(Project("mine"), "PROJECT ONLY");
        File.SetUnixFileMode(ProjectDir, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            if (PermissionsIgnored(ProjectDir)) return;
            var listing = Library().List();
            var warning = Assert.Single(listing.Warnings);
            Assert.StartsWith($"warning: cannot read prompt folder '{ProjectDir}': ", warning);
            Assert.Equal(Shipped, listing.Entries.Select(e => e.Name));
        }
        finally
        {
            File.SetUnixFileMode(ProjectDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Reset_RestoresTheShippedText_AndRecordsIt()
    {
        var library = Library();
        library.Seed();
        File.WriteAllText(User("glm"), "EDITED");

        Assert.Equal(User("glm"), library.Reset(" GLM "));

        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(User("glm")));
        Assert.Equal(PromptLibrary.Hash(ShippedBytes("glm")), Manifest()["glm"]);
        Assert.Equal(UserCopyState.Unedited, library.List().Entries.Single(e => e.Name == "glm").UserCopy);
        Assert.Throws<ArgumentException>(() => library.Reset("gpt"));
        Assert.Throws<PromptException>(() => PromptLibrary.BuiltIn.Reset("glm"));
    }

    [Fact]
    public void Reset_FolderCannotBeWritten_RaisesPromptException()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserDir)!);
        File.WriteAllText(UserDir, "not a folder");

        var ex = Assert.Throws<PromptException>(() => Library().Reset("glm"));
        Assert.StartsWith($"cannot write prompt folder '{UserDir}': ", ex.Message);
    }

    [Fact]
    public void EnsureUserCopy_CreatesAMissingCopy_FromTheShippedTextOrEmpty_AndKeepsAnExistingOne()
    {
        var library = Library();

        Assert.Equal(User("glm"), library.EnsureUserCopy("glm"));
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(User("glm")));
        Assert.Equal(PromptLibrary.Hash(ShippedBytes("glm")), Manifest()["glm"]);

        Assert.Equal(User("gpt"), library.EnsureUserCopy("gpt"));
        Assert.Empty(File.ReadAllBytes(User("gpt")));
        Assert.False(Manifest().ContainsKey("gpt"));

        File.WriteAllText(User("glm"), "EDITED");
        library.EnsureUserCopy("glm");
        Assert.Equal("EDITED", File.ReadAllText(User("glm")));
    }

    [Fact]
    public void EnsureProjectCopy_CreatesItAndItsFolder_FromTheEffectiveBytes_OrEmpty()
    {
        var library = Library();
        Directory.CreateDirectory(UserDir);
        byte[] userBytes = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("USER GLM\n")];
        File.WriteAllBytes(User("glm"), userBytes);

        Assert.Equal(Project("glm"), library.EnsureProjectCopy("glm"));
        Assert.Equal(userBytes, File.ReadAllBytes(Project("glm")));

        Assert.Equal(Project("kimi"), library.EnsureProjectCopy("kimi"));
        Assert.Equal(ShippedBytes("kimi"), File.ReadAllBytes(Project("kimi")));

        library.EnsureProjectCopy("brand-new");
        Assert.Empty(File.ReadAllBytes(Project("brand-new")));

        File.WriteAllText(Project("glm"), "PROJECT EDIT");
        library.EnsureProjectCopy("glm");
        Assert.Equal("PROJECT EDIT", File.ReadAllText(Project("glm")));
        Assert.False(File.Exists(ManifestPath));
    }
}
