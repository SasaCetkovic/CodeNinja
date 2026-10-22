using System.Text;

namespace CodeNinja.Tools;

/// <summary>
///     The ask/plan-mode <c>Bash</c> check: a convenience, not a security boundary. A command is read-only when it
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
            if (StartsWith(tokens, prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="tokens" /> start with the space- or tab-separated tokens of <paramref name="prefix" />,
    ///     compared ordinally; never for a blank prefix.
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
            match = string.Equals(prefixTokens[i], tokens[i], StringComparison.Ordinal);
        }

        return match;
    }

    /// <summary>
    ///     Splits a command into words with quotes removed: single quotes are literal; double quotes and unquoted text
    ///     honour backslash escapes. Returns null when the command has an unquoted control/redirection character, an
    ///     unquoted newline or carriage return, or an unterminated quote. It does not look for <c>$(</c> or backticks, which a
    ///     caller rejects itself. The session chat's <c>codeninja-chat</c> command splits its words with it too.
    /// </summary>
    internal static List<string>? Tokenize(string command)
    {
        ArgumentNullException.ThrowIfNull(command);

        return new Tokenizer(command).Run();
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
        ///     Reads the character at the position, and the escape or quoted text it starts; false when it rejects the
        ///     command.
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

                case ';':
                case '|':
                case '&':
                case '>':
                case '<':
                case '\n':
                case '\r':
                    return false;

                case '\\':
                    ReadEscape();

                    return true;

                case '\'':
                    return ReadSingleQuoted();

                case '"':
                    return ReadDoubleQuoted();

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

        /// <summary>An unquoted backslash keeps the next character literally; a final one is kept itself.</summary>
        private void ReadEscape()
        {
            _inToken = true;
            if (_position + 1 < command.Length)
            {
                _current.Append(command[_position + 1]);
                _position += 2;
            }
            else
            {
                _current.Append(command[_position]);
                _position++;
            }
        }

        /// <summary>Single-quoted text is literal; false when the quote is not closed.</summary>
        private bool ReadSingleQuoted()
        {
            _inToken = true;
            var end = command.IndexOf('\'', _position + 1);

            if (end < 0)
            {
                return false;
            }

            _current.Append(command, _position + 1, end - _position - 1);
            _position = end + 1;

            return true;
        }

        /// <summary>Double-quoted text honours backslash escapes; false when the quote is not closed.</summary>
        private bool ReadDoubleQuoted()
        {
            _inToken = true;
            _position++;
            while (_position < command.Length)
            {
                var d = command[_position];
                if (d == '"')
                {
                    _position++;

                    return true;
                }

                if (d == '\\' && _position + 1 < command.Length)
                {
                    _current.Append(command[_position + 1]);
                    _position += 2;

                    continue;
                }

                _current.Append(d);
                _position++;
            }

            return false;
        }
    }
}
