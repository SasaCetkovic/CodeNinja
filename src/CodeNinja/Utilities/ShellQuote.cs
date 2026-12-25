namespace CodeNinja.Utilities;

public static class ShellQuote
{
    // POSIX shells can't escape a single quote inside single quotes, so each embedded quote needs to go outside.
    public static string Quote(string word)
    {
        ArgumentNullException.ThrowIfNull(word);

        return word.Length > 0 && word.All(IsPlain)
            ? word
            : "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    public static string Join(IEnumerable<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);

        return string.Join(' ', words.Select(Quote));
    }

    private static bool IsPlain(char c)
    {
        return char.IsAsciiLetterOrDigit(c) || c is '_' or '@' or '%' or '+' or '=' or ':' or ',' or '.' or '/' or '-';
    }
}
