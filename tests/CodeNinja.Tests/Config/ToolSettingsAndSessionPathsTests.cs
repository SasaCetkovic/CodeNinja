using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="SessionPaths.GetSessionFolder"/>: one stable folder per project root under the XDG state home (or
/// <c>~/.local/state</c>), distinct for roots that sanitize alike; <see cref="SessionPaths.GetWorktreeFolder"/>: the
/// same rules for a repository's managed worktrees, keyed by its git common dir.
/// </summary>
public class ToolSettingsAndSessionPathsTests
{
    private static readonly string State = OperatingSystem.IsWindows() ? @"C:\state" : "/state";
    private static readonly string Home = OperatingSystem.IsWindows() ? @"C:\home\u" : "/home/u";

    [Theory]
    [InlineData("/home/u/my.repo", "/home/u/my-repo")]
    [InlineData("/a/b-c", "/a/b/c")]
    public void SessionFolder_DistinctRootsWithSameSanitizedPrefix_GetDifferentFolders(string rootA, string rootB)
    {
        rootA = Path.GetFullPath(rootA, Home);
        rootB = Path.GetFullPath(rootB, Home);
        string a = SessionPaths.GetSessionFolder(rootA, xdgStateHome: State);
        string b = SessionPaths.GetSessionFolder(rootB, xdgStateHome: State);

        string nameA = Path.GetFileName(a);
        string nameB = Path.GetFileName(b);
        Assert.Equal(nameA[..^13], nameB[..^13]);
        Assert.NotEqual(a, b);

        // Under the XDG state home, the same folder on every call.
        Assert.Equal(Path.Combine(State, "codeninja", "sessions", nameA), a);
        Assert.Equal(a, SessionPaths.GetSessionFolder(rootA, xdgStateHome: State));
        // A relative XDG state home is ignored (DW-181), so sessions never land under the current folder.
        Assert.Equal(Path.Combine(Home, ".local", "state", "codeninja", "sessions", nameA),
            SessionPaths.GetSessionFolder(rootA, xdgStateHome: "relative/state", home: Home));
    }

    [Theory]
    [InlineData(@"\state")]
    [InlineData("C:state")]
    public void StateHome_RejectsRootedButNotFullyQualifiedWindowsPaths(string state)
    {
        string fallback = Path.Combine(Home, ".local", "state", "codeninja");
        Assert.Equal(Path.Combine(fallback, "sessions"), SessionPaths.GetSessionsRoot(state, Home));
        Assert.Equal(Path.Combine(fallback, "worktrees"), SessionPaths.GetWorktreesRoot(state, Home));
    }

    [Fact]
    public void SessionFolder_HasAStableKeyForTheNativePath()
    {
        // SHA-256 of the fully qualified path truncated to 12 hex chars. A change here orphans existing sessions.
        string key = OperatingSystem.IsWindows() ? "C--home-u-my-repo-x-ca997158c551" : "-home-u-my-repo-x-bff23fb8400d";
        Assert.Equal(Path.Combine(State, "codeninja", "sessions", key),
            SessionPaths.GetSessionFolder(Path.Combine(Home, "my.repo_x"), xdgStateHome: State));
    }

    [Fact]
    public void WorktreeFolder_KeyedByTheCommonDirLikeASessionFolder_UnderWorktrees()
    {
        string common = Path.Combine(Home, "my.repo", ".git");
        string key = Path.GetFileName(SessionPaths.GetSessionFolder(common, xdgStateHome: State));
        Assert.Equal(OperatingSystem.IsWindows() ? "C--home-u-my-repo--git-22c24905c806" : "-home-u-my-repo--git-7d33642b7066", key);

        string folder = SessionPaths.GetWorktreeFolder(common, "feat", xdgStateHome: State);
        Assert.Equal(Path.Combine(State, "codeninja", "worktrees", key, "feat"), folder);
        // A trailing separator names the same repository.
        Assert.Equal(folder, SessionPaths.GetWorktreeFolder(common + Path.DirectorySeparatorChar, "feat", xdgStateHome: State));
        // The state home falls back like the session folder's.
        Assert.Equal(Path.Combine(Home, ".local", "state", "codeninja", "worktrees", key, "feat"),
            SessionPaths.GetWorktreeFolder(common, "feat", xdgStateHome: "relative", home: Home));
    }
}
