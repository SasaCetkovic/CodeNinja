using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Exceptions;
using CodeNinja.Prompts;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Prompts;

/// <summary>
/// <see cref="PromptLibrary"/> over temporary folders only: seeding and upgrades with the manifest, writes through
/// symbolic links, precedence and the name rule (FR23, FR24); a folder that may not be inspected (DW-171); and the
/// writers' lock, concurrent writers and a manifest that cannot be written (DW-172).
/// </summary>
public sealed class PromptLibraryTests : IDisposable
{
    private static readonly string[] Shipped = ["claude", "deepseek", "default", "descriptive", "glm", "kimi", "openai", "qwen"];

    private const string ManifestFile = ".written.json";
    private const string LockFile = ".written.json.lock";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-prompts-").FullName;
    private string UserDir => Path.Combine(_root, "config", "codeninja", "prompts");
    private string ProjectDir => Path.Combine(_root, "project", ".codeninja", "prompts");
    private string ManifestPath => Path.Combine(UserDir, ManifestFile);
    private string LockPath => Path.Combine(UserDir, LockFile);

    // Tests that remove folder permissions put them back themselves; a file without permissions can still be deleted.
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private PromptLibrary Library() => new(UserDir, ProjectDir);

    private static byte[] ShippedBytes(string name) => PromptLibrary.BuiltIn.Resolve(name).Bytes;

