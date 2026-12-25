using System.Buffers;
using System.Text;

namespace CodeNinja.Tools;

/// <summary>Prefix checks in ask and plan modes are a convenience, not a security boundary.</summary>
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

    private static List<string>? Tokenize(string command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.AsSpan().ContainsAny(_rejectedAnywhere) || HasStopParsing(command))
        {
            return null;
        }

        return new Tokenizer(command).Run();
    }

    // PowerShell treats backticks as escapes, curly quotes as delimiters and Unicode line breaks as newlines.
    private static readonly SearchValues<char> _rejectedAnywhere =
        SearchValues.Create("`\r\n\u0085\u2028\u2029\u2018\u2019\u201A\u201B\u201C\u201D\u201E");

    // After --% quotes are literal and a pipe resumes parsing, so text that looks quoted can run.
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
