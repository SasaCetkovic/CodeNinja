using System.Text;

namespace CodeNinja.Cli;

public sealed partial class LineEditor
{
    // AltGr can produce a printable character with the Alt modifier set.
    private static bool IsAltKey(ConsoleKeyInfo key, ConsoleKey letter)
    {
        return key.Key == letter && (key.Modifiers & ConsoleModifiers.Alt) != 0 && !IsAltGr(key);
    }

    private static bool IsWordKey(ConsoleKeyInfo key)
    {
        return (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) != 0;
    }

    // Some terminals prefix Alt keys with Esc. Waiting for the next key would block a standalone Esc.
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

    private KeyEffect KillToEnd()
    {
        return DeleteRange(Cursor, Text.Length);
    }

    private KeyEffect KillToStart()
    {
        return DeleteRange(0, Cursor);
    }

    private KeyEffect DeleteWordBackward(bool shellWord)
    {
        return DeleteRange(WordStartBefore(Cursor, shellWord), Cursor);
    }

    private KeyEffect DeleteWordForward()
    {
        return DeleteRange(Cursor, WordEndAfter(Cursor));
    }

    private KeyEffect MoveWordBackward()
    {
        return MoveCursorIfChanged(WordStartBefore(Cursor, shellWord: false));
    }

    private KeyEffect MoveWordForward()
    {
        return MoveCursorIfChanged(WordEndAfter(Cursor));
    }

    private KeyEffect MoveCursorIfChanged(int cursor)
    {
        return cursor == Cursor ? KeyEffect.Handled : MoveCursor(cursor);
    }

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

    private bool IsWordCluster(int start, bool shellWord)
    {
        // A lone surrogate reads as U+FFFD: part of a Ctrl+W word, a separator between Alt words.
        var rune = Rune.TryGetRuneAt(Text, start, out var first) ? first : Rune.ReplacementChar;

        return shellWord ? !Rune.IsWhiteSpace(rune) : Rune.IsLetterOrDigit(rune);
    }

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
