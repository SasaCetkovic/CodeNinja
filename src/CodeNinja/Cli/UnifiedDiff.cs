using System.Buffers;
using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

public static class UnifiedDiff
{
    private const int _ContextLines = 3;

    // Myers stores a trace quadratic in edit distance. For display, a coarse replacement is cheaper past this limit.
    private const int _MaxEditDistance = 2000;

    private const int _MaxInputLines = 40_000;

    private const int _MaxInputChars = 2_097_152;

    private const string _NoNewlineMarker = "\\ No newline at end of file";

    private static readonly SearchValues<char> _plain = SearchValues.Create(
        "\t !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~");

    /// <summary>For display only. An empty diff can also mean the input was too large.</summary>
    public static IReadOnlyList<string> Lines(string? before, string after)
    {
        ArgumentNullException.ThrowIfNull(after);
        before ??= string.Empty;

        if (string.Equals(before, after, StringComparison.Ordinal) ||
            (long)before.Length + after.Length > _MaxInputChars ||
            LineCount(before) + LineCount(after) > _MaxInputLines)
        {
            return [];
        }

        var oldLines = new TextLines(before, SplitLines(before));
        var newLines = new TextLines(after, SplitLines(after));
        var ops = Script(oldLines, newLines);

        return new HunkWriter(ops, oldLines, newLines).Write();
    }

    // Check the budget before allocating line ranges for oversized input.
    private static int LineCount(string text)
    {
        return text.AsSpan().Count('\n') + (text.Length > 0 && text[^1] != '\n' ? 1 : 0);
    }

    // Keep line endings in the comparison so changing CRLF to LF or adding a final newline counts as an edit.
    private static List<Range> SplitLines(string text)
    {
        var lines = new List<Range>();
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            if (newline < 0)
            {
                lines.Add(start..text.Length);

                break;
            }

            lines.Add(start..(newline + 1));
            start = newline + 1;
        }

