namespace CodeNinja.Tests.Search;

public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute() => Skip = SymlinkSupport.SkipReason;
}

public sealed class SymlinkTheoryAttribute : TheoryAttribute
{
    public SymlinkTheoryAttribute() => Skip = SymlinkSupport.SkipReason;
}

// Windows symlink creation depends on the temp volume and the privileges of this process.
internal static class SymlinkSupport
{
    internal static string? SkipReason { get; } = Probe();

    private static string? Probe()
    {
        if (!OperatingSystem.IsWindows()) return null;

        var probe = Directory.CreateTempSubdirectory("cn-symlink-");
        try
        {
            var folder = probe.CreateSubdirectory("folder");
            var file = Path.Combine(folder.FullName, "file");
            File.WriteAllText(file, "");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(probe.FullName, "dir-link"), folder.FullName);
                File.CreateSymbolicLink(Path.Combine(probe.FullName, "file-link"), file);
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return "Windows denied symbolic link creation in the temp directory";
            }
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 1314) // ERROR_PRIVILEGE_NOT_HELD
        {
            return "Windows requires Developer Mode or permission to create symbolic links";
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 1 or 50) // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED
        {
            return "The Windows temp volume does not support symbolic links";
        }
        finally
        {
            probe.Delete(recursive: true);
        }
    }
}
