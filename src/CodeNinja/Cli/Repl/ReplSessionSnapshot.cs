namespace CodeNinja.Cli;

public partial class Repl
{
    // Observe the active transcript at a specific point during a request or session switch.
    internal byte[] ReadSessionSnapshot(string path)
    {
        var store = _store;
        if (store.FilePath != path)
        {
            throw new InvalidOperationException("Expected the active session file.");
        }

        return store.ReadOwnedSnapshot();
    }
}
