namespace CodeNinja.Enums;

/// <summary>What a working tree operation found: a result, a project outside any git work tree, or a failure.</summary>
public enum SnapshotStatus
{
    Ok,
    NotGit,
    Failed
}
