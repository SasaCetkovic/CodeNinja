using System.Diagnostics.CodeAnalysis;

namespace CodeNinja.Cli;

internal sealed record WorktreeEntry
{
    private WorktreeEntry(bool succeeded, WorktreeSession? worktree, string? error)
    {
        Succeeded = succeeded;
        Worktree = worktree;
        Error = error;
    }

    [MemberNotNullWhen(true, nameof(Worktree))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool Succeeded { get; }

    // The worktree lock stays held until LeaveAsync, even if the session fails.
    public WorktreeSession? Worktree { get; }

    public string? Error { get; }

    public static WorktreeEntry Entered(WorktreeSession worktree)
    {
        return new WorktreeEntry(succeeded: true, worktree, error: null);
    }

    public static WorktreeEntry Failed(string error)
    {
        return new WorktreeEntry(succeeded: false, worktree: null, error);
    }
}
