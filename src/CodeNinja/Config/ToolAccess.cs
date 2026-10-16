namespace CodeNinja.Config;

/// <summary>What a tool may do: only read, write the files its path arguments name, or anything else (run commands).</summary>
public enum ToolAccess
{
    Read,
    Write,
    Exec
}
