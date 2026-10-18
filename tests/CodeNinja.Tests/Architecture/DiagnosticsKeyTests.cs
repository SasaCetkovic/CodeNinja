using System.Text.RegularExpressions;

namespace CodeNinja.Tests.Architecture;

/// <summary>
/// Diagnostics field names are spelled by hand in <c>JsonObject</c> initializers and message templates (reflection-based
/// naming is off, docs/native-aot.md), so the camelCase rule (Conventions, Logging) is checked in the source: every
/// <c>["key"]</c> in a <c>JsonObject</c> initializer passed straight to <c>Write(kind, new JsonObject { … })</c>, whatever
/// the kind expression, in a <c>DiagnosticsFields: new JsonObject { … }</c> initializer, or in a <c>ToJsonObject()</c>
/// block body, and every placeholder of a <c>[LoggerMessage]</c> template, which names a field of its event.
/// </summary>
public sealed partial class DiagnosticsKeyTests
{
    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CodeNinja.slnx")))
                return Path.Combine(dir.FullName, "src");

        throw new InvalidOperationException("Could not find the repository root containing CodeNinja.slnx");
    }

    // Where a block of diagnostics fields opens: its '{' ends the match.
    [GeneratedRegex("""Write\(\s*[^,()]+\s*,\s*new JsonObject\s*\{|DiagnosticsFields:\s*new JsonObject\s*\{|JsonObject ToJsonObject\(\)\s*\{""")]
    private static partial Regex BlockStart();

    [GeneratedRegex("""\[\s*"([^"]*)"\s*\]\s*=""")]
    private static partial Regex Key();

    // A [LoggerMessage] attribute's template; its placeholders are the event's fields.
    [GeneratedRegex("""\[LoggerMessage\([^\]]*?Message\s*=\s*"([^"]*)""")]
    private static partial Regex Template();

    [GeneratedRegex("""\{([^{}]*)\}""")]
    private static partial Regex Placeholder();

    [GeneratedRegex("^[a-z][A-Za-z0-9]*$")]
    private static partial Regex CamelCase();

    /// <summary>The text from just after <paramref name="open" /> (a '{') to its matching '}'.</summary>
    private static string Block(string text, int open)
    {
        int depth = 0;
        for (int i = open; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return text[(open + 1)..i];
        }

        throw new InvalidOperationException("unbalanced braces");
    }

    [Fact]
    public void EveryHandWrittenDiagnosticsKey_IsCamelCase()
    {
        string src = SourceRoot();
        var keys = new List<(string File, string Key)>();
        foreach (var path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                     .Where(p => !Path.GetRelativePath(src, p).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")))
        {
            string text = File.ReadAllText(path);
            foreach (Match start in BlockStart().Matches(text))
            {
                foreach (Match key in Key().Matches(Block(text, start.Index + start.Length - 1)))
                    keys.Add((Path.GetRelativePath(src, path), key.Groups[1].Value));
            }

            foreach (Match template in Template().Matches(text))
            {
                foreach (Match placeholder in Placeholder().Matches(template.Groups[1].Value))
                    keys.Add((Path.GetRelativePath(src, path), placeholder.Groups[1].Value));
            }
        }

        Assert.True(keys.Count >= 30, $"the scan found only {keys.Count} keys");
        var offenders = keys.Where(k => !CamelCase().IsMatch(k.Key)).Select(k => $"{k.File}: \"{k.Key}\"").ToList();
        Assert.True(offenders.Count == 0, "diagnostics keys that are not camelCase:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }
}
