using System.Text;
using System.Text.Json;
using CodeNinja.Prompts;
using Xunit;

namespace CodeNinja.Tests.Prompts;

/// <summary>
/// <see cref="PromptLibrary"/> over temporary folders only: seeding and upgrades, the manifest, atomic writes through
/// symbolic links, precedence, the name rule, the <c>list</c> states and <c>reset</c> (FR23, FR24); paths that may not
/// be inspected (DW-171); and the writers' lock, create-only publication, the edit kept by an upgrade and the
/// manifest-failure report (DW-172).
/// </summary>
public sealed class PromptLibraryTests : IDisposable
{
    private static readonly string[] Shipped = ["claude", "deepseek", "default", "glm", "kimi", "openai", "qwen"];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-prompts-").FullName;
    private string UserDir => Path.Combine(_root, "config", "codeninja", "prompts");
    private string ProjectDir => Path.Combine(_root, "project", ".codeninja", "prompts");
    private string ManifestPath => Path.Combine(UserDir, PromptLibrary.ManifestFileName);
    private string LockPath => Path.Combine(UserDir, PromptLibrary.LockFileName);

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

    /// <summary>Whether this process can still look into a folder without execute permission (it runs as root).</summary>
    private static bool SearchPermissionIgnored(string directory)
    {
        try
        {
            File.GetAttributes(Path.Combine(directory, "probe"));
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private const UnixFileMode ReadWriteExecute = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private Dictionary<string, string> ShippedHashes() => Shipped.ToDictionary(n => n, n => PromptLibrary.Hash(ShippedBytes(n)));

    private static void AssertNoTemporaryFile(string directory) =>
        Assert.DoesNotContain(Directory.GetFiles(directory), file => file.EndsWith(".tmp", StringComparison.Ordinal));

    /// <summary>Holds the writers' lock the way another CodeNinja process would.</summary>
    private FileStream HoldLock()
    {
        Directory.CreateDirectory(UserDir);
        return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void ShippedNames_AreTheSevenEmbeddedVariants_InOrdinalOrder()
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
        // No temporary file is left behind; the writers' lock file stays.
        Assert.Equal(
            Shipped.Select(n => n + ".md").Append(PromptLibrary.ManifestFileName).Append(PromptLibrary.LockFileName).Order(StringComparer.Ordinal),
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
    public void Seed_UserFileNamedLikeAPromptShippedLater_IsKept_AndListedAsEdited()
    {
        // A folder seeded by a release that shipped neither claude nor default, where the user added both.
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("claude"), "MY CLAUDE PROMPT\n");
        File.WriteAllText(User("default"), "MY DEFAULT PROMPT\n");
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });

        Assert.Empty(Library().Seed());

        var listing = Library().List();
        foreach (var (name, text) in new[] { ("claude", "MY CLAUDE PROMPT\n"), ("default", "MY DEFAULT PROMPT\n") })
        {
            Assert.Equal(text, File.ReadAllText(User(name)));
            Assert.False(Manifest().ContainsKey(name));
            Assert.Equal(UserCopyState.Edited, listing.Entries.Single(e => e.Name == name).UserCopy);
        }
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
        Assert.EndsWith("; the prompt files were written and are recorded at the next start", warning);
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
    }

    [Fact]
    public void Seed_ReadOnlyFolder_WarnsOnceThatItCannotLock_AndNeverThrows()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(UserDir);
        File.SetUnixFileMode(UserDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (PermissionsIgnoredForWrites(UserDir)) return;
            // The lock file cannot be created, so nothing is written: no unlocked fallback.
            var warning = Assert.Single(Library().Seed());
            Assert.StartsWith($"warning: cannot lock prompt folder '{UserDir}': ", warning);
            Assert.DoesNotContain("another CodeNinja process", warning);
            Assert.Empty(Directory.GetFileSystemEntries(UserDir));
            Assert.Equal(PromptSource.BuiltIn, Library().Resolve("glm").Source);

            var ex = Assert.Throws<PromptException>(() => Library().Reset("glm"));
            Assert.StartsWith($"cannot lock prompt folder '{UserDir}': ", ex.Message);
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

        // Names are trimmed and lowercased; null or blank means default.
        Assert.Equal(Project("glm"), library.Resolve("  GLM ").Path);
        var unnamed = library.Resolve(null);
        Assert.Equal((PromptSource.BuiltIn, PromptVariants.GetVariant("default")), (unnamed.Source, unnamed.Text));
        File.WriteAllText(Project("default"), "PROJECT DEFAULT\n");
        Assert.Equal(Project("default"), library.Resolve(null).Path);
        Assert.Equal(Project("default"), library.Resolve(" ").Path);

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
            "(shipped: claude, deepseek, default, glm, kimi, openai, qwen)", Assert.Throws<UnknownPromptException>(() => Library().Resolve("nosuch")).Message);
        Assert.Equal($"Unknown prompt variant 'nosuch': no nosuch.md in {UserDir}, and no shipped prompt of that name " +
            "(shipped: claude, deepseek, default, glm, kimi, openai, qwen)", Assert.Throws<UnknownPromptException>(() => new PromptLibrary(UserDir, null).Resolve(" NoSuch")).Message);
        var builtIn = Assert.Throws<UnknownPromptException>(() => PromptVariants.GetVariant("nosuch"));
        Assert.Equal("Unknown prompt variant 'nosuch': no shipped prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)", builtIn.Message);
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
                new PromptListEntry("claude", PromptSource.User, UserCopyState.Unedited),
                new PromptListEntry("deepseek", PromptSource.BuiltIn, UserCopyState.Missing),
                new PromptListEntry("default", PromptSource.User, UserCopyState.Unedited),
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

    // ---- DW-171: a path that may not be inspected is an error, not a missing file ----

    [Fact]
    public void ProjectFolderWithoutExecutePermission_IsAnAccessError_NotAFallThroughToALowerTier()
    {
        if (OperatingSystem.IsWindows()) return;
        Library().Seed();
        Directory.CreateDirectory(ProjectDir);
        File.WriteAllText(Project("glm"), "PROJECT GLM");
        File.WriteAllText(Project("team"), "TEAM");
        File.SetUnixFileMode(ProjectDir, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            if (SearchPermissionIgnored(ProjectDir)) return;
            var library = Library();

            var ex = Assert.Throws<PromptException>(() => library.Resolve("glm"));
            Assert.IsNotType<UnknownPromptException>(ex);
            Assert.StartsWith($"cannot read prompt '{Project("glm")}': ", ex.Message);
            // A name the folder may not have is not known to be missing either.
            Assert.StartsWith($"cannot read prompt '{Project("kimi")}': ",
                Assert.Throws<PromptException>(() => library.Resolve("kimi")).Message);
            Assert.StartsWith($"cannot read prompt '{Project("nosuch")}': ",
                Assert.Throws<PromptException>(() => library.Resolve("nosuch")).Message);

            Assert.StartsWith($"cannot read prompt '{Project("glm")}': ",
                Assert.Throws<PromptException>(() => library.HasProjectCopy("glm")).Message);
            Assert.StartsWith($"cannot read prompt '{Project("glm")}': ",
                Assert.Throws<PromptException>(() => library.EnsureProjectCopy("glm")).Message);

            // Seeding does not look at the project folder; list reports each path once and still lists the prompts.
            Assert.Empty(library.Seed());
            var listing = library.List();
            Assert.Equal(Shipped, listing.Entries.Select(e => e.Name));
            Assert.All(listing.Entries, e => Assert.Equal((PromptSource.User, UserCopyState.Unedited), (e.Source, e.UserCopy)));
            Assert.Equal(
                Shipped.Append("team").Select(n => $"warning: cannot read prompt '{Project(n)}': ").Order(StringComparer.Ordinal),
                listing.Warnings.Select(w => w[..(w.IndexOf("': ", StringComparison.Ordinal) + 3)]).Order(StringComparer.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(ProjectDir, ReadWriteExecute);
        }
    }

    [Fact]
    public void UserFolderWithoutExecutePermission_SeedNeverThrows_AndResolveRaisesTheAccessError()
    {
        if (OperatingSystem.IsWindows()) return;
        Library().Seed();
        File.Delete(LockPath);
        File.SetUnixFileMode(UserDir, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            if (SearchPermissionIgnored(UserDir)) return;
            var library = Library();

            // The copies cannot be compared, so they count as edited: nothing to write, no lock, no warning.
            Assert.Empty(library.Seed());

            var ex = Assert.Throws<PromptException>(() => library.Resolve("glm"));
            Assert.IsNotType<UnknownPromptException>(ex);
            Assert.StartsWith($"cannot read prompt '{User("glm")}': ", ex.Message);
            Assert.StartsWith($"cannot read prompt '{User("glm")}': ",
                Assert.Throws<PromptException>(() => library.EnsureUserCopy("glm")).Message);

            var listing = library.List();
            Assert.Equal(Shipped, listing.Entries.Select(e => e.Name));
            Assert.Equal(Shipped.Length, listing.Warnings.Count);
            Assert.Equal(Shipped.Length, listing.Warnings.Distinct().Count());
            Assert.All(listing.Warnings, w => Assert.StartsWith("warning: cannot read prompt '", w));
        }
        finally
        {
            File.SetUnixFileMode(UserDir, ReadWriteExecute);
        }
        Assert.False(File.Exists(LockPath));
    }

    [Fact]
    public void LinkIntoAFolderWithoutExecutePermission_IsAnAccessError_NamingTheLink()
    {
        if (OperatingSystem.IsWindows()) return;
        Library().Seed();
        string vault = Path.Combine(_root, "vault");
        Directory.CreateDirectory(vault);
        File.WriteAllText(Path.Combine(vault, "glm.md"), "VAULT GLM");
        Directory.CreateDirectory(ProjectDir);
        File.CreateSymbolicLink(Project("glm"), Path.Combine(vault, "glm.md"));
        Assert.Equal("VAULT GLM", Library().Resolve("glm").Text);
        File.SetUnixFileMode(vault, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            if (SearchPermissionIgnored(vault)) return;

            var ex = Assert.Throws<PromptException>(() => Library().Resolve("glm"));
            Assert.IsNotType<UnknownPromptException>(ex);
            Assert.StartsWith($"cannot read prompt '{Project("glm")}': ", ex.Message);
            Assert.Throws<PromptException>(() => Library().HasProjectCopy("glm"));
            Assert.Equal(PromptSource.User, Library().Resolve("kimi").Source);
        }
        finally
        {
            File.SetUnixFileMode(vault, ReadWriteExecute);
        }
    }

    [Fact]
    public void MissingStaysMissing_ADanglingOrLoopingLink_AFolder_AndAPathThroughAFile_FallToTheLowerTier()
    {
        Library().Seed();
        Directory.CreateDirectory(ProjectDir);
        File.CreateSymbolicLink(Project("glm"), Path.Combine(_root, "nowhere.md"));
        File.CreateSymbolicLink(Project("kimi"), Project("kimi"));
        Directory.CreateDirectory(Project("qwen"));
        var library = Library();

        foreach (string name in new[] { "glm", "kimi", "qwen", "deepseek" })
        {
            Assert.Equal(PromptSource.User, library.Resolve(name).Source);
            Assert.False(library.HasProjectCopy(name));
        }
        Assert.Empty(library.List().Warnings);

        // The project folder is a regular file: every project path runs through it.
        string blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "not a folder");
        var through = new PromptLibrary(UserDir, blocked);
        Assert.Equal(PromptSource.User, through.Resolve("glm").Source);
        Assert.False(through.HasProjectCopy("glm"));
        Assert.Throws<UnknownPromptException>(() => through.Resolve("nosuch"));
        Assert.Empty(through.List().Warnings);
    }

    // ---- DW-172: the writers' lock, create-only publication, the kept edit and the manifest-failure report ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Seed_CopyThatAppearsBeforePublication_IsKept_AndRecordedOnlyWhenItEqualsTheShippedText(bool equalsShipped)
    {
        byte[] appeared = equalsShipped ? ShippedBytes("glm") : "APPEARED MEANWHILE\n"u8.ToArray();
        var library = new PromptLibrary(UserDir, ProjectDir)
        {
            // Another writer creates the copy after it was read as missing.
            BeforePublish = path =>
            {
                if (path == User("glm")) File.WriteAllBytes(path, appeared);
            }
        };

        Assert.Empty(library.Seed());

        Assert.Equal(appeared, File.ReadAllBytes(User("glm")));
        Assert.Equal(equalsShipped, Manifest().ContainsKey("glm"));
        Assert.Equal(ShippedBytes("kimi"), File.ReadAllBytes(User("kimi")));
        Assert.Equal(PromptLibrary.Hash(ShippedBytes("kimi")), Manifest()["kimi"]);
        AssertNoTemporaryFile(UserDir);
        Assert.Equal(equalsShipped ? UserCopyState.Unedited : UserCopyState.Edited,
            Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnsureUserCopy_CopyThatAppearsBeforePublication_IsKept_AndRecordedOnlyWhenItEqualsTheShippedText(bool equalsShipped)
    {
        byte[] appeared = equalsShipped ? ShippedBytes("glm") : "APPEARED MEANWHILE\n"u8.ToArray();
        var library = new PromptLibrary(UserDir, ProjectDir)
        {
            BeforePublish = path =>
            {
                if (path == User("glm") || path == User("gpt")) File.WriteAllBytes(path, appeared);
            }
        };

        Assert.Equal(User("glm"), library.EnsureUserCopy("glm"));
        Assert.Equal(appeared, File.ReadAllBytes(User("glm")));
        Assert.Equal(equalsShipped, File.Exists(ManifestPath) && Manifest().ContainsKey("glm"));

        // A name that is not shipped starts empty, unless a file appeared.
        Assert.Equal(User("gpt"), library.EnsureUserCopy("gpt"));
        Assert.Equal(appeared, File.ReadAllBytes(User("gpt")));
        AssertNoTemporaryFile(UserDir);
    }

    [Fact]
    public void EnsureProjectCopy_CopyThatAppearsBeforePublication_IsKeptByteForByte_WithoutALock()
    {
        byte[] appeared = [.. Encoding.UTF8.Preamble, .. "A TEAMMATE'S COPY"u8];
        var library = new PromptLibrary(UserDir, ProjectDir)
        {
            BeforePublish = path =>
            {
                if (path == Project("glm")) File.WriteAllBytes(path, appeared);
            }
        };

        Assert.Equal(Project("glm"), library.EnsureProjectCopy("glm"));

        Assert.Equal(appeared, File.ReadAllBytes(Project("glm")));
        Assert.Equal(["glm.md"], Directory.GetFileSystemEntries(ProjectDir).Select(Path.GetFileName));
        Assert.False(Directory.Exists(UserDir));
    }

    [Fact]
    public void Seed_CopyEditedBeforeAnUpgradeReplacesIt_IsKept_AndTheManifestKeepsTheOldHash()
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "OLD SHIPPED TEXT\n");
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });
        var library = new PromptLibrary(UserDir, ProjectDir)
        {
            // The edit lands after the copy was read as unedited.
            BeforePublish = path =>
            {
                if (path == User("glm")) File.WriteAllText(path, "AN EDIT THAT LANDED MEANWHILE\n");
            }
        };

        Assert.Empty(library.Seed());

        Assert.Equal("AN EDIT THAT LANDED MEANWHILE\n", File.ReadAllText(User("glm")));
        Assert.Equal(Hash("OLD SHIPPED TEXT\n"), Manifest()["glm"]);
        Assert.Equal(UserCopyState.EditedDefaultChanged, Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
        Assert.Equal(ShippedBytes("kimi"), File.ReadAllBytes(User("kimi")));
        AssertNoTemporaryFile(UserDir);
    }

    [Fact]
    public void LockHeldPastTheTimeout_SeedWarnsOnce_ResetAndEnsureUserCopyRaise_AndNothingIsWritten()
    {
        var library = new PromptLibrary(UserDir, ProjectDir) { LockTimeout = TimeSpan.FromMilliseconds(100) };
        Assert.Equal(LockPath, library.LockPath);
        Assert.Null(PromptLibrary.BuiltIn.LockPath);
        Assert.Equal(TimeSpan.FromSeconds(5), Library().LockTimeout);
        string busy = $"cannot lock prompt folder '{UserDir}': another CodeNinja process holds '{LockPath}'";

        using (HoldLock())
        {
            Assert.Equal("warning: " + busy, Assert.Single(library.Seed()));
            Assert.Equal(busy, Assert.Throws<PromptException>(() => library.Reset("glm")).Message);
            Assert.Equal(busy, Assert.Throws<PromptException>(() => library.EnsureUserCopy("glm")).Message);
            Assert.Equal(busy, Assert.Throws<PromptException>(() => library.EnsureUserCopy("gpt")).Message);

            Assert.Equal([PromptLibrary.LockFileName], Directory.GetFileSystemEntries(UserDir).Select(Path.GetFileName));
            Assert.Equal(PromptSource.BuiltIn, library.Resolve("glm").Source);
        }

        // Once the lock is free, the same library writes.
        Assert.Empty(library.Seed());
        Assert.Equal(ShippedHashes(), Manifest());
    }

    [Fact]
    public async Task LockReleasedWithinTheTimeout_SeedWaits_ThenWrites()
    {
        var held = HoldLock();
        bool released = false;
        var release = Task.Run(async () =>
        {
            await Task.Delay(300);
            Volatile.Write(ref released, true);
            held.Dispose();
        });

        Assert.Empty(Library().Seed());

        Assert.True(Volatile.Read(ref released), "Seed wrote while the lock was held");
        await release;
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
        Assert.Equal(ShippedHashes(), Manifest());
    }

    [Fact]
    public void Seed_UpToDateFolder_TakesNoLock_CreatesNoLockFile_AndDoesNotWait()
    {
        Assert.Empty(Library().Seed());
        File.Delete(LockPath);

        Assert.Empty(Library().Seed());
        Assert.False(File.Exists(LockPath));

        // A held lock is not waited for.
        using (HoldLock())
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Assert.Empty(new PromptLibrary(UserDir, ProjectDir) { LockTimeout = TimeSpan.FromSeconds(60) }.Seed());
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), $"Seed waited {started.Elapsed}");
        }

        if (OperatingSystem.IsWindows()) return;
        File.Delete(LockPath);
        File.SetUnixFileMode(UserDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // A read-only folder that needs nothing is no warning either.
            Assert.Empty(Library().Seed());
            Assert.False(File.Exists(LockPath));
        }
        finally
        {
            File.SetUnixFileMode(UserDir, ReadWriteExecute);
        }
    }

    [Fact]
    public async Task ConcurrentSeedAndResetWriters_LeaveCompleteCopies_EveryHash_AndNoTemporaryFile()
    {
        using var start = new ManualResetEventSlim();
        var writers = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            start.Wait();
            var library = Library();
            if (i % 2 == 0) return library.Seed();
            library.Reset(Shipped[i % Shipped.Length]);
            return [];
        })).ToList();
        start.Set();

        foreach (var warnings in await Task.WhenAll(writers))
        {
            Assert.Empty(warnings);
        }
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
        Assert.Equal(ShippedHashes(), Manifest());
        AssertNoTemporaryFile(UserDir);
    }

    [Fact]
    public async Task WriterThatStartsBetweenAnotherWritersManifestReadAndWrite_WaitsForTheLock_SoNoHashIsLost()
    {
        Task<IReadOnlyList<string>>? seeding = null;
        bool finishedInside = false;
        var resetting = new PromptLibrary(UserDir, ProjectDir)
        {
            BeforePublish = path =>
            {
                if (path != ManifestPath || seeding is not null) return;
                // reset has read the manifest and is about to replace it. A start that wrote its own manifest now would
                // lose its four hashes to that replacement, so it has to wait for the lock.
                seeding = Task.Run(() => Library().Seed());
                finishedInside = seeding.Wait(TimeSpan.FromMilliseconds(500));
            }
        };

        resetting.Reset("glm");

        Assert.NotNull(seeding);
        Assert.Empty(await seeding);
        Assert.False(finishedInside, "Seed wrote while Reset held the lock");
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
        Assert.Equal(ShippedHashes(), Manifest());
        AssertNoTemporaryFile(UserDir);
    }

    [Fact]
    public void Seed_ManifestWriteFailsAfterThePromptWrites_WarnsWhatWasWritten_AndTheNextSeedRecordsIt()
    {
        var failing = new PromptLibrary(UserDir, ProjectDir)
        {
            BeforePublish = path =>
            {
                if (path == ManifestPath) throw new IOException("No space left on device");
            }
        };

        Assert.Equal(
            $"warning: cannot write prompt manifest '{ManifestPath}': No space left on device; " +
            "the prompt files were written and are recorded at the next start",
            Assert.Single(failing.Seed()));
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
        Assert.False(File.Exists(ManifestPath));
        AssertNoTemporaryFile(UserDir);

        Assert.Empty(Library().Seed());

        Assert.Equal(ShippedHashes(), Manifest());
        Assert.All(Library().List().Entries, e => Assert.Equal(UserCopyState.Unedited, e.UserCopy));
    }

    [Fact]
    public void ResetAndEnsureUserCopy_ManifestWriteFails_RaiseSayingTheCopyWasWritten_AndTheNextSeedRecordsIt()
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("glm"), "OLD SHIPPED TEXT\n");
        WriteManifest(new Dictionary<string, string> { ["glm"] = Hash("OLD SHIPPED TEXT\n") });
        string manifestBefore = File.ReadAllText(ManifestPath);
        var failing = new PromptLibrary(UserDir, ProjectDir)
        {
            BeforePublish = path =>
            {
                if (path == ManifestPath) throw new IOException("No space left on device");
            }
        };

        var reset = Assert.Throws<PromptException>(() => failing.Reset("glm"));
        Assert.Equal($"cannot write prompt manifest '{ManifestPath}': No space left on device; " +
            $"'{User("glm")}' was written and is recorded at the next start", reset.Message);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(User("glm")));

        var ensure = Assert.Throws<PromptException>(() => failing.EnsureUserCopy("kimi"));
        Assert.Equal($"cannot write prompt manifest '{ManifestPath}': No space left on device; " +
            $"'{User("kimi")}' was written and is recorded at the next start", ensure.Message);
        Assert.Equal(ShippedBytes("kimi"), File.ReadAllBytes(User("kimi")));
        Assert.Equal(manifestBefore, File.ReadAllText(ManifestPath));
        AssertNoTemporaryFile(UserDir);

        Assert.Empty(Library().Seed());

        Assert.Equal(ShippedHashes(), Manifest());
        Assert.All(Library().List().Entries, e => Assert.Equal(UserCopyState.Unedited, e.UserCopy));
    }
}
