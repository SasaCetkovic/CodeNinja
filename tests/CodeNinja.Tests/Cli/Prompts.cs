using System.Text.RegularExpressions;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's prompts (<c>ask&gt; </c>, <c>plan&gt; </c>, <c>edit&gt; </c>) as they appear in captured stdout, and
/// helpers that take them off the front of a line. The plain reader echoes nothing, so a command that prints nothing
/// leaves two prompts on one line.
/// </summary>
internal static class Prompts
{
    private static readonly Regex Prefix = new("^(?:ask|plan|edit)> ", RegexOptions.Compiled);

    /// <summary>Removes every prompt at the start of <paramref name="line"/>.</summary>
    public static string StripAll(string line)
    {
        while (Prefix.Match(line) is { Success: true } match) line = line[match.Length..];
        return line;
    }

    /// <summary>Removes one prompt at the start of <paramref name="line"/>, when there is one.</summary>
    public static string StripOne(string line) => Prefix.Replace(line, string.Empty, 1);

    /// <summary>Whether <paramref name="line"/> starts with a prompt.</summary>
    public static bool StartsWithPrompt(string line) => Prefix.IsMatch(line);

    private static readonly Regex Suffix = new("(?:ask|plan|edit)> $", RegexOptions.Compiled);

    /// <summary>Whether <paramref name="text"/> ends with a prompt.</summary>
    public static bool EndsWithPrompt(string text) => Suffix.IsMatch(text);

    /// <summary>Removes the prompt at the end of <paramref name="text"/>, when there is one.</summary>
    public static string TrimEndPrompt(string text) => Suffix.Replace(text, string.Empty, 1);
}
