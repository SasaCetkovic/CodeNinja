using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="SessionPaths.GetSessionFolder"/>: one stable folder per project root under the XDG state home (or
/// <c>~/.local/state</c>), distinct for roots that sanitize alike.
/// </summary>
public class ToolSettingsAndSessionPathsTests
{
    [Theory]
    [InlineData("/home/u/my.repo", "/home/u/my-repo")]
    [InlineData("/a/b-c", "/a/b/c")]
    public void SessionFolder_DistinctRootsWithSameSanitizedPrefix_GetDifferentFolders(string rootA, string rootB)
    {
        string a = SessionPaths.GetSessionFolder(rootA, xdgStateHome: "/state");
        string b = SessionPaths.GetSessionFolder(rootB, xdgStateHome: "/state");

        string nameA = Path.GetFileName(a);
        string nameB = Path.GetFileName(b);
        Assert.Equal(nameA[..^13], nameB[..^13]);
        Assert.NotEqual(a, b);

        // Under the XDG state home, the same folder on every call.
        Assert.Equal(Path.Combine("/state", "codeninja", "sessions", nameA), a);
        Assert.Equal(a, SessionPaths.GetSessionFolder(rootA, xdgStateHome: "/state"));
        // A relative XDG state home is ignored (DW-181), so sessions never land under the current folder.
        Assert.Equal(Path.Combine("/home/u", ".local", "state", "codeninja", "sessions", nameA),
            SessionPaths.GetSessionFolder(rootA, xdgStateHome: "relative/state", home: "/home/u"));
        // Golden value: SHA-256("/home/u/my.repo_x") truncated to 12 hex chars. A change here orphans existing sessions.
        Assert.Equal("/state/codeninja/sessions/-home-u-my-repo-x-bff23fb8400d",
            SessionPaths.GetSessionFolder("/home/u/my.repo_x", xdgStateHome: "/state"));
    }
}
