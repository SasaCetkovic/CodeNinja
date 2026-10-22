namespace CodeNinja.Utilities;

/// <summary>POSIX shell quoting: a word a POSIX shell (<c>sh -c</c>) reads back as the same single word.</summary>
public static class ShellQuote
{
    /// <summary>
    ///     <paramref name="word" /> as it is when it is not empty and holds only letters, digits and <c>_ @ % + = : , . / -</c>;
    ///     otherwise in single quotes, each <c>'</c> in it written as <c>'\''</c>.
    /// </summary>
    public static string Quote(string word)
    {
        ArgumentNullException.ThrowIfNull(word);

        return word.Length > 0 && word.All(IsPlain)
            ? word
            : "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>The words of a command line, each quoted with <see cref="Quote" />, joined by one space.</summary>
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
