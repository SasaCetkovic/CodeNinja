namespace CodeNinja.Enums;

// Keep Exec at zero so unset access gets the strictest mode check.
public enum ToolAccess
{
    Exec,
    Read,
    Write
}
