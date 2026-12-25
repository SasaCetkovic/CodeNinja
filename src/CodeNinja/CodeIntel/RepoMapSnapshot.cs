using System.Collections.ObjectModel;

namespace CodeNinja.CodeIntel;

public sealed record RepoMapDirectory
{
    public RepoMapDirectory(string relativePath, int totalFileCount, IEnumerable<string> listedFiles, bool isCollapsed)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(listedFiles);
        RelativePath = relativePath;
        TotalFileCount = totalFileCount;
        var copy = listedFiles.ToArray();
        ListedFiles = copy.Length == 0 ? ReadOnlyCollection<string>.Empty : Array.AsReadOnly(copy);
        IsCollapsed = isCollapsed;
    }

    public string RelativePath { get; }
    public int TotalFileCount { get; }
    public IReadOnlyList<string> ListedFiles { get; }
    public bool IsCollapsed { get; }
}

public sealed class RepoMapSnapshot
{
    internal RepoMapSnapshot(
        string text,
        IEnumerable<RepoMapDirectory> directories,
        int totalFiles,
        int totalDirectories,
        int omittedDirectories,
        int omittedFiles)
    {
        Text = text;
        var copy = directories.ToArray();
        Directories = copy.Length == 0 ? ReadOnlyCollection<RepoMapDirectory>.Empty : Array.AsReadOnly(copy);
        TotalFiles = totalFiles;
        TotalDirectories = totalDirectories;
        OmittedDirectories = omittedDirectories;
        OmittedFiles = omittedFiles;
    }

    public static RepoMapSnapshot Empty { get; } = new(string.Empty, [], 0, 0, 0, 0);

    public string Text { get; }
    public IReadOnlyList<RepoMapDirectory> Directories { get; }
    public int TotalFiles { get; }
    public int TotalDirectories { get; }
    public int OmittedDirectories { get; }
    public int OmittedFiles { get; }
}
