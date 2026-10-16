namespace CodeNinja.Config;

/// <summary>
///     What a tool may do: anything (run commands), only read, or write the files its path arguments name. The default is
///     <see cref="Exec" />, which the mode gate allows least, so an unset value never fails open.
/// </summary>
public enum ToolAccess
{
    Exec,
    Read,
    Write
}