        return lines;
    }

    private static List<Op> Script(TextLines before, TextLines after)
    {
        var prefix = 0;
        while (prefix < before.Count && prefix < after.Count && before[prefix].SequenceEqual(after[prefix]))
        {
            prefix++;
        }

        int aEnd = before.Count, bEnd = after.Count;
        while (aEnd > prefix && bEnd > prefix && before[aEnd - 1].SequenceEqual(after[bEnd - 1]))
        {
            aEnd--;
            bEnd--;
        }

        var ops = new List<Op>(before.Count + after.Count);
        for (var i = 0; i < prefix; i++)
        {
            ops.Add(new Op(Kind.Equal, i, i));
        }

        // A one-sided edit has only one script. Otherwise the line-count difference bounds the distance from below.
        List<Op>? middle = null;
        if (aEnd > prefix && bEnd > prefix && Math.Abs(aEnd - bEnd) <= _MaxEditDistance)
        {
            // Shared IDs let Myers compare integers. Span lookups avoid allocating duplicate lines.
            var ids = new Dictionary<string, int>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
            var a = Ids(ids, before, prefix, aEnd);
            var b = Ids(ids, after, prefix, bEnd);
            middle = new MyersSearch(a, prefix, aEnd, b, prefix, bEnd).Run(_MaxEditDistance);
        }

        ops.AddRange(middle ?? Replacement(prefix, aEnd, bEnd));
        for (var i = 0; i < before.Count - aEnd; i++)
        {
            ops.Add(new Op(Kind.Equal, aEnd + i, bEnd + i));
        }

        return middle is null ? ops : GroupChanges(ops);
    }

    private static int[] Ids(Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> ids, TextLines text, int start, int end)
    {
        var lineIds = new int[end];
        for (var i = start; i < end; i++)
        {
            lineIds[i] = Id(ids, text[i]);
        }

        return lineIds;
    }

    private static int Id(Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> ids, ReadOnlySpan<char> line)
    {
        if (!ids.TryGetValue(line, out var id))
        {
            id = ids.Dictionary.Count;
            ids[line] = id;
        }

        return id;
    }

    private static List<Op> Replacement(int start, int aEnd, int bEnd)
    {
        var ops = new List<Op>(aEnd + bEnd - 2 * start);
        for (var i = start; i < aEnd; i++)
        {
            ops.Add(new Op(Kind.Delete, i, -1));
        }

        for (var j = start; j < bEnd; j++)
        {
            ops.Add(new Op(Kind.Insert, -1, j));
        }

        return ops;
    }

    // The forward search and backtracking must break ties the same way: k + 1 inserts, k - 1 deletes.
    private static bool FromAbove(int[] row, int center, int k, int d)
    {
        return k == -d || (k != d && row[center + k - 1] < row[center + k + 1]);
    }

    private static int[] Window(int[] v, int offset, int d)
    {
        var window = new int[2 * d + 1];
        Array.Copy(v, offset - d, window, 0, window.Length);

        return window;
    }

    private static List<Op> GroupChanges(List<Op> ops)
    {
        var grouped = new List<Op>(ops.Count);
        var inserts = new List<Op>();
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case Kind.Equal:
                    grouped.AddRange(inserts);
                    inserts.Clear();
                    grouped.Add(op);

                    break;
                case Kind.Delete:
                    grouped.Add(op);

                    break;
                default:
                    inserts.Add(op);

                    break;
            }
        }

        grouped.AddRange(inserts);

        return grouped;
    }

    private static int[] Positions(List<Op> ops, Kind otherSide)
    {
        var positions = new int[ops.Count + 1];
        for (var i = 0; i < ops.Count; i++)
        {
            positions[i + 1] = positions[i] + (ops[i].Kind == otherSide ? 0 : 1);
        }

        return positions;
    }

    // Unified diff anchors an empty range to the preceding line, so only nonempty ranges add one.
    private static string LineRange(int start, int count)
    {
        return count switch
        {
            0 => start.ToString(CultureInfo.InvariantCulture) + ",0",
            1 => (start + 1).ToString(CultureInfo.InvariantCulture),
            _ => (start + 1).ToString(CultureInfo.InvariantCulture) + "," + count.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static ReadOnlySpan<char> WithoutBreak(ReadOnlySpan<char> line)
    {
        if (line.EndsWith("\r\n"))
        {
            return line[..^2];
        }

        return line.EndsWith('\n') ? line[..^1] : line;
    }

    internal static string Shown(string prefix, ReadOnlySpan<char> content)
    {
        // Printable ASCII and tabs need no replacement, so those lines can skip the builder.
        var first = content.IndexOfAnyExcept(_plain);

        if (first < 0)
        {
            return string.Concat(prefix, content);
        }

        var builder = new StringBuilder(prefix.Length + content.Length).Append(prefix).Append(content[..first]);
        for (var i = first; i < content.Length;)
        {
            var width = i + 1 < content.Length && char.IsSurrogatePair(content[i], content[i + 1]) ? 2 : 1;
            var character = content.Slice(i, width);
            if (Replaced(character))
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(character);
            }

            i += width;
        }

        return builder.ToString();
    }

    private static bool Replaced(ReadOnlySpan<char> character)
    {
        var category = character.Length == 2
            ? CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(character[0], character[1]))
            : CharUnicodeInfo.GetUnicodeCategory(character[0]);

        return character[0] != '\t' && category is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }

    private enum Kind
    {
        Equal,
        Delete,
        Insert
    }

    private readonly record struct Op(Kind Kind, int Old, int New);

    private readonly record struct TextLines(string Text, List<Range> Ranges)
    {
        public int Count => Ranges.Count;

        public ReadOnlySpan<char> this[int index] => Text.AsSpan()[Ranges[index]];
    }

    // Myers, "An O(ND) Difference Algorithm and Its Variations" (1986).
    // Keeping only reachable diagonals makes trace size independent of input length for a given edit distance.
    private sealed class MyersSearch(
        int[] a,
        int aStart,
        int aEnd,
        int[] b,
        int bStart,
        int bEnd)
    {
        private readonly int _n = aEnd - aStart;
        private readonly int _m = bEnd - bStart;

        // trace[d][k + d]: the furthest x on diagonal k after step d.
        private readonly List<int[]> _trace = [];

        public List<Op>? Run(int maxD)
        {
            var limit = Math.Min(maxD, _n + _m);
            var offset = limit + 1;
            var v = new int[2 * limit + 3];
            for (var d = 0; d <= limit; d++)
            {
                var reachedEnd = Step(v, offset, d);
                _trace.Add(Window(v, offset, d));
                if (reachedEnd)
                {
                    return Backtrack();
                }
            }

            return null;
        }

        private bool Step(int[] v, int offset, int d)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var x = Slide(FromAbove(v, offset, k, d) ? v[offset + k + 1] : v[offset + k - 1] + 1, k);
                v[offset + k] = x;
                if (x >= _n && x - k >= _m)
                {
                    return true;
                }
            }

            return false;
        }

        private int Slide(int x, int k)
        {
            var y = x - k;
            while (x < _n && y < _m && a[aStart + x] == b[bStart + y])
            {
                x++;
                y++;
            }

            return x;
        }

        private List<Op> Backtrack()
        {
            var reversed = new List<Op>();
            int x = _n, y = _m;
            for (var d = _trace.Count - 1; d > 0; d--)
            {
                var previous = _trace[d - 1];
                var k = x - y;

                var prevK = FromAbove(previous, d - 1, k, d) ? k + 1 : k - 1;
                var prevX = previous[prevK + d - 1];
                var prevY = prevX - prevK;
                while (x > prevX && y > prevY)
                {
                    x--;
                    y--;
                    reversed.Add(new Op(Kind.Equal, aStart + x, bStart + y));
                }

                reversed.Add(x == prevX ? new Op(Kind.Insert, -1, bStart + prevY) : new Op(Kind.Delete, aStart + prevX, -1));
                x = prevX;
                y = prevY;
            }

            while (x > 0 && y > 0)
            {
                x--;
                y--;
                reversed.Add(new Op(Kind.Equal, aStart + x, bStart + y));
            }

            reversed.Reverse();

            return reversed;
        }
    }

    private sealed class HunkWriter(List<Op> ops, TextLines before, TextLines after)
    {
        private readonly List<string> _lines = [];

        // Line positions before each op, so a hunk's ranges are differences of these counters.
        private readonly int[] _oldBefore = Positions(ops, Kind.Insert);
        private readonly int[] _newBefore = Positions(ops, Kind.Delete);

        public List<string> Write()
        {
            var index = NextChange(0);
            while (index < ops.Count)
            {
                var end = HunkEnd(index);
                AddHunk(Math.Max(0, index - _ContextLines), end);
                index = NextChange(end);
            }

            return _lines;
        }

        // When the two context ranges touch or overlap there is no gap to justify separate hunks.
        private int HunkEnd(int index)
        {
            var end = NextEqual(index);
            var next = NextChange(end);
            while (next < ops.Count && next - end <= 2 * _ContextLines)
            {
                end = NextEqual(next);
                next = NextChange(end);
            }

            return Math.Min(ops.Count, end + _ContextLines);
        }

        private int NextChange(int index)
        {
            while (index < ops.Count && ops[index].Kind == Kind.Equal)
            {
                index++;
            }

            return index;
        }

        private int NextEqual(int index)
        {
            while (index < ops.Count && ops[index].Kind != Kind.Equal)
            {
                index++;
            }

            return index;
        }

        private void AddHunk(int start, int end)
        {
            _lines.Add(
                "@@ -" + LineRange(_oldBefore[start], _oldBefore[end] - _oldBefore[start]) +
                " +" + LineRange(_newBefore[start], _newBefore[end] - _newBefore[start]) + " @@");

            for (var i = start; i < end; i++)
            {
                AddLine(ops[i]);
            }
        }

        private void AddLine(Op op)
        {
            var line = op.Kind == Kind.Insert ? after[op.New] : before[op.Old];
            var prefix = op.Kind switch { Kind.Delete => "-", Kind.Insert => "+", _ => " " };
            _lines.Add(Shown(prefix, WithoutBreak(line)));
            if (!line.EndsWith('\n'))
            {
                _lines.Add(_NoNewlineMarker);
            }
        }
    }
}
