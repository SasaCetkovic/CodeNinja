using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The readline editing keys of the <see cref="LineEditor" />: transpose, kill to either end of the line, and the word
///     moves and deletes, all over the line's grapheme clusters.
/// </summary>
public sealed partial class LineEditor
{
    /// <summary>
    ///     Whether <paramref name="key" /> is <paramref name="letter" /> with the Alt modifier (Meta, or <c>ESC</c> before it),
    ///     not AltGr typing a character on it.
    /// </summary>
    private static bool IsAltKey(ConsoleKeyInfo key, ConsoleKey letter)
    {
        return key.Key == letter && (key.Modifiers & ConsoleModifiers.Alt) != 0 && !IsAltGr(key);
    }

    /// <summary>Whether <paramref name="key" /> has the Alt or the Ctrl modifier: an arrow or Delete that moves or deletes a word.</summary>
    private static bool IsWordKey(ConsoleKeyInfo key)
    {
        return (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) != 0;
    }

    /// <summary>
    ///     After an Esc, reads ahead one key, only when one is available: <c>b</c>, <c>f</c>, <c>d</c> (either case), DEL,
    ///     <c>\b</c>, ←, → or Delete make the Alt key they are sent for (a terminal's Meta), returned in the Esc's place; any
    ///     other key is put back to be read next. Null when nothing was read or the key was put back.
    /// </summary>
    private ConsoleKeyInfo? ReadAltKey()
    {
        if (_keyAvailable is null || (_replay.Count == 0 && !_keyAvailable()))
        {
            return null;
        }

        var next = Next();
        ConsoleKey? key = next.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Delete
            ? next.Key
            : next.KeyChar switch
            {
                'b' or 'B' => ConsoleKey.B,
                'f' or 'F' => ConsoleKey.F,
                'd' or 'D' => ConsoleKey.D,
                '\u007f' or '\b' => ConsoleKey.Backspace,
                _ => null
            };

        if (key is null)
        {
            _replay.Insert(0, next);

            return null;
        }

        return new ConsoleKeyInfo(next.KeyChar, key.Value, shift: false, alt: true, control: false);
    }

    /// <summary>
    ///     Ctrl+T: swaps the grapheme cluster before the cursor with the one at it and moves past both; at the end of the
    ///     line, swaps the two before the cursor. A cursor inside a cluster counts from the next boundary. Two equal clusters
    ///     at the end change nothing.
    /// </summary>
    private KeyEffect Transpose()
    {
        var bounds = ClusterBounds();
        var clusters = bounds.Count - 1;
        var at = bounds.FindIndex(bound => bound >= Cursor);
        if (clusters < 2 || at == 0)
        {
            return KeyEffect.Handled;
        }

        var second = Math.Min(at, clusters - 1);
        var start = bounds[second - 1];
        var middle = bounds[second];
        var end = bounds[second + 1];
        var swapped = Text[..start] + Text[middle..end] + Text[start..middle] + Text[end..];
        if (swapped == Text && Cursor == end)
        {
            return KeyEffect.Handled;
        }

        Text = swapped;
        Cursor = end;

        return KeyEffect.Edited;
    }

    /// <summary>Ctrl+K: deletes from the cursor to the end of the line.</summary>
    private KeyEffect KillToEnd()
    {
        return DeleteRange(Cursor, Text.Length);
    }

    /// <summary>Ctrl+U: deletes from the start of the line to the cursor.</summary>
    private KeyEffect KillToStart()
    {
        return DeleteRange(0, Cursor);
    }

    /// <summary>
    ///     Ctrl+W (<paramref name="shellWord" />: a word is a run of clusters that are not whitespace) or Alt+Backspace (a run
    ///     of letters and digits): deletes the separators before the cursor, then the word before them.
    /// </summary>
    private KeyEffect DeleteWordBackward(bool shellWord)
    {
        return DeleteRange(WordStartBefore(Cursor, shellWord), Cursor);
    }

    /// <summary>Alt+D, Alt+Delete, Ctrl+Delete: deletes the separators at the cursor, then the word after them.</summary>
    private KeyEffect DeleteWordForward()
    {
        return DeleteRange(Cursor, WordEndAfter(Cursor));
    }

    /// <summary>Alt+B, Alt+←, Ctrl+←: moves to the start of the word before the cursor.</summary>
    private KeyEffect MoveWordBackward()
    {
        return MoveCursorIfChanged(WordStartBefore(Cursor, shellWord: false));
    }

    /// <summary>Alt+F, Alt+→, Ctrl+→: moves to the end of the word at or after the cursor.</summary>
    private KeyEffect MoveWordForward()
    {
        return MoveCursorIfChanged(WordEndAfter(Cursor));
    }

    private KeyEffect MoveCursorIfChanged(int cursor)
    {
        return cursor == Cursor ? KeyEffect.Handled : MoveCursor(cursor);
    }

    /// <summary>Deletes the text from <paramref name="start" /> to <paramref name="end" /> and leaves the cursor at <paramref name="start" />.</summary>
    private KeyEffect DeleteRange(int start, int end)
    {
        if (start >= end)
        {
            return KeyEffect.Handled;
        }

        Text = Text.Remove(start, end - start);
        Cursor = start;

        return KeyEffect.Edited;
    }

    /// <summary>
    ///     The start of the word before <paramref name="index" />: separator clusters skipped back, then word clusters. A
    ///     cluster holding <paramref name="index" /> counts as before it.
    /// </summary>
    private int WordStartBefore(int index, bool shellWord)
    {
        var bounds = ClusterBounds();
        var cluster = bounds.FindIndex(bound => bound >= index);
        while (cluster > 0 && !IsWordCluster(bounds[cluster - 1], shellWord))
        {
            cluster--;
        }

        while (cluster > 0 && IsWordCluster(bounds[cluster - 1], shellWord))
        {
            cluster--;
        }

        return bounds[cluster];
    }

    /// <summary>
    ///     The end of the word after <paramref name="index" />: separator clusters skipped forward, then letter-or-digit
    ///     clusters. A cluster holding <paramref name="index" /> counts as after it.
    /// </summary>
    private int WordEndAfter(int index)
    {
        var bounds = ClusterBounds();
        var cluster = bounds.FindLastIndex(bound => bound <= index);
        var last = bounds.Count - 1;
        while (cluster < last && !IsWordCluster(bounds[cluster], shellWord: false))
        {
            cluster++;
        }

        while (cluster < last && IsWordCluster(bounds[cluster], shellWord: false))
        {
            cluster++;
        }

        return bounds[cluster];
    }

    /// <summary>
    ///     Whether the cluster starting at <paramref name="start" /> belongs to a word: its first rune is not whitespace
    ///     (<paramref name="shellWord" />) or is a letter or digit.
    /// </summary>
    private bool IsWordCluster(int start, bool shellWord)
    {
        // A lone surrogate reads as U+FFFD: part of a Ctrl+W word, a separator between Alt words.
        var rune = Rune.TryGetRuneAt(Text, start, out var first) ? first : Rune.ReplacementChar;

        return shellWord ? !Rune.IsWhiteSpace(rune) : Rune.IsLetterOrDigit(rune);
    }

    /// <summary>The start of every grapheme cluster of the line, then its end.</summary>
    private List<int> ClusterBounds()
    {
        var bounds = new List<int>();
        for (var i = 0; i < Text.Length; i += DisplayWidth.ClusterLength(Text.AsSpan(i)))
        {
            bounds.Add(i);
        }

        bounds.Add(Text.Length);

        return bounds;
    }
}
