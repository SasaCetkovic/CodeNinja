using System.Buffers;
using System.Text;

namespace CodeNinja.Tools;

/// <summary>
///     The ask/plan-mode <c>PowerShell</c> check (AD-7): a convenience, not a security boundary. A command is read-only when
///     it has no backtick, line break (CR, LF, U+0085, U+2028, U+2029), curly quote (U+2018–U+201E) or stop-parsing token
///     (<c>--%</c>, with any of PowerShell's dashes) anywhere, no <c>$</c> outside single quotes, no unquoted <c>;</c>
///     <c>|</c> <c>&amp;</c> <c>&gt;</c> <c>&lt;</c> <c>(</c> <c>)</c> <c>{</c> <c>}</c>, no unterminated quote, and its token
///     list starts with the tokens of a read-only prefix, compared ignoring case.
/// </summary>
public static class PowerShellReadOnlyCheck
{
    public static bool IsReadOnly(string? command, IEnumerable<string> prefixes)
    {
        ArgumentNullException.ThrowIfNull(prefixes);

        if (string.IsNullOrWhiteSpace(command))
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
                match = string.Equals(prefixTokens[i], tokens[i], StringComparison.OrdinalIgnoreCase);
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Splits a command into words on spaces and tabs, with quotes removed by PowerShell's rules: in single quotes
    ///     <c>''</c> is a literal <c>'</c> and <c>$</c> is literal; in double quotes <c>""</c> is a literal <c>"</c>. Returns
    ///     null when the command has a character or a <c>--%</c> rejected anywhere, a <c>$</c> outside single quotes, an
    ///     unquoted <c>; | &amp; &gt; &lt; ( ) { }</c>, or an unterminated quote.
    /// </summary>
    private static List<string>? Tokenize(string command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.AsSpan().ContainsAny(_rejectedAnywhere) || HasStopParsing(command))
        {
            return null;
        }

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

                case '$':
                case ';':
                case '|':
                case '&':
                case '>':
                case '<':
                case '(':
                case ')':
                case '{':
                case '}':
                    return null;

                case '\'':
                case '"':
                {
                    inToken = true;
                    i++;
                    var closed = false;
                    while (i < command.Length)
                    {
                        var d = command[i];
                        if (d == c)
                        {
                            // A doubled quote is one literal quote; a single one closes the string.
                            if (i + 1 < command.Length && command[i + 1] == c)
                            {
                                current.Append(c);
                                i += 2;

                                continue;
                            }

                            closed = true;
                            i++;

                            break;
                        }

                        if (d == '$' && c == '"')
                        {
                            return null;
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

    /// <summary>
    ///     The backtick (PowerShell's escape), every line break PowerShell knows, and the curly quotes it reads as quotes
    ///     (U+2018 to U+201E).
    /// </summary>
    private static readonly SearchValues<char> _rejectedAnywhere =
        SearchValues.Create("`\r\n\u0085\u2028\u2029\u2018\u2019\u201A\u201B\u201C\u201D\u201E");

    /// <summary>
    ///     Whether the command holds <c>--%</c>, quoted or not: after that stop-parsing token quotes are literal and a
    ///     <c>|</c> ends it, so text that looks quoted runs.
    /// </summary>
    private static bool HasStopParsing(string command)
    {
        for (var i = 2; i < command.Length; i++)
        {
            if (command[i] == '%' && IsDash(command[i - 1]) && IsDash(command[i - 2]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The characters PowerShell reads as a dash: hyphen-minus, en dash, em dash and horizontal bar.</summary>
    private static bool IsDash(char c)
    {
        return c is '-' or '\u2013' or '\u2014' or '\u2015';
    }
}