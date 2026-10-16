using System.Text;

namespace CodeNinja.Tools;

/// <summary>
///     The ask/plan-mode <c>Bash</c> check (AD-7): a convenience, not a security boundary. A command is read-only when it
///     has no <c>$(</c> or backtick anywhere, no unquoted <c>;</c> <c>|</c> <c>&amp;</c> <c>&gt;</c> <c>&lt;</c>, newline or
///     carriage return, no unterminated quote, and its unquoted token list starts with the tokens of a read-only prefix.
/// </summary>
public static class BashReadOnlyCheck
{
    public static bool IsReadOnly(string? command, IEnumerable<string> prefixes)
    {
        ArgumentNullException.ThrowIfNull(prefixes);

        if (string.IsNullOrWhiteSpace(command) || command.Contains("$(", StringComparison.Ordinal) || command.Contains('`'))
        {
            return false;
        }

        var tokens = Tokenize(command);

        if (tokens == null || tokens.Count == 0)
        {
            return false;
        }

        foreach (var prefix in prefixes)
        {
            var prefixTokens = prefix.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

            if (prefixTokens.Length == 0 || prefixTokens.Length > tokens.Count)
            {
                continue;
            }

            var match = true;
            for (var i = 0; i < prefixTokens.Length && match; i++)
            {
                match = string.Equals(prefixTokens[i], tokens[i], StringComparison.Ordinal);
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Splits a command into words with quotes removed: single quotes are literal; double quotes and unquoted text
    ///     honour backslash escapes. Returns null when the command has an unquoted control/redirection character, an
    ///     unquoted newline or carriage return, or an unterminated quote.
    /// </summary>
    private static List<string>? Tokenize(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        var i = 0;

        while (i < command.Length)
        {
            var c = command[i];
            switch (c)
            {
                case ' ':
                case '\t':
                    if (inToken)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        inToken = false;
                    }

                    i++;

                    break;

                case ';':
                case '|':
                case '&':
                case '>':
                case '<':
                case '\n':
                case '\r':
                    return null;

                case '\\':
                    inToken = true;
                    if (i + 1 < command.Length)
                    {
                        current.Append(command[i + 1]);
                        i += 2;
                    }
                    else
                    {
                        current.Append(c);
                        i++;
                    }

                    break;

                case '\'':
                {
                    inToken = true;
                    var end = command.IndexOf('\'', i + 1);

                    if (end < 0)
                    {
                        return null;
                    }

                    current.Append(command, i + 1, end - i - 1);
                    i = end + 1;

                    break;
                }

                case '"':
                {
                    inToken = true;
                    i++;
                    var closed = false;
                    while (i < command.Length)
                    {
                        var d = command[i];
                        if (d == '"')
                        {
                            closed = true;
                            i++;

                            break;
                        }

                        if (d == '\\' && i + 1 < command.Length)
                        {
                            current.Append(command[i + 1]);
                            i += 2;

                            continue;
                        }

                        current.Append(d);
                        i++;
                    }

                    if (!closed)
                    {
                        return null;
                    }

                    break;
                }

                default:
                    inToken = true;
                    current.Append(c);
                    i++;

                    break;
            }
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}