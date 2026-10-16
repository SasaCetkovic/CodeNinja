using System.Diagnostics.CodeAnalysis;

namespace CodeNinja.Cli;

/// <summary>The outcome of <see cref="WorktreeSession.EnterAsync" />: the entered worktree, or the exit code 2 line.</summary>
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

    /// <summary>The entered worktree, which holds its lock until <see cref="WorktreeSession.LeaveAsync" />.</summary>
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
