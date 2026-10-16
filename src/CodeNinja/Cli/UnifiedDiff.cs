using System.Buffers;
using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The hunks of a unified diff between two texts of one file, for display (FR21): <c>@@ -a,b +c,d @@</c> headers (a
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

        var oldLines = SplitLines(before);
        var newLines = SplitLines(after);
        var ops = Script(before, oldLines, after, newLines);

        return Hunks(ops, before, oldLines, after, newLines);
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

    private static List<Op> Script(string before, List<Range> oldLines, string after, List<Range> newLines)
    {
        // Equal lines share one id, so the search compares integers. Lines are looked up as spans: only a line not
        // seen before becomes a string, as its key.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
        var a = new int[oldLines.Count];
        for (var i = 0; i < a.Length; i++)
        {
            a[i] = Id(ids, before.AsSpan()[oldLines[i]]);
        }

        var b = new int[newLines.Count];
        for (var j = 0; j < b.Length; j++)
        {
            b[j] = Id(ids, after.AsSpan()[newLines[j]]);
        }

        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix &&
               a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix]) suffix++;

        var ops = new List<Op>(a.Length + b.Length);
        for (var i = 0; i < prefix; i++)
        {
            ops.Add(new Op(Kind.Equal, i, i));
        }

        int aEnd = a.Length - suffix, bEnd = b.Length - suffix;
        var middle = Myers(a, prefix, aEnd, b, prefix, bEnd, _MaxEditDistance);
        if (middle == null)
        {
            for (var i = prefix; i < aEnd; i++)
            {
                ops.Add(new Op(Kind.Delete, i, -1));
            }

            for (var j = prefix; j < bEnd; j++)
            {
                ops.Add(new Op(Kind.Insert, -1, j));
            }
        }
        else
        {
            ops.AddRange(middle);
        }

        for (var i = 0; i < suffix; i++)
        {
            ops.Add(new Op(Kind.Equal, aEnd + i, bEnd + i));
        }

        return GroupChanges(ops);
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
    ///     A shortest edit script for <c>a[aStart..aEnd)</c> → <c>b[bStart..bEnd)</c> (Myers, "An O(ND) Difference Algorithm
    ///     and Its Variations", 1986); null when it needs more than <paramref name="maxD" /> edits. Only the diagonals a step
    ///     can reach are kept per step, so memory grows with the square of the edit distance, not with the input.
    /// </summary>
    private static List<Op>? Myers(int[] a, int aStart, int aEnd, int[] b, int bStart, int bEnd, int maxD)
    {
        int n = aEnd - aStart, m = bEnd - bStart;
        var limit = Math.Min(maxD, n + m);
        var offset = limit + 1;
        var v = new int[2 * limit + 3];

        // trace[d][k + d]: the furthest x on diagonal k after step d.
        var trace = new List<int[]>();
        for (var d = 0; d <= limit; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1])
                    ? v[offset + k + 1]
                    : v[offset + k - 1] + 1;

                var y = x - k;
                while (x < n && y < m && a[aStart + x] == b[bStart + y])
                {
                    x++;
                    y++;
                }

                v[offset + k] = x;
                if (x >= n && y >= m)
                {
                    trace.Add(Window(v, offset, d));

                    return Backtrack(trace, n, m, aStart, bStart);
                }
            }

            trace.Add(Window(v, offset, d));
        }

        return null;
    }

    private static int[] Window(int[] v, int offset, int d)
    {
        var window = new int[2 * d + 1];
        Array.Copy(v, offset - d, window, 0, window.Length);

        return window;
    }

    private static List<Op> Backtrack(List<int[]> trace, int n, int m, int aStart, int bStart)
    {
        var reversed = new List<Op>();
        int x = n, y = m;
        for (var d = trace.Count - 1; d > 0; d--)
        {
            var previous = trace[d - 1];
            var k = x - y;

            // The same choice the forward pass made for diagonal k at step d, from step d - 1.
            var prevK = k == -d || (k != d && previous[k - 1 + d - 1] < previous[k + 1 + d - 1]) ? k + 1 : k - 1;
            var prevX = previous[prevK + d - 1];
            var prevY = prevX - prevK;
            while (x > prevX && y > prevY)
            {
                x--;
                y--;
                reversed.Add(new Op(Kind.Equal, aStart + x, bStart + y));
            }

            if (x == prevX)
            {
                reversed.Add(new Op(Kind.Insert, -1, bStart + prevY));
            }
            else
            {
                reversed.Add(new Op(Kind.Delete, aStart + prevX, -1));
            }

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

    private static List<string> Hunks(List<Op> ops, string before, List<Range> oldLines, string after, List<Range> newLines)
    {
        // Line positions before each op, so a hunk's ranges are differences of these counters.
        var oldBefore = new int[ops.Count + 1];
        var newBefore = new int[ops.Count + 1];
        for (var i = 0; i < ops.Count; i++)
        {
            oldBefore[i + 1] = oldBefore[i] + (ops[i].Kind == Kind.Insert ? 0 : 1);
            newBefore[i + 1] = newBefore[i] + (ops[i].Kind == Kind.Delete ? 0 : 1);
        }

        var lines = new List<string>();
        var index = 0;
        while (index < ops.Count)
        {
            while (index < ops.Count && ops[index].Kind == Kind.Equal) index++;

            if (index == ops.Count)
            {
                break;
            }

            var start = Math.Max(0, index - _ContextLines);
            var end = index;
            while (true)
            {
                while (end < ops.Count && ops[end].Kind != Kind.Equal) end++;
                var equalRun = 0;
                while (end + equalRun < ops.Count && ops[end + equalRun].Kind == Kind.Equal) equalRun++;
                var more = end + equalRun < ops.Count;
                if (more && equalRun <= 2 * _ContextLines)
                {
                    end += equalRun;

                    continue;
                }

                end = Math.Min(ops.Count, end + _ContextLines);

                break;
            }

            lines.Add(Header(oldBefore[start], oldBefore[end] - oldBefore[start],
                newBefore[start], newBefore[end] - newBefore[start]));

            for (var i = start; i < end; i++)
            {
                var op = ops[i];
                var line = op.Kind == Kind.Insert ? after.AsSpan()[newLines[op.New]] : before.AsSpan()[oldLines[op.Old]];
                var prefix = op.Kind switch { Kind.Delete => "-", Kind.Insert => "+", _ => " " };
                lines.Add(Shown(prefix, WithoutBreak(line)));
                if (!line.EndsWith('\n'))
                {
                    lines.Add(_NoNewlineMarker);
                }
            }

            index = end;
        }

        return lines;
    }

    private static string Header(int oldStart, int oldCount, int newStart, int newCount)
    {
        return "@@ -" + Range(oldStart, oldCount) + " +" + Range(newStart, newCount) + " @@";
    }

    private static string Range(int start, int count)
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
        return line.EndsWith("\r\n") ? line[..^2]
            : line.EndsWith('\n') ? line[..^1]
            : line;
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
            var pair = i + 1 < content.Length && char.IsSurrogatePair(content[i], content[i + 1]);
            var category = pair
                ? CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(content[i], content[i + 1]))
                : CharUnicodeInfo.GetUnicodeCategory(content[i]);
            var width = pair ? 2 : 1;
            if (content[i] != '\t' && category is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(content.Slice(i, width));
            }

            i += width;
        }

        return builder.ToString();
    }

    private enum Kind
    {
        Equal,
        Delete,
        Insert
    }

    private readonly record struct Op(Kind Kind, int Old, int New);
}