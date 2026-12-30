using System.Text;

namespace CodeNinja.Tools;

/// <summary>Prefix checks in ask and plan modes are a convenience, not a security boundary.</summary>
public static class BashReadOnlyCheck
{
    public static bool IsReadOnly(string? command, IEnumerable<string> prefixes, bool zsh = false)
    {
        ArgumentNullException.ThrowIfNull(prefixes);

        if (string.IsNullOrWhiteSpace(command) || command.Contains("$(", StringComparison.Ordinal) || command.Contains('`'))
        {
            return false;
        }

        var tokens = Tokenize(command, zsh);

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

    /// <summary>Callers checking shell commands must reject <c>$(</c> and backticks before tokenizing.</summary>
    internal static List<string>? Tokenize(string command, bool zsh = false)
    {
        ArgumentNullException.ThrowIfNull(command);

        return new Tokenizer(command, zsh).Run();
    }

    private sealed class Tokenizer(string command, bool zsh)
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

        private bool ReadNext()
        {
            var c = command[_position];
            switch (c)
            {
                case ' ':
                case '\t':
                    EndToken();

                    return true;

                // Zsh can execute code in glob qualifiers, =(...) substitutions and parameter expansions.
                case '(' or ')' or '{' or '}' or '$' when zsh:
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

        private bool ReadDoubleQuoted()
        {
            _inToken = true;
            _position++;
            while (_position < command.Length)
            {
                var d = command[_position];
                if (zsh && d == '$')
                {
                    return false;
                }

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
