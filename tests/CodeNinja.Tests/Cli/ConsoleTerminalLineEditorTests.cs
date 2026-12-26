using CodeNinja.Cli;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Cli;

public sealed class ConsoleTerminalLineEditorTests
{
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);
    private static readonly ConsoleKeyInfo CtrlD = new('\u0004', ConsoleKey.D, false, false, true);
    private static readonly ConsoleKeyInfo CtrlG = new('\a', ConsoleKey.G, false, false, true);
    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);
    private static readonly ConsoleKeyInfo Up = new('\0', ConsoleKey.UpArrow, false, false, false);

    private const string PasteOn = "\u001b[?2004h\u001b[>4;1m";
    private const string PasteOff = "\u001b[>4;0m\u001b[?2004l";

    private static readonly object[] Pasted = [Esc, "[200~a\rb", Esc, "[201~"];

    private sealed class Keys(params object[] keys)
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new(keys.SelectMany(Flatten).SelectMany(k => k switch
        {
            string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
            ConsoleKeyInfo key => [key],
            _ => throw new ArgumentException("key")
        }));

        private static IEnumerable<object> Flatten(object item) => item is object[] nested ? nested.SelectMany(Flatten) : [item];

        public ConsoleKeyInfo Read() => _keys.Count > 0 ? _keys.Dequeue() : throw new InvalidOperationException("stdin closed");

        public bool Available() => _keys.Count > 0;

        /// <summary>Every key still queued, in order.</summary>
        public IEnumerable<ConsoleKeyInfo> Drain()
        {
            while (_keys.Count > 0) yield return _keys.Dequeue();
        }
    }

    /// <summary>A terminal whose line editor takes bracketed paste, as on a real console.</summary>
    private static ConsoleTerminal Terminal(Keys keys, StringWriter output, List<int> exits) =>
        new(new StringReader("ignored\n"), output, new StringWriter(), onExit: exits.Add, width: 80, readKey: keys.Read,
            keyAvailable: keys.Available);

    /// <summary>Reads <paramref name="count"/> lines of <paramref name="terminal"/>, each after a <c>&gt; </c> prompt.</summary>
    private static List<string?> ReadLines(ConsoleTerminal terminal, int count)
    {
        var lines = new List<string?>();
        for (int i = 0; i < count; i++)
        {
            terminal.Write("> ");
            lines.Add(terminal.ReadLine());
            terminal.WriteLine();
        }
        return lines;
    }

    private static int Count(string output, string sequence) => output.Split(sequence).Length - 1;

    [Fact]
    public void HistoryAcrossReadsKeepsSubmittedLinesAndPastes_SkippingBlankRepeatedAndCtrlCClearedLines()
    {
        var output = new StringWriter();
        var exits = new List<int>();
        using var terminal = Terminal(new Keys(
            "first", Enter, "second", Enter, "second", Enter, Enter, "  ", Enter,
            // The history is first, second: the repeated and blank lines were not kept, nor the cleared one.
            "typed", CtrlC, Up, Up, Enter,
            Pasted, Enter,
            // first, second, first, the paste: it is recalled with its line break, and the repeat is not kept.
            Up, Enter, Up, Up, Up, Enter), output, exits);

        Assert.Equal(["first", "second", "second", "", "  ", "first", "a\nb"], ReadLines(terminal, 7));
        int pasted = output.ToString().Length;
        Assert.Equal(["a\nb", "second"], ReadLines(terminal, 2));
        Assert.Contains("> a\u001b[K\r\n  b", output.ToString()[pasted..]);
        Assert.Empty(exits);
    }

    [Fact]
    public void PasteModeIsOnOnlyWhileReading_OffOnEveryWayOutAndWhileTheCtrlGHookRuns()
    {
        var exits = new List<int>();

        // A submitted line: on for the read, off when the line ends, before the answer.
        var output = new StringWriter();
        using (var terminal = Terminal(new Keys(Pasted, Enter), output, exits))
        {
            terminal.Write("> ");
            Assert.Equal("a\nb", terminal.ReadLine());
            Assert.StartsWith("> " + PasteOn, output.ToString());
            Assert.EndsWith("\r\n" + PasteOff, output.ToString());
            terminal.WriteLine("answer");
            Assert.EndsWith(PasteOff + "answer" + Environment.NewLine, output.ToString());
        }

        // Ctrl+C on an empty line ends the session; Ctrl+D, and a key reader failing mid-paste, end input.
        foreach (var (keys, interrupts) in new[] { (new Keys(CtrlC), true), (new Keys(CtrlD), false), (new Keys(Esc, "[200~partial"), false) })
        {
            output = new StringWriter();
            using var terminal = Terminal(keys, output, exits);
            terminal.Write("> ");
            if (interrupts) Assert.Throws<SessionInterruptedException>(() => terminal.ReadLine());
            else Assert.Null(terminal.ReadLine());
            Assert.EndsWith(PasteOff, output.ToString());
            Assert.Equal(1, Count(output.ToString(), PasteOn));
        }

        // Ctrl+G with nothing saved: off while the hook runs, on again after it, so a paste still arrives as one line.
        output = new StringWriter();
        using (var terminal = Terminal(new Keys("d", CtrlG, Pasted, Enter), output, exits))
        {
            string? atHook = null;
            string? given = null;
            terminal.Editor = text => { given = text; atHook = output.ToString(); return null; };
            terminal.Write("> ");
            Assert.Equal("da\nb", terminal.ReadLine());
            Assert.Equal("d", given);
            Assert.EndsWith(PasteOff, atHook);
            Assert.Equal(1, Count(atHook!, PasteOn));
            Assert.StartsWith(PasteOn, output.ToString()[atHook!.Length..]);
            Assert.EndsWith(PasteOff, output.ToString());
            Assert.Equal((2, 2), (Count(output.ToString(), PasteOn), Count(output.ToString(), PasteOff)));
        }

        // Ctrl+G with a saved text: it ends the read with one more off.
        output = new StringWriter();
        using (var terminal = Terminal(new Keys("d", CtrlG), output, exits))
        {
            terminal.Editor = _ => "saved text";
            terminal.Write("> ");
            Assert.Equal("saved text", terminal.ReadLine());
            Assert.EndsWith(PasteOff, output.ToString());
            Assert.Equal((2, 2), (Count(output.ToString(), PasteOn), Count(output.ToString(), PasteOff)));
        }

        Assert.Empty(exits);
    }

    [Fact]
    public void APreemptedPromptRead_KeepsTheDraft_WhichOnlyTheNextPromptReadStartsWith()
    {
        var keys = new Queue<ConsoleKeyInfo>(new Keys("fix").Drain());
        var output = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader(""), output, new StringWriter(), onExit: _ => { }, width: 80,
            readKey: () => keys.Count > 0 ? keys.Dequeue() : throw new InvalidOperationException("stdin closed"), keyAvailable: () => keys.Count > 0);

        terminal.Write("> ");
        var preempted = terminal.ReadPromptLine(() => keys.Count == 0);
        Assert.Equal(new PromptRead(null, Preempted: true), preempted);

        // An offer's read does not take the draft.
        foreach (var key in new Keys("y", Enter).Drain()) keys.Enqueue(key);
        Assert.Equal("y", terminal.ReadLine());

        foreach (var key in new Keys(" it", Enter).Drain()) keys.Enqueue(key);
        terminal.Write("> ");
        Assert.Equal(new PromptRead("fix it", Preempted: false), terminal.ReadPromptLine(() => false));
    }

    [Fact]
    public void DraftKeysOnlyOperateOnEmptyPromptsAndDiscardDoesNotSubmit()
    {
        var recall = new ConsoleKeyInfo('\u0012', ConsoleKey.R, false, false, true);
        var discard = new ConsoleKeyInfo('\u0018', ConsoleKey.X, false, false, true);
        var drafts = new MidTurnInbox();
        drafts.Enqueue(new(MidTurnInputKind.FollowUp, "/edit"));
        drafts.Enqueue(new(MidTurnInputKind.Steer, "  first\nlast  "));
        drafts.SaveDrafts();
        var output = new StringWriter();
        using var terminal = Terminal(new Keys(recall, discard, Enter, "typing", recall, discard, Enter,
            discard, recall, "!", Enter, Up, Up, Enter), output, []);

        Assert.Equal("", terminal.ReadLine()); // Neither key is active in an offer.
        Assert.Equal("typing", terminal.ReadPromptLine(() => false, drafts).Line);
        Assert.Contains("2 unsent drafts.", drafts.Hint);
        Assert.Equal("  first\nlast  !", terminal.ReadPromptLine(() => false, drafts).Line);
        Assert.Contains("Draft discarded. 1 unsent draft.", output.ToString());
        Assert.Null(drafts.Hint);
        Assert.Equal("typing", terminal.ReadLine()); // /edit never entered history.
    }

    [Fact]
    public void SetHistory_ReplacesHistory_SkipsBlankAndConsecutiveDuplicates_AndRecallsMultiLineWithUpArrow()
    {
        var output = new StringWriter();
        var exits = new List<int>();
        using var terminal = Terminal(new Keys(
            "before", Enter,
            Up, Enter,
            Up, Up, Enter,
            // Read 2 appended "line 1\nline 2", so history is [first, line 1\nline 2, third, line 1\nline 2];
            // 5 Ups stop at the oldest entry ("first"), confirming "before" was replaced.
            Up, Up, Up, Up, Up, Enter), output, exits);

        Assert.Equal(["before"], ReadLines(terminal, 1));

        // Replaces prior history, drops blanks and consecutive duplicates, and preserves multi-line prompts.
        terminal.SetHistory(["", "  ", "first", "first", "line 1\nline 2", "line 1\nline 2", "third"]);

        Assert.Equal(["third", "line 1\nline 2", "first"], ReadLines(terminal, 3));
        Assert.Contains("> line 1\u001b[K\r\n  line 2", output.ToString());
        Assert.Empty(exits);
    }
}
