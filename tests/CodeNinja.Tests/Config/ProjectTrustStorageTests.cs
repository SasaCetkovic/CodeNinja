using CodeNinja.Config;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Config;

public sealed class ProjectTrustStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-state-links-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [PlatformFact(Needs.Unix)]
    public void ParentStepAfterNestedLinkCannotSplitStateFromItsPhysicalDirectory()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "physical", "child"));
        var home = Directory.CreateDirectory(Path.Combine(_root, "physical", "home")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(_root, "step"), "physical/child");
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, "step/../home");

        // The filesystem sees physical/home, not the lexical sibling home.
        File.WriteAllText(Path.Combine(home, "marker"), "physical");
        Assert.True(File.Exists(Path.Combine(alias, "marker")));
        var excluded = ProjectTrust.Canonical(project);
        Assert.Throws<IOException>(() => ProjectTrust.Canonical(alias, excluded));
        Assert.Throws<IOException>(() => ProjectTrust.Canonical(Path.Combine(alias, "future", "sessions"), excluded));
    }

    [PlatformFact(Needs.Unix)]
    public void LinkedHomeWithLeadingParentStepsSupportsProspectiveState()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var links = Directory.CreateDirectory(Path.Combine(_root, "links")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(links, "user"), "../home");
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, "links/user");

        var excluded = ProjectTrust.Canonical(project);
        var physical = ProjectTrust.Canonical(home);
        Assert.Equal(physical, ProjectTrust.Canonical(alias, excluded));
        Assert.Equal(Path.Combine(physical, "future", "sessions"),
            ProjectTrust.Canonical(Path.Combine(alias, "future", "sessions"), excluded));
    }
}
