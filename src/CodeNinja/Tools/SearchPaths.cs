using CodeNinja.Search;

namespace CodeNinja.Tools;

internal static class SearchPaths
{
    public static string Resolve(string projectRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Path.GetFullPath(projectRoot);
        }

        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path));
    }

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

    public static List<string> SplitNul(string output)
    {
        var records = output.Split('\0');

        // The last piece follows the final NUL: empty when the output is complete, an unterminated tail otherwise.
        return records[..^1].ToList();
    }

    // The backend receives an absolute path, so a relative result implies a misparsed record.
    public static bool IsWithheld(string path, SensitiveFiles sensitiveFiles)
    {
        return !Path.IsPathFullyQualified(path) || sensitiveFiles.IsSensitive(path);
    }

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
