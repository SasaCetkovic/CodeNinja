using System.Globalization;
using System.Text;

namespace CodeNinja.CodeIntel;

public sealed class RepoMapBuilder
{
    internal const string Heading = "Repository files:\n";

    // Fixed UTF-8 bytes of `", … (+"` (2 + 3 + 3) + `" more)\n"` (7) = 15 bytes; add DecimalDigits(remainder).
    private const int _PartialSuffixFixedBytes = 15;

    private static readonly HashSet<string> _secondaryDirectoryNames =
        [with(StringComparer.OrdinalIgnoreCase), "test", "tests", "__tests__", "spec", "specs", "fixture", "fixtures", "testdata", "e2e"];

    public Task<RepoMapSnapshot> BuildAsync(
        string projectRoot,
        IEnumerable<string> files,
        int tokenBudget,
        CancellationToken cancellationToken = default,
        SensitiveFiles? sensitiveFiles = null,
        IEnumerable<string>? excludedDirectories = null)
    {
        return Task.FromResult(Build(projectRoot, files, tokenBudget, cancellationToken, sensitiveFiles, excludedDirectories));
    }

    public RepoMapSnapshot Build(
        string projectRoot,
        IEnumerable<string> files,
        int tokenBudget,
        CancellationToken cancellationToken = default,
        SensitiveFiles? sensitiveFiles = null,
        IEnumerable<string>? excludedDirectories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(files);
        cancellationToken.ThrowIfCancellationRequested();

        if (tokenBudget <= 0)
        {
            return RepoMapSnapshot.Empty;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var excluded = NormalizeExcludedDirectories(root, excludedDirectories);
        var groups = GroupDirectories(root, files, sensitiveFiles ?? new SensitiveFiles(root), excluded, cancellationToken);

        if (groups.Count == 0)
        {
            return RepoMapSnapshot.Empty;
        }

        return Render(groups, tokenBudget, cancellationToken);
    }

    private static string[] NormalizeExcludedDirectories(string root, IEnumerable<string>? excludedDirectories)
    {
        if (excludedDirectories is null)
        {
            return [];
        }

        var list = new List<string>();
        var seen = new HashSet<string>(ProjectPaths.Comparer);
        foreach (var directory in excludedDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory, root));

            // Only exclude directories strictly inside the project root; never wipe out the root itself.
            if (ProjectPaths.TryRelative(root, full) is { Length: > 0 } && seen.Add(full))
            {
                list.Add(full);
            }
        }

        return list.ToArray();
    }

    private static bool IsExcluded(string fullPath, string[] excludedDirectories)
    {
        foreach (var directory in excludedDirectories)
        {
            if (ProjectPaths.TryRelative(directory, fullPath) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static List<DirectoryGroup> GroupDirectories(
        string root,
        IEnumerable<string> files,
        SensitiveFiles sensitiveFiles,
        string[] excludedDirectories,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var byDir = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var full = Path.GetFullPath(path, root);
            if (sensitiveFiles.IsSensitive(full) || IsExcluded(full, excludedDirectories))
            {
                continue;
            }

            // Normalize only the platform's directory separator so literal Unix backslashes stay part of the name.
            var relative = Path.GetRelativePath(root, full);
            if (Path.DirectorySeparatorChar != '/')
            {
                relative = relative.Replace(Path.DirectorySeparatorChar, '/');
            }

            if (relative.Length == 0 || relative == "." || !seen.Add(relative))
            {
                continue;
            }

            var slash = relative.LastIndexOf('/');
            var dir = slash < 0 ? string.Empty : relative[..slash];
            var fileName = slash < 0 ? relative : relative[(slash + 1)..];

            if (fileName.Length == 0)
            {
                continue;
            }

            if (!byDir.TryGetValue(dir, out var list))
            {
                byDir[dir] = list = [];
            }

            list.Add(fileName);
        }

        var groups = new List<DirectoryGroup>(byDir.Count);
        foreach (var (dir, fileList) in byDir)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fileList.Sort(StringComparer.Ordinal);
            groups.Add(new DirectoryGroup(dir, fileList.ToArray(), cancellationToken));
        }

        return groups;
    }

    private static RepoMapSnapshot Render(List<DirectoryGroup> groups, int tokenBudget, CancellationToken cancellationToken)
    {
        var headingBytes = Encoding.UTF8.GetByteCount(Heading);
        var totalFiles = groups.Sum(g => g.Files.Length);
        var totalDirs = groups.Count;

        // A short file list can cost less than the count summary.
        var allMinBytes = headingBytes + groups.Sum(g => g.MinBytes);
        List<DirectoryGroup> selected;
        long usedBytes;
        int omittedDirs;
        int omittedFiles;

        if (Fits(allMinBytes, tokenBudget))
        {
            selected = new List<DirectoryGroup>(groups);
            usedBytes = allMinBytes;
            omittedDirs = 0;
            omittedFiles = 0;
        }
        else
        {
            selected = [];
            var selectedBytes = (long)headingBytes;
            omittedDirs = totalDirs;
            omittedFiles = totalFiles;

            foreach (var group in groups
                         .OrderBy(g => g.IsSecondary ? 1 : 0)
                         .ThenBy(g => g.Depth)
                         .ThenBy(g => g.RelativePath, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nextOmittedDirs = omittedDirs - 1;
                var nextOmittedFiles = omittedFiles - group.Files.Length;
                var nextFooterBytes = Encoding.UTF8.GetByteCount(FooterLine(nextOmittedDirs, nextOmittedFiles));

                if (!Fits(selectedBytes + group.MinBytes + nextFooterBytes, tokenBudget))
                {
                    continue;
                }

                selected.Add(group);
                selectedBytes += group.MinBytes;
                omittedDirs = nextOmittedDirs;
                omittedFiles = nextOmittedFiles;
            }

            if (selected.Count == 0)
            {
                return RepoMapSnapshot.Empty;
            }

            usedBytes = selectedBytes + Encoding.UTF8.GetByteCount(FooterLine(omittedDirs, omittedFiles));
        }

        var states = selected.ToDictionary(g => g, g => g.InitialState());

        // Even a partial production listing takes priority over a full test or fixture listing.
        var primary = selected
            .Where(g => !g.IsSecondary)
            .OrderBy(g => g.Depth)
            .ThenBy(g => g.Files.Length)
            .ThenBy(g => g.RelativePath, StringComparer.Ordinal)
            .ToArray();
        var secondary = selected
            .Where(g => g.IsSecondary)
            .OrderBy(g => g.Depth)
            .ThenBy(g => g.Files.Length)
            .ThenBy(g => g.RelativePath, StringComparer.Ordinal)
            .ToArray();

        usedBytes = ExpandTier(primary, states, usedBytes, tokenBudget, cancellationToken);
        _ = ExpandTier(secondary, states, usedBytes, tokenBudget, cancellationToken);

        var ordered = selected.OrderBy(g => g.RelativePath, StringComparer.Ordinal).ToArray();
        var text = new StringBuilder(Heading);
        var renderedDirs = new List<RepoMapDirectory>(ordered.Length);

        foreach (var group in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = states[group];
            text.Append(state.Line);
            IEnumerable<string> listed = state.ListedCount == 0
                ? []
                : state.ListedCount == group.Files.Length
                    ? group.Files
                    : group.Files.Take(state.ListedCount);
            renderedDirs.Add(new RepoMapDirectory(group.RelativePath, group.Files.Length, listed, state.IsCollapsed));
        }

        if (omittedDirs > 0)
        {
            text.Append(FooterLine(omittedDirs, omittedFiles));
        }

        return new RepoMapSnapshot(text.ToString(), renderedDirs, totalFiles, totalDirs, omittedDirs, omittedFiles);
    }

    private static long ExpandTier(
        DirectoryGroup[] tierGroups,
        Dictionary<DirectoryGroup, RenderState> states,
        long usedBytes,
        int tokenBudget,
        CancellationToken cancellationToken)
    {
        foreach (var group in tierGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = states[group];

            if (!state.IsCollapsed)
            {
                continue;
            }

            var delta = group.ExpandedBytes - state.Bytes;

            if (Fits(usedBytes + delta, tokenBudget))
            {
                states[group] = new RenderState(group.BuildExpandedLine(), group.ExpandedBytes, group.Files.Length, IsCollapsed: false);
                usedBytes += delta;
            }
        }

        foreach (var group in tierGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = states[group];

            if (!state.IsCollapsed || group.Files.Length <= 1)
            {
                continue;
            }

            var baseBytes = usedBytes - state.Bytes;
            if (TryBuildPartial(group, baseBytes, tokenBudget, cancellationToken, out var partial))
            {
                states[group] = partial;
                usedBytes = baseBytes + partial.Bytes;
            }
        }

        return usedBytes;
    }

    private static bool TryBuildPartial(
        DirectoryGroup group,
        long baseBytes,
        int tokenBudget,
        CancellationToken cancellationToken,
        out RenderState partial)
    {
        // Counting prefix bytes avoids allocating a string for every candidate.
        long prefixBytes = group.DisplayPrefixBytes;
        var bestCount = 0;
        long bestBytes = 0;

        for (var count = 1; count < group.Files.Length; count++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count > 1)
            {
                prefixBytes += 2; // ", "
            }

            prefixBytes += group.EscapedFileBytes[count - 1];
            var remainder = group.Files.Length - count;
            var candidateBytes = prefixBytes + PartialSuffixBytes(remainder);

            if (!Fits(baseBytes + candidateBytes, tokenBudget))
            {
                break;
            }

            bestCount = count;
            bestBytes = candidateBytes;
        }

        if (bestCount == 0)
        {
            partial = default;
            return false;
        }

        var builder = new StringBuilder((int)Math.Min(bestBytes, int.MaxValue));
        builder.Append(group.DisplayPrefix);
        for (var i = 0; i < bestCount; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(group.EscapedFiles[i]);
        }

        builder.Append(CultureInfo.InvariantCulture, $", … (+{group.Files.Length - bestCount} more)\n");
        partial = new RenderState(builder.ToString(), bestBytes, bestCount, IsCollapsed: true);
        return true;
    }

    internal static int PartialSuffixBytes(int remainder)
    {
        return _PartialSuffixFixedBytes + DecimalDigits(remainder);
    }

    private static int DecimalDigits(int value)
    {
        if (value < 10) return 1;
        if (value < 100) return 2;
        if (value < 1_000) return 3;
        if (value < 10_000) return 4;
        if (value < 100_000) return 5;
        if (value < 1_000_000) return 6;
        if (value < 10_000_000) return 7;
        if (value < 100_000_000) return 8;
        if (value < 1_000_000_000) return 9;
        return 10;
    }

    private static bool Fits(long utf8Bytes, int tokenBudget)
    {
        return TokenEstimator.FromUtf8ByteCount(utf8Bytes) <= tokenBudget;
    }

    private static string FooterLine(int omittedDirs, int omittedFiles)
    {
        if (omittedDirs <= 0)
        {
            return string.Empty;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"… (+{omittedDirs} {(omittedDirs == 1 ? "more directory" : "more directories")}, {omittedFiles} {(omittedFiles == 1 ? "file" : "files")})\n");
    }

    private static bool IsSecondaryDirectory(string relativeDir, string[] files)
    {
        if (!string.IsNullOrEmpty(relativeDir))
        {
            foreach (var segment in relativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (_secondaryDirectoryNames.Contains(segment))
                {
                    return true;
                }
            }
        }

        return files.Length > 0 && files.All(IsTestFileName);
    }

    private static bool IsTestFileName(string fileName)
    {
        // C# suffixes are case-sensitive so names like Latest.cs or Contests.cs stay production files.
        return fileName.EndsWith("Tests.cs", StringComparison.Ordinal)
               || fileName.EndsWith("Test.cs", StringComparison.Ordinal)
               || fileName.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase)
               || (fileName.StartsWith("test_", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
               || fileName.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith("_test.rs", StringComparison.OrdinalIgnoreCase)
               || fileName.Equals("tests.rs", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.js", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.tsx", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.jsx", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.js", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.tsx", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.jsx", StringComparison.OrdinalIgnoreCase);
    }

    private static string Escape(string text)
    {
        return text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }

    private readonly record struct RenderState(string Line, long Bytes, int ListedCount, bool IsCollapsed);

    private sealed class DirectoryGroup
    {
        public DirectoryGroup(string relativePath, string[] files, CancellationToken cancellationToken)
        {
            RelativePath = relativePath;
            Files = files;
            EscapedFiles = new string[files.Length];
            EscapedFileBytes = new int[files.Length];
            DisplayPrefix = relativePath.Length == 0 ? "./: " : Escape(relativePath) + "/: ";
            DisplayPrefixBytes = Encoding.UTF8.GetByteCount(DisplayPrefix);
            Depth = relativePath.Length == 0 ? 0 : relativePath.Count(c => c == '/') + 1;
            IsSecondary = IsSecondaryDirectory(relativePath, files);

            long expandedBytes = DisplayPrefixBytes + 1; // trailing '\n'
            for (var i = 0; i < files.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var escaped = Escape(files[i]);
                var bytes = Encoding.UTF8.GetByteCount(escaped);
                EscapedFiles[i] = escaped;
                EscapedFileBytes[i] = bytes;
                if (i > 0)
                {
                    expandedBytes += 2; // ", "
                }

                expandedBytes += bytes;
            }

            ExpandedBytes = expandedBytes;
            CollapsedLine = string.Create(CultureInfo.InvariantCulture, $"{DisplayPrefix}({files.Length} {(files.Length == 1 ? "file" : "files")})\n");
            CollapsedBytes = Encoding.UTF8.GetByteCount(CollapsedLine);
            MinStartsExpanded = ExpandedBytes <= CollapsedBytes;
            MinBytes = MinStartsExpanded ? ExpandedBytes : CollapsedBytes;
        }

        public string RelativePath { get; }
        public string[] Files { get; }
        public string[] EscapedFiles { get; }
        public int[] EscapedFileBytes { get; }
        public string DisplayPrefix { get; }
        public int DisplayPrefixBytes { get; }
        public int Depth { get; }
        public bool IsSecondary { get; }
        public long ExpandedBytes { get; }
        public string CollapsedLine { get; }
        public long CollapsedBytes { get; }
        public bool MinStartsExpanded { get; }
        public long MinBytes { get; }

        public string BuildExpandedLine()
        {
            var builder = new StringBuilder((int)Math.Min(ExpandedBytes, int.MaxValue));
            builder.Append(DisplayPrefix);
            for (var i = 0; i < EscapedFiles.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }

                builder.Append(EscapedFiles[i]);
            }

            builder.Append('\n');
            return builder.ToString();
        }

        public RenderState InitialState()
        {
            return MinStartsExpanded
                ? new RenderState(BuildExpandedLine(), ExpandedBytes, Files.Length, IsCollapsed: false)
                : new RenderState(CollapsedLine, CollapsedBytes, 0, IsCollapsed: true);
        }
    }
}
