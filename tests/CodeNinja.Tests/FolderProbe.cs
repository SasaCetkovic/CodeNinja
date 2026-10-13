namespace CodeNinja.Tests;

/// <summary>
/// Whether a new file can be created in a folder. Root ignores a folder's mode, so a test that makes a folder read-only
/// to fault a write probes it after the chmod and skips its assertions when the folder is still writable.
/// </summary>
internal static class FolderProbe
{
    public static bool CanWrite(string folder)
    {
        try
        {
            string probe = Path.Combine(folder, ".probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
