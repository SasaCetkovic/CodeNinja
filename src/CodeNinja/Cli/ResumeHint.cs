namespace CodeNinja.Cli;

internal static class ResumeHint
{
    public static string Command(string id, bool restricted, string? worktreeName = null)
    {
        var scope = restricted ? "--restricted " : worktreeName != null ? $"-w {DisplayText.Safe(worktreeName)} " : "";
        return $"codeninja {scope}--resume {DisplayText.Safe(id)}";
    }

    // Keep permission grants out of copyable commands: the checkout may have changed before resume.
    public static void WriteTrustReminder(TextWriter stdout, bool projectOnce, bool worktreeOnce = false)
    {
        var flags = (projectOnce, worktreeOnce) switch
        {
            (true, true) => "--trust-project --trust-worktree",
            (true, false) => "--trust-project",
            (false, true) => "--trust-worktree",
            _ => null
        };
        if (flags != null)
        {
            stdout.WriteLine($"One-time trust expires on exit. To resume without saved trust, add {flags} only after reviewing the checkout.");
        }
    }
}