    /// <summary>The manifest records the lowercase SHA-256 hex of a copy's bytes.</summary>
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));

    private Dictionary<string, string> Manifest() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(ManifestPath), TestJson.Options)!;

    private void WriteManifest(object entries)
    {
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(entries, TestJson.Options));
    }

    private string User(string name) => Path.Combine(UserDir, name + ".md");

    private string Project(string name) => Path.Combine(ProjectDir, name + ".md");

    private const UnixFileMode ReadWriteExecute = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private Dictionary<string, string> ShippedHashes() => Shipped.ToDictionary(n => n, n => Hash(ShippedBytes(n)));

    private static void AssertNoTemporaryFile(string directory) =>
        Assert.DoesNotContain(Directory.GetFiles(directory), file => file.EndsWith(".tmp", StringComparison.Ordinal));

    /// <summary>Holds the writers' lock the way another CodeNinja process would.</summary>
    private FileStream HoldLock()
    {
        Directory.CreateDirectory(UserDir);
        return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void ShippedPrompts_DistinguishExecutionBlocksFromUncertainToolOutcomes()
    {
        foreach (var name in Shipped)
        {
            var prompt = PromptLibrary.BuiltIn.Resolve(name).Text;
            Assert.Contains("before execution", prompt);
            Assert.Contains("Never work around a block", prompt);
            Assert.Contains("post-use hook block", prompt);
            Assert.Contains("Verify what changed before retrying", prompt);
        }
    }

    [Fact]
    public void Seed_FirstStart_WritesEveryShippedPromptWithItsBytes_AndRecordsTheirHashes()
    {
        Assert.Empty(Library().Seed());

        foreach (string name in Shipped)
        {
            Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name)));
        }
        Assert.False(File.ReadAllBytes(User("glm")).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(ShippedHashes(), Manifest());
        // No temporary file is left behind; the writers' lock file stays.
        Assert.Equal(
            Shipped.Select(n => n + ".md").Append(ManifestFile).Append(LockFile).Order(StringComparer.Ordinal),
            Directory.GetFiles(UserDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // An up-to-date folder is not rewritten.
        DateTime written = File.GetLastWriteTimeUtc(ManifestPath);
        File.SetLastWriteTimeUtc(ManifestPath, written.AddHours(-1));
        Assert.Empty(Library().Seed());
        Assert.Equal(written.AddHours(-1), File.GetLastWriteTimeUtc(ManifestPath));

        var resolved = Library().Resolve("glm");
        Assert.Equal(PromptSource.User, resolved.Source);
        Assert.Equal(User("glm"), resolved.Path);
        Assert.Equal(PromptLibrary.BuiltIn.Resolve("glm").Text, resolved.Text);
    }

    /// <summary>
    /// <paramref name="copy"/> and <paramref name="manifest"/> are the glm copy and its manifest entry before the upgrade
    /// (<c>SHIPPED</c>: the shipped text, <c>OLD</c>: an older release's text, <c>CORRUPT</c>: an unreadable manifest, null:
    /// none); <paramref name="recorded"/> is the entry after it.
    /// </summary>
    [Theory]
    [InlineData("MY OWN GLM PROMPT\n", "SHIPPED", false, UserCopyState.Edited, "SHIPPED")]
    [InlineData("OLD SHIPPED TEXT\n", "OLD", true, UserCopyState.Unedited, "SHIPPED")]
    [InlineData("MY EDIT OF THE OLD TEXT\n", "OLD", false, UserCopyState.EditedDefaultChanged, "OLD")]
    [InlineData("A COPY NAMED LIKE A PROMPT SHIPPED LATER\n", null, false, UserCopyState.Edited, null)]
    [InlineData("OLD SHIPPED TEXT\n", "CORRUPT", false, UserCopyState.Edited, null)]
    [InlineData("SHIPPED", null, false, UserCopyState.Unedited, "SHIPPED")]
    public void Seed_Upgrade_ReplacesOnlyAnUneditedCopy_AndRecordsWhatTheCopyIs(string copy, string? manifest, bool replaced,
        UserCopyState state, string? recorded)
    {
        byte[] Bytes(string token) => token == "SHIPPED" ? ShippedBytes("glm") : Encoding.UTF8.GetBytes(token);
        string HashOf(string token) => Hash(token == "OLD" ? Encoding.UTF8.GetBytes("OLD SHIPPED TEXT\n") : Bytes(token));
        Directory.CreateDirectory(UserDir);
        File.WriteAllBytes(User("glm"), Bytes(copy));
        // A file whose name is not shipped is never touched, whatever the manifest says about it.
        File.WriteAllText(User("gpt"), "GPT PROMPT\n");
        if (manifest == "CORRUPT") File.WriteAllText(ManifestPath, "{ not json");
        else if (manifest is not null) WriteManifest(new Dictionary<string, string> { ["glm"] = HashOf(manifest), ["gpt"] = Hash("SOMETHING ELSE") });

        Assert.Empty(Library().Seed());

        Assert.Equal(replaced ? ShippedBytes("glm") : Bytes(copy), File.ReadAllBytes(User("glm")));
        Assert.Equal(recorded is null ? null : HashOf(recorded), Manifest().GetValueOrDefault("glm"));
        Assert.Equal(state, Library().List().Entries.Single(e => e.Name == "glm").UserCopy);
        Assert.Equal(ShippedBytes("kimi"), File.ReadAllBytes(User("kimi")));
        Assert.Equal(Hash(ShippedBytes("kimi")), Manifest()["kimi"]);
        Assert.Equal("GPT PROMPT\n", File.ReadAllText(User("gpt")));
        Assert.Equal(manifest is null or "CORRUPT" ? null : Hash("SOMETHING ELSE"), Manifest().GetValueOrDefault("gpt"));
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
        Assert.Equal((PromptSource.BuiltIn, PromptLibrary.BuiltIn.Resolve("default").Text), (unnamed.Source, unnamed.Text));
        File.WriteAllText(Project("default"), "PROJECT DEFAULT\n");
        Assert.Equal(Project("default"), library.Resolve(null).Path);
        Assert.Equal(Project("default"), library.Resolve(" ").Path);

        // A new variant from the user folder; the built-in library knows no folder.
        File.WriteAllText(User("gpt"), "GPT PROMPT");
        Assert.Equal("GPT PROMPT", library.Resolve("gpt").Text);
        Assert.Throws<UnknownPromptException>(() => PromptLibrary.BuiltIn.Resolve("gpt"));

        // Every call reads the file again and keeps its bytes.
        byte[] withBom = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("FIRST")];
        File.WriteAllBytes(User("gpt"), withBom);
        var first = library.Resolve("gpt");
        Assert.Equal("FIRST", first.Text);
        Assert.Equal(withBom, first.Bytes);
        File.WriteAllText(User("gpt"), "SECOND");
        Assert.Equal("SECOND", library.Resolve("gpt").Text);
    }

    [Fact]
    public void Descriptive_ExistingUserAndProjectVariantsStillWinWhenTheNameStartsShipping()
    {
        var library = Library();
        Assert.True(PromptVariants.IsShipped("descriptive"));
        Assert.NotEqual(ShippedBytes("default"), ShippedBytes("descriptive"));
        Directory.CreateDirectory(UserDir);
        File.WriteAllText(User("descriptive"), "MY OWN PROMPT");
        Assert.Empty(library.Seed());
        Assert.Equal(UserCopyState.Edited, library.List().Entries.Single(e => e.Name == "descriptive").UserCopy);
        Assert.Equal("MY OWN PROMPT", library.Resolve("DESCRIPTIVE").Text);
        File.WriteAllText(library.EnsureProjectCopy("descriptive"), "TEAM PROMPT");
        Assert.Equal("TEAM PROMPT", library.Resolve("descriptive").Text);
        Assert.Equal(ShippedBytes("default"), library.Resolve(null).Bytes);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("sub/x")]
    public void Resolve_InvalidName_IsUnknown_AndReadsNoFile(string name)
    {
        // Files the invalid names would reach if they were used as paths.
        Directory.CreateDirectory(Path.Combine(UserDir, "sub"));
        File.WriteAllText(Path.Combine(UserDir, "..", "x.md"), "OUTSIDE");
        File.WriteAllText(Path.Combine(UserDir, "sub", "x.md"), "NESTED");

        Assert.Throws<UnknownPromptException>(() => Library().Resolve(name));
        Assert.Throws<ArgumentException>(() => Library().EnsureUserCopy(name));
    }

    // ---- DW-171: a path that may not be inspected is an error, not a missing file ----

    [Fact]
    public void LockedProjectPrompt_IsAnAccessError_NotAFallThroughToALowerTier()
    {
        var library = Library();
        Assert.Empty(library.Seed());
        Directory.CreateDirectory(ProjectDir);
        var path = Project("glm");
        File.WriteAllText(path, "PROJECT GLM");

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.Throws<PromptException>(() => library.Resolve("glm"));
            Assert.Contains(path, ex.Message);
        }
        Assert.Equal("PROJECT GLM", library.Resolve("glm").Text);
    }

    [PlatformFact(Needs.Unix | Needs.Unprivileged)]
    [UnsupportedOSPlatform("windows")]
    public void ProjectFolderWithoutExecutePermission_IsAnAccessError_NotAFallThroughToALowerTier()
    {
        Library().Seed();
        Directory.CreateDirectory(ProjectDir);
        File.WriteAllText(Project("glm"), "PROJECT GLM");
        File.WriteAllText(Project("team"), "TEAM");
        File.SetUnixFileMode(ProjectDir, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(Project("glm")));
            var library = Library();

            var ex = Assert.Throws<PromptException>(() => library.Resolve("glm"));
            Assert.IsNotType<UnknownPromptException>(ex);
            Assert.Contains(Project("glm"), ex.Message);
            // A name the folder may not have is not known to be missing either.
            Assert.IsNotType<UnknownPromptException>(Assert.Throws<PromptException>(() => library.Resolve("kimi")));
            Assert.IsNotType<UnknownPromptException>(Assert.Throws<PromptException>(() => library.Resolve("nosuch")));
            Assert.Throws<PromptException>(() => library.HasProjectCopy("glm"));
            Assert.Throws<PromptException>(() => library.EnsureProjectCopy("glm"));

            // Seeding does not look at the project folder; list warns about each path once and still lists the prompts.
            Assert.Empty(library.Seed());
            var listing = library.List();
            Assert.Equal(Shipped, listing.Entries.Select(e => e.Name));
            Assert.All(listing.Entries, e => Assert.Equal((PromptSource.User, UserCopyState.Unedited), (e.Source, e.UserCopy)));
            Assert.Equal(Shipped.Length + 1, listing.Warnings.Count);
            Assert.All(Shipped.Append("team"), n => Assert.Single(listing.Warnings, w => w.Contains(Project(n), StringComparison.Ordinal)));
        }
        finally
        {
            File.SetUnixFileMode(ProjectDir, ReadWriteExecute);
        }
    }

    [SymlinkFact]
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

    // ---- DW-172: the writers' lock, concurrent writers and the manifest-failure report ----

    [Fact]
    public void LockHeldPastTheTimeout_SeedWarnsOnce_ResetAndEnsureUserCopyRaise_AndNothingIsWritten()
    {
        var library = new PromptLibrary(UserDir, ProjectDir) { LockTimeout = TimeSpan.FromMilliseconds(100) };

        using (HoldLock())
        {
            Assert.Contains(LockPath, Assert.Single(library.Seed()));
            Assert.Contains(LockPath, Assert.Throws<PromptException>(() => library.Reset("glm")).Message);
            Assert.Contains(LockPath, Assert.Throws<PromptException>(() => library.EnsureUserCopy("glm")).Message);
            Assert.Contains(LockPath, Assert.Throws<PromptException>(() => library.EnsureUserCopy("gpt")).Message);

            Assert.Equal([LockFile], Directory.GetFileSystemEntries(UserDir).Select(Path.GetFileName));
            Assert.Equal(PromptSource.BuiltIn, library.Resolve("glm").Source);
        }

        // Once the lock is free, the same library writes.
        Assert.Empty(library.Seed());
        Assert.Equal(ShippedHashes(), Manifest());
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
    public void Seed_ManifestThatCannotBeWritten_WarnsNamingIt_AfterThePromptsAreWritten_AndTheNextSeedRecordsThem()
    {
        // A folder where the manifest file should be: a real write failure.
        Directory.CreateDirectory(ManifestPath);

        Assert.Contains(ManifestPath, Assert.Single(Library().Seed()));
        Assert.All(Shipped, name => Assert.Equal(ShippedBytes(name), File.ReadAllBytes(User(name))));
        AssertNoTemporaryFile(UserDir);

        Directory.Delete(ManifestPath);
        Assert.Empty(Library().Seed());

        Assert.Equal(ShippedHashes(), Manifest());
        Assert.All(Library().List().Entries, e => Assert.Equal(UserCopyState.Unedited, e.UserCopy));
    }
}
