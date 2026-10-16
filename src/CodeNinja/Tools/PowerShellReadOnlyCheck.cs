using System.Buffers;
using System.Text;

namespace CodeNinja.Tools;

/// <summary>
///     The ask/plan-mode <c>PowerShell</c> check: a convenience, not a security boundary. A command is read-only when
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
            if (StartsWith(tokens, prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="tokens" /> start with the space- or tab-separated tokens of <paramref name="prefix" />,
    ///     compared ignoring case; never for a blank prefix.
    /// </summary>
    private static bool StartsWith(List<string> tokens, string prefix)
    {
        var prefixTokens = prefix.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

        if (prefixTokens.Length == 0 || prefixTokens.Length > tokens.Count)
        {
            return false;
        }

        var match = true;
        for (var i = 0; i < prefixTokens.Length && match; i++)
        {
            match = string.Equals(prefixTokens[i], tokens[i], StringComparison.OrdinalIgnoreCase);
        }

        return match;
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

        return new Tokenizer(command).Run();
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

    /// <summary>
    ///     One pass of <see cref="Tokenize" /> over a command, character by character from <c>_position</c>.
    /// </summary>
    private sealed class Tokenizer(string command)
    {
        private readonly StringBuilder _current = new();
        private readonly List<string> _tokens = [];
        private bool _inToken;
        private int _position;

        public List<string>? Run()
        {
            while (_position < command.Length)
            {
                if (!ReadNext())
                {
                    return null;
                }
            }

            if (_inToken)
            {
                _tokens.Add(_current.ToString());
            }

            return _tokens;
        }

        /// <summary>
        ///     Reads the character at the position, and the quoted text it starts; false when it rejects the command.
        /// </summary>
        private bool ReadNext()
        {
            var c = command[_position];
            switch (c)
            {
                case ' ':
                case '\t':
                    EndToken();

                    return true;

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
                    return false;

                case '\'':
                case '"':
                    return ReadQuoted(c);

                default:
                    _inToken = true;
                    _current.Append(c);
                    _position++;

                    return true;
            }
        }

        /// <summary>A space or tab ends the current token.</summary>
        private void EndToken()
        {
            if (_inToken)
            {
                _tokens.Add(_current.ToString());
                _current.Clear();
                _inToken = false;
            }

            _position++;
        }

        /// <summary>
        ///     Text in <paramref name="quote" />s, where a doubled quote is one literal quote; false when the quote is not
        ///     closed or a double-quoted string holds a <c>$</c>.
        /// </summary>
        private bool ReadQuoted(char quote)
        {
            _inToken = true;
            _position++;
            while (_position < command.Length)
            {
                var d = command[_position];
                if (d == quote)
                {
                    // A doubled quote is one literal quote; a single one closes the string.
                    if (_position + 1 < command.Length && command[_position + 1] == quote)
                    {
                        _current.Append(quote);
                        _position += 2;

                        continue;
                    }

                    _position++;

                    return true;
                }

                if (d == '$' && quote == '"')
                {
                    return false;
                }

                _current.Append(d);
                _position++;
            }

            return false;
        }
    }
}
