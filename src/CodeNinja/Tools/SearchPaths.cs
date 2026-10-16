using CodeNinja.Config;
using CodeNinja.Search;

namespace CodeNinja.Tools;

/// <summary>
///     Shared path resolution, NUL-terminated path filtering and hit formatting for the search tools.
/// </summary>
internal static class SearchPaths
{
    /// <summary>
    ///     Defaults to the project root; a relative path resolves against the project root.
    /// </summary>
    public static string Resolve(string projectRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Path.GetFullPath(projectRoot);
        }

        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path));
    }

    /// <summary>
    ///     The tool result for (already filtered) backend output: the hits, cut to <paramref name="headLimit" /> lines, or
    ///     <paramref name="noHitsMessage" />, or an <c>error:</c> line. When <paramref name="withheld" /> is positive, the
    ///     withheld-count line comes first; it is not counted by <paramref name="headLimit" />.
    /// </summary>
    public static string FormatHits(RipgrepResult result, string noHitsMessage, int? headLimit, int withheld = 0)
    {
        var notice = withheld > 0 ? SensitiveFiles.WithheldNotice(withheld) + "\n" : string.Empty;
        var output = result.StandardOutput.TrimEnd('\n', '\r');

        if (output.Length == 0)
        {
            return notice + (result.ExitCode >= 2 ? $"error: {result.FirstErrorLine}" : noHitsMessage);
        }

        if (headLimit is int limit && limit > 0)
        {
            output = FirstLines(output, limit);
        }

        return notice + output;
    }

    /// <summary>
    ///     The first <paramref name="limit" /> lines: everything before the limit-th line break, when there is one.
    /// </summary>
    private static string FirstLines(string output, int limit)
    {
        var end = -1;
        for (var i = 0; i < limit; i++)
        {
            var next = output.AsSpan(end + 1).IndexOf('\n');
            if (next < 0)
            {
                return output;
            }

            end += next + 1;
        }

        return end >= 0 ? output[..end] : output;
    }

    /// <summary>
    ///     The paths of NUL-terminated backend output (<c>--files --null</c>, <c>--files-with-matches --null</c>), in
    ///     order, each read whole (line breaks included). A trailing piece without its NUL is dropped.
    /// </summary>
    public static List<string> SplitNul(string output)
    {
        var records = output.Split('\0');

        // The last piece follows the final NUL: empty when the output is complete, an unterminated tail otherwise.
        return records[..^1].ToList();
    }

    /// <summary>
    ///     Whether a framed result path is withheld: it names a sensitive file, or it is not fully qualified. The backend
    ///     prints every path under the absolute scope <see cref="Resolve" /> passes, so any other path is a framing error.
    /// </summary>
    public static bool IsWithheld(string path, SensitiveFiles sensitiveFiles)
    {
        return !Path.IsPathFullyQualified(path) || sensitiveFiles.IsSensitive(path);
    }

    /// <summary>
    ///     Filters NUL-terminated backend paths (see <see cref="SplitNul" />) and returns the kept paths joined with
    ///     <c>\n</c>, one path per line as rg prints them without <c>--null</c>, and the number withheld (one per path).
    /// </summary>
    public static FilteredOutput WithoutSensitivePaths(string output, SensitiveFiles sensitiveFiles)
    {
        var withheld = 0;
        var kept = new List<string>();
        foreach (var path in SplitNul(output))
        {
            if (IsWithheld(path, sensitiveFiles))
            {
                withheld++;

                continue;
            }

            kept.Add(path);
        }

        return new FilteredOutput(string.Join('\n', kept), withheld);
    }
}
