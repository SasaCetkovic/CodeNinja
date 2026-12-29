// Port of tris203/tree-sitter-razor@fe46ce5ea7d844e53d59bc96f2175d33691c61c5/src/scanner.c.
// Copyright (c) 2023 Tristan Knight. MIT license; see tree-sitter-razor-LICENSE.txt.

namespace TreeSitter.Grammars.Razor;

// Razor inherits C# strings, but not the newer C# grammar's scanner token set or quoting rules.
internal sealed class RazorScanner : IExternalScanner
{
    // Indices in the grammar's external token table, not the public symbol IDs.
    private const ushort OptionalSemi = 0;
    private const ushort InterpolationRegularStart = 1;
    private const ushort InterpolationVerbatimStart = 2;
    private const ushort InterpolationRawStart = 3;
    private const ushort InterpolationStartQuote = 4;
    private const ushort InterpolationEndQuote = 5;
    private const ushort InterpolationOpenBrace = 6;
    private const ushort InterpolationCloseBrace = 7;
    private const ushort InterpolationStringContent = 8;
    private const ushort RawStringStart = 9;
    private const ushort RawStringEnd = 10;
    private const ushort RawStringContent = 11;

    [Flags]
    private enum StringType : byte { Regular = 1, Verbatim = 2, Raw = 4 }

    private record struct Interpolation(byte DollarCount, byte OpenBraceCount, byte QuoteCount, StringType Type);

    private byte _rawQuoteCount;
    private readonly List<Interpolation> _stack = [];

    // The parser snapshots scanner state across parse branches. Keep the upstream byte layout.
    public uint Serialize(Span<byte> buffer)
    {
        if (_stack.Count > byte.MaxValue || 2 + 4 * _stack.Count > buffer.Length)
            return 0;

        buffer[0] = _rawQuoteCount;
        buffer[1] = (byte)_stack.Count;
        var offset = 2;
        foreach (var item in _stack)
        {
            buffer[offset++] = item.DollarCount;
            buffer[offset++] = item.OpenBraceCount;
            buffer[offset++] = item.QuoteCount;
            buffer[offset++] = (byte)item.Type;
        }
        return (uint)offset;
    }

    public void Deserialize(ReadOnlySpan<byte> buffer)
    {
        _stack.Clear();
        _rawQuoteCount = 0;
        if (buffer.IsEmpty)
            return;

        _rawQuoteCount = buffer[0];
        for (var i = 0; i < buffer[1]; i++)
        {
            var offset = 2 + 4 * i;
            _stack.Add(new Interpolation(buffer[offset], buffer[offset + 1], buffer[offset + 2], (StringType)buffer[offset + 3]));
        }
    }

    public bool Scan(Lexer lexer, ReadOnlySpan<bool> validSymbols)
    {
        if (validSymbols[OptionalSemi])
        {
            if (validSymbols[InterpolationRegularStart]) // Error recovery: let the built-in lexer run.
                return false;
            lexer.ResultSymbol = OptionalSemi;
            if (lexer.Lookahead == ';')
                lexer.Advance(false);
            return true;
        }

        byte quotes = 0;
        var advanced = false;
        if (validSymbols[RawStringStart])
        {
            ConsumeWhitespace(lexer, skip: true);
            quotes = ConsumeRun(lexer, '"');
            if (quotes >= 3)
            {
                _rawQuoteCount = quotes;
                lexer.ResultSymbol = RawStringStart;
                return true;
            }
        }

        if (validSymbols[RawStringEnd] && lexer.Lookahead == '"')
        {
            quotes = ConsumeRun(lexer, '"');
            if (quotes == _rawQuoteCount)
            {
                _rawQuoteCount = 0;
                lexer.ResultSymbol = RawStringEnd;
                return true;
            }
            advanced = quotes > 0;
        }

        if (validSymbols[RawStringContent])
            return ScanRawContent(lexer);

        if (validSymbols[InterpolationRegularStart] || validSymbols[InterpolationVerbatimStart] || validSymbols[InterpolationRawStart])
        {
            if (ScanInterpolationStart(lexer, quotes))
                return true;
        }

        return _stack.Count > 0 && ScanInterpolation(lexer, validSymbols, quotes, advanced);
    }

    private bool ScanRawContent(Lexer lexer)
    {
        lexer.ResultSymbol = RawStringContent;
        while (lexer.Lookahead != 0)
        {
            if (lexer.Lookahead == '"')
            {
                lexer.MarkEnd();
                if (ConsumeRun(lexer, '"') == _rawQuoteCount)
                    return true;
            }
            lexer.Advance(false);
        }
        lexer.MarkEnd();
        return true;
    }

