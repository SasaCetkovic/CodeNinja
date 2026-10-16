using System.Buffers;
using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The hunks of a unified diff between two texts of one file, for display: <c>@@ -a,b +c,d @@</c> headers (a
///     count of 1 is left out, and an empty side starts at the line before it, so a new file is <c>@@ -0,0 +1,N @@</c>),
///     <see cref="_ContextLines" /> lines of context, merged hunks when at most twice that many unchanged lines separate two
///     changes, <c>-</c>/<c>+</c>/space prefixes and <c>\ No newline at end of file</c> after a last line without one. There
///     are no <c>---</c>/<c>+++</c> file headers.
/// </summary>
/// <remarks>
///     Lines are compared with their line break, so a changed line ending or a newline added at the end of the file is a
///     change. Shown lines leave out their <c>\n</c> or <c>\r\n</c> break, and every other Control, Format, line separator or
///     paragraph separator character in them, except tab, becomes <c>_</c>; lines are never cut. After the common leading
///     and trailing lines are set aside, a line-level Myers diff finds a shortest edit script for the rest; when that needs
///     more than <see cref="_MaxEditDistance" /> deleted and added lines, every remaining old line is shown deleted and every
///     new one added instead. Within a change, deleted lines come before added ones.
///     <para>
///         The diff is for display, so its cost is bounded: when the two texts together have more than
///         <see cref="_MaxInputLines" /> lines or more than <see cref="_MaxInputChars" /> characters, there are no hunks. That check
///         comes before the texts are split, so an input over the budget costs no line arrays, edit script or hunks.
///     </para>
/// </remarks>
public static class UnifiedDiff
{
    private const int _ContextLines = 3;

    /// <summary>The largest edit distance the Myers search looks for before it falls back to replacing the middle.</summary>
    private const int _MaxEditDistance = 2000;

    /// <summary>
    ///     The most lines of both texts together that are diffed, counted as they are split: one per <c>\n</c>, plus a last
    ///     line without one.
    /// </summary>
    private const int _MaxInputLines = 40_000;

    /// <summary>The most characters of both texts together that are diffed.</summary>
    private const int _MaxInputChars = 2_097_152;

    private const string _NoNewlineMarker = "\\ No newline at end of file";

    // Tab and printable ASCII, which a shown line keeps as they are.
    private static readonly SearchValues<char> _plain = SearchValues.Create(
        "\t !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~");

    /// <summary>
    ///     The hunk lines turning <paramref name="before" /> into <paramref name="after" />; empty when the texts are equal,
    ///     both have no lines, or together have more than <see cref="_MaxInputLines" /> lines or more than
    ///     <see cref="_MaxInputChars" /> characters.
    /// </summary>
    /// <param name="before">The old text; null for a new file, which diffs like an empty one.</param>
    /// <param name="after">The new text.</param>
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

    /// <summary>
    ///     The number of lines <see cref="SplitLines" /> gives, without splitting.
    /// </summary>
    private static int LineCount(string text)
    {
        return text.AsSpan().Count('\n') + (text.Length > 0 && text[^1] != '\n' ? 1 : 0);
    }

    /// <summary>
    ///     Splits text into the ranges of its lines, each with its <c>\n</c>; only the last line can lack one.
    /// </summary>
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
        // Equal lines share one id, so the search compares integers. Lines are looked up as spans: only a line not
        // seen before becomes a string, as its key.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
        var a = Ids(ids, before);
        var b = Ids(ids, after);

        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix &&
               a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
        {
            suffix++;
        }

        var ops = new List<Op>(a.Length + b.Length);
        for (var i = 0; i < prefix; i++)
        {
            ops.Add(new Op(Kind.Equal, i, i));
        }

        int aEnd = a.Length - suffix, bEnd = b.Length - suffix;
        var middle = new MyersSearch(a, prefix, aEnd, b, prefix, bEnd).Run(_MaxEditDistance);
        ops.AddRange(middle ?? Replacement(prefix, aEnd, bEnd));

        for (var i = 0; i < suffix; i++)
        {
            ops.Add(new Op(Kind.Equal, aEnd + i, bEnd + i));
        }

        return GroupChanges(ops);
    }

    /// <summary>The id of each line of <paramref name="text" />, in order.</summary>
    private static int[] Ids(Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> ids, TextLines text)
    {
        var lineIds = new int[text.Count];
        for (var i = 0; i < lineIds.Length; i++)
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

    /// <summary>
    ///     The middle shown replaced when the search gives up: every old line from <paramref name="start" /> to
    ///     <paramref name="aEnd" /> deleted, then every new one to <paramref name="bEnd" /> added.
    /// </summary>
    private static List<Op> Replacement(int start, int aEnd, int bEnd)
    {
        var ops = new List<Op>();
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

    /// <summary>
    ///     Whether diagonal <paramref name="k" /> at step <paramref name="d" /> is reached from diagonal <c>k + 1</c> (a line
    ///     added) rather than <c>k - 1</c> (a line deleted), given the furthest x of each diagonal after step <c>d - 1</c> in
    ///     <paramref name="row" />, diagonal 0 at <paramref name="center" />.
    /// </summary>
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

    /// <summary>
    ///     Puts the deletions of every run of changes before its insertions, keeping each side's order.
    /// </summary>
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

    /// <summary>
    ///     The count of lines of one side before each op, and after the last: every op but the other side's own
    ///     (<paramref name="otherSide" />) takes one, so a hunk's ranges are differences of these counters.
    /// </summary>
    private static int[] Positions(List<Op> ops, Kind otherSide)
    {
        var positions = new int[ops.Count + 1];
        for (var i = 0; i < ops.Count; i++)
        {
            positions[i + 1] = positions[i] + (ops[i].Kind == otherSide ? 0 : 1);
        }

        return positions;
    }

    /// <summary><c>a,b</c> of a hunk header: a count of 1 is left out, and an empty side starts at the line before it.</summary>
    private static string LineRange(int start, int count)
    {
        return count switch
        {
            0 => start.ToString(CultureInfo.InvariantCulture) + ",0",
            1 => (start + 1).ToString(CultureInfo.InvariantCulture),
            _ => (start + 1).ToString(CultureInfo.InvariantCulture) + "," + count.ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>A line without its <c>\n</c> or <c>\r\n</c> break.</summary>
    private static ReadOnlySpan<char> WithoutBreak(ReadOnlySpan<char> line)
    {
        if (line.EndsWith("\r\n"))
        {
            return line[..^2];
        }

        return line.EndsWith('\n') ? line[..^1] : line;
    }

    /// <summary>
    ///     <paramref name="prefix" /> and then a line's <paramref name="content" /> (its line break already left out) as
    ///     shown: Control, Format and line or paragraph separator characters other than tab replaced by <c>_</c> (a
    ///     surrogate pair is one character). <c>/diff</c> shows its lines by the same rule
    ///     (<see cref="WorkingTreeSnapshots.DisplayLines" />).
    /// </summary>
    internal static string Shown(string prefix, ReadOnlySpan<char> content)
    {
        // Tab and printable ASCII stay as they are: a line made only of them is copied once.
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

    /// <summary>
    ///     Whether a shown line has <c>_</c> for <paramref name="character" />, one UTF-16 unit or a surrogate pair: a
    ///     Control, Format, line separator or paragraph separator character other than tab.
    /// </summary>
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

    /// <summary>A text and the ranges of its lines (<see cref="SplitLines" />), each with its line break.</summary>
    private readonly record struct TextLines(string Text, List<Range> Ranges)
    {
        public int Count => Ranges.Count;

        public ReadOnlySpan<char> this[int index] => Text.AsSpan()[Ranges[index]];
    }

    /// <summary>
    ///     A shortest edit script for <c>a[aStart..aEnd)</c> → <c>b[bStart..bEnd)</c> (Myers, "An O(ND) Difference Algorithm
    ///     and Its Variations", 1986). Only the diagonals a step can reach are kept per step, so memory grows with the square
    ///     of the edit distance, not with the input.
    /// </summary>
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

        /// <summary>The edit script; null when it needs more than <paramref name="maxD" /> edits.</summary>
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

        /// <summary>
        ///     Follows each diagonal step <paramref name="d" /> reaches as far as the lines are equal, keeping its furthest x
        ///     in <paramref name="v" /> (diagonal 0 at <paramref name="offset" />); true, at once, when one reaches the end
        ///     of both sides.
        /// </summary>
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

        /// <summary>The furthest x from <paramref name="x" /> along diagonal <paramref name="k" /> while the lines are equal.</summary>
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

                // The same choice the forward pass made for diagonal k at step d, from step d - 1.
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

    /// <summary>
    ///     Writes the hunks of an edit script: each run of changes with up to <see cref="_ContextLines" /> lines of context
    ///     on either side, joined with the next run when at most twice that many unchanged lines separate them.
    /// </summary>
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

        /// <summary>The end of the hunk whose first change is at <paramref name="index" />, its trailing context included.</summary>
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

        /// <summary>The index of the first change at or after <paramref name="index" />; the op count when there is none.</summary>
        private int NextChange(int index)
        {
            while (index < ops.Count && ops[index].Kind == Kind.Equal)
            {
                index++;
            }

            return index;
        }

        /// <summary>The index of the first unchanged line at or after <paramref name="index" />; the op count when there is none.</summary>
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