    private bool ScanInterpolationStart(Lexer lexer, byte quotes)
    {
        ConsumeWhitespace(lexer, skip: true);
        var verbatim = lexer.Lookahead == '@';
        if (verbatim)
            lexer.Advance(false);

        if (quotes != 0)
            return false;
        var dollars = ConsumeRun(lexer, '$');
        if (dollars == 0 || lexer.Lookahead is not ('"' or '@'))
            return false;

        if (lexer.Lookahead == '@')
        {
            lexer.Advance(false);
            verbatim = true;
        }
        lexer.ResultSymbol = verbatim ? InterpolationVerbatimStart : InterpolationRegularStart;

        // The token ends before the quotes. Look ahead to distinguish $"...", $"" and $"""...""".
        lexer.MarkEnd();
        lexer.Advance(false);
        if (!verbatim && lexer.Lookahead == '"')
        {
            lexer.Advance(false);
            if (lexer.Lookahead != '"')
                return true; // Empty string: no interpolation state to push.
            lexer.ResultSymbol = InterpolationRawStart;
            _stack.Add(new Interpolation(dollars, 0, 0, StringType.Raw));
        }
        else
        {
            var type = verbatim ? StringType.Regular | StringType.Verbatim : StringType.Regular;
            _stack.Add(new Interpolation(dollars, 0, 0, type));
        }
        return true;
    }

    private bool ScanInterpolation(Lexer lexer, ReadOnlySpan<bool> validSymbols, byte quotes, bool advanced)
    {
        var current = _stack[^1];
        if (validSymbols[InterpolationStartQuote])
        {
            if ((current.Type & (StringType.Regular | StringType.Verbatim)) == 0)
                current.QuoteCount += ConsumeRun(lexer, '"');
            else if (lexer.Lookahead == '"')
            {
                lexer.Advance(false);
                current.QuoteCount++;
            }
            _stack[^1] = current;
            lexer.ResultSymbol = InterpolationStartQuote;
            return current.QuoteCount > 0;
        }

        if (validSymbols[InterpolationEndQuote])
        {
            quotes += ConsumeRun(lexer, '"');
            if (quotes == current.QuoteCount)
            {
                lexer.ResultSymbol = InterpolationEndQuote;
                _stack.RemoveAt(_stack.Count - 1);
                return true;
            }
            advanced = quotes > 0;
        }

        byte braces = 0;
        if (validSymbols[InterpolationOpenBrace])
        {
            braces = ConsumeBraces(lexer, braces, current.DollarCount);
            if (braces > 0 && braces == current.DollarCount && lexer.Lookahead != '{')
            {
                _stack[^1] = current with { OpenBraceCount = braces };
                lexer.ResultSymbol = InterpolationOpenBrace;
                return true;
            }
        }

        if (validSymbols[InterpolationCloseBrace])
            return ScanCloseBrace(lexer, current);

        return validSymbols[InterpolationStringContent] && ScanInterpolationContent(lexer, current, braces, advanced);
    }

    private bool ScanCloseBrace(Lexer lexer, Interpolation current)
    {
        ConsumeWhitespace(lexer, skip: false);
        byte braces = 0;
        while (lexer.Lookahead == '}')
        {
            lexer.Advance(false);
            if (++braces == current.OpenBraceCount)
            {
                _stack[^1] = current with { OpenBraceCount = 0 };
                lexer.ResultSymbol = InterpolationCloseBrace;
                return true;
            }
        }
        return false;
    }

    private static bool ScanInterpolationContent(Lexer lexer, Interpolation current, byte braces, bool advanced)
    {
        lexer.ResultSymbol = InterpolationStringContent;
        while (lexer.Lookahead != 0)
        {
            switch (lexer.Lookahead)
            {
                case '"' when (current.Type & StringType.Raw) != 0:
                    lexer.MarkEnd();
                    lexer.Advance(false);
                    if (lexer.Lookahead == '"' && ConsumeRun(lexer, '"', count: 1) == current.QuoteCount)
                        return advanced;
                    break;
                case '"' when (current.Type & StringType.Verbatim) != 0:
                    lexer.MarkEnd();
                    lexer.Advance(false);
                    if (lexer.Lookahead != '"')
                        return advanced;
                    lexer.Advance(false); // Doubled quote in a verbatim string.
                    continue;
                case '"':
                case '\\' or '\n' when current.Type == StringType.Regular:
                    lexer.MarkEnd();
                    return advanced;
            }

            if (lexer.Lookahead == '{')
            {
                lexer.MarkEnd();
                braces = ConsumeBraces(lexer, braces, current.OpenBraceCount);
                if (braces == current.OpenBraceCount && (braces == 0 || lexer.Lookahead != '{'))
                    return advanced;
            }
            if (lexer.Lookahead != '{')
                braces = 0;
            lexer.Advance(false);
            advanced = true;
        }
        lexer.MarkEnd();
        return advanced;
    }

    private static byte ConsumeBraces(Lexer lexer, byte count, byte limit)
    {
        while (lexer.Lookahead == '{' && count < limit)
        {
            lexer.Advance(false);
            count++;
        }
        return count;
    }

    // Match scanner.c's uint8_t counters, including wraparound on unusually long delimiters.
    private static byte ConsumeRun(Lexer lexer, char character, byte count = 0)
    {
        while (lexer.Lookahead == character)
        {
            lexer.Advance(false);
            count++;
        }
        return count;
    }

    private static void ConsumeWhitespace(Lexer lexer, bool skip)
    {
        while (lexer.Lookahead is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
            lexer.Advance(skip);
    }
}
