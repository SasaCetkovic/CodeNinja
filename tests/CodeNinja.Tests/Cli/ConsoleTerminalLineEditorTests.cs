using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class ConsoleTerminalLineEditorTests
{
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);
    private static readonly ConsoleKeyInfo CtrlD = new('\u0004', ConsoleKey.D, false, false, true);
    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);
    private static readonly ConsoleKeyInfo Up = new('\0', ConsoleKey.UpArrow, false, false, false);
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, false, false, false);

    private const string PasteOn = "\u001b[?2004h";
    private const string PasteOff = "\u001b[?2004l";

    private sealed class Keys(params object[] keys)
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new(keys.SelectMany(k => k switch
        {
            string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
            ConsoleKeyInfo key => [key],
            _ => throw new ArgumentException("key")
        }));

        public ConsoleKeyInfo Read() => _keys.Count > 0 ? _keys.Dequeue() : throw new InvalidOperationException("stdin closed");

        public bool Available() => _keys.Count > 0;
    }

    private sealed class CountingSource : ISuggestionSource
    {
        public int Prompts { get; private set; }
        public void BeginPrompt() => Prompts++;
        public SuggestionList? Suggest(string line, int cursor) => null;
    }

    private static ConsoleTerminal Terminal(Keys keys, StringWriter output, List<int> exits) =>
        new(new StringReader("ignored\n"), output, new StringWriter(), onExit: exits.Add, width: 80, readKey: keys.Read);

    /// <summary>A terminal whose line editor takes bracketed paste; each exit records the output written by then.</summary>
    private static ConsoleTerminal PasteTerminal(Keys keys, StringWriter output, List<string> exits) =>
        new(new StringReader("ignored\n"), output, new StringWriter(), onExit: _ => exits.Add(output.ToString()), width: 80,
            readKey: keys.Read, keyAvailable: keys.Available);

    [Fact]
    public void ReadLineRedrawsThePromptAndBeginsEachPromptOnce()
    {
        var output = new StringWriter();
        var exits = new List<int>();
        var source = new CountingSource();
        using var terminal = Terminal(new Keys("ab", Enter, "cd", Enter), output, exits);
        terminal.Suggestions = source;

        terminal.Write("> ");
        Assert.Equal("ab", terminal.ReadLine());
        Assert.StartsWith("> \r> a", output.ToString());
        Assert.Equal(1, source.Prompts);

        terminal.Write("> ");
        Assert.Equal("cd", terminal.ReadLine());
        Assert.Equal(2, source.Prompts);
        Assert.Empty(exits);
    }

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

    [Fact]
    public void ALineSubmittedOnOneReadIsRecalledOnTheNext()
    {
        var output = new StringWriter();
        var exits = new List<int>();
        using var terminal = Terminal(
            new Keys("first", Enter, "second", Enter, Up, Up, Enter, Up, Up, "!", Enter, Up, Up, Up, Down, Enter), output, exits);
        // The history after each read: first, second | …, first | …, second! | the last read moves over it and back.
        Assert.Equal(["first", "second", "first", "second!", "first"], ReadLines(terminal, 5));
        Assert.Contains("> first\u001b[K", output.ToString());
        Assert.Empty(exits);
    }

    [Fact]
    public void BlankAndRepeatedSubmissionsAreNotRecorded()
    {
        var exits = new List<int>();
        using var terminal = Terminal(
            new Keys("a", Enter, Enter, "  ", Enter, "b", Enter, "b", Enter, Up, Up, Enter, Up, Up, Up, Enter), new StringWriter(), exits);
        // The history is a, b: ↑ twice from the draft is a (the second b was not kept). That submit makes it a, b, a,
        // and ↑ three times is the oldest a.
        Assert.Equal(["a", "", "  ", "b", "b", "a", "a"], ReadLines(terminal, 7));
        Assert.Empty(exits);
    }

    [Fact]
    public void ACtrlCClearedLineIsNotRecorded()
    {
        var exits = new List<int>();
        using var terminal = Terminal(new Keys("a", Enter, "typed", CtrlC, "b", Enter, Up, Up, Up, Enter), new StringWriter(), exits);
        Assert.Equal(["a", "b", "a"], ReadLines(terminal, 3));
        Assert.Empty(exits);
    }

    [Fact]
    public void APastedBlockIsRecalledWithItsLineBreaks()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys(Esc, "[200~a\rb", Esc, "[201~", Enter, Up, Enter), output, exits);
        Assert.Equal(["a\nb"], ReadLines(terminal, 1));
        int pasted = output.ToString().Length;
        Assert.Equal(["a\nb"], ReadLines(terminal, 1));
        Assert.Contains("> a↵b", output.ToString()[pasted..]);
        Assert.Empty(exits);
    }

    [Fact]
    public void ThePlainReaderHasNoHistory()
    {
        var output = new StringWriter();
        using var terminal = new ConsoleTerminal(new StringReader("a\n\u001b[A\n"), output, new StringWriter(),
            onExit: _ => { }, width: 80);
        Assert.Equal("a", terminal.ReadLine());
        Assert.Equal("\u001b[A", terminal.ReadLine());
        Assert.Null(terminal.ReadLine());
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void CtrlCOnAnEmptyLineEndsTheSession_ByThrowing_WithoutExitingTheProcess()
    {
        // The first Ctrl+C clears the typed line; the second, on the now empty line, ends the session. The REPL unwinds
        // through its disposal on that exception, and Program maps it to exit code 1.
        var exits = new List<int>();
        using var terminal = Terminal(new Keys("typed", CtrlC, CtrlC), new StringWriter(), exits);
        terminal.Write("> ");
        Assert.Throws<SessionInterruptedException>(() => terminal.ReadLine());
        Assert.Empty(exits);
    }

    [Fact]
    public void TheSessionInterruptIsNoCancellation()
    {
        // Turn and handoff code catches OperationCanceledException; the interrupt must pass through it.
        Assert.False(typeof(OperationCanceledException).IsAssignableFrom(typeof(SessionInterruptedException)));
    }

    [Fact]
    public void CtrlDOnAnEmptyLineIsEndOfInput()
    {
        var exits = new List<int>();
        using var terminal = Terminal(new Keys(CtrlD), new StringWriter(), exits);
        terminal.Write("> ");
        Assert.Null(terminal.ReadLine());
        Assert.Empty(exits);
    }

    [Fact]
    public void AKeyReaderThatFailsIsEndOfInput()
    {
        var exits = new List<int>();
        using var terminal = Terminal(new Keys("partial"), new StringWriter(), exits);
        terminal.Write("> ");
        Assert.Null(terminal.ReadLine());
        Assert.Empty(exits);
    }

    [Fact]
    public void APasteIsOneLineAndPasteModeIsOnOnlyWhileReading()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys(Esc, "[200~a\rb", Esc, "[201~", Enter, "c", Enter), output, exits);

        terminal.Write("> ");
        Assert.Equal("a\nb", terminal.ReadLine());
        Assert.StartsWith("> " + PasteOn, output.ToString());
        Assert.EndsWith("\r\n" + PasteOff, output.ToString());
        Assert.Contains("> a↵b", output.ToString());

        terminal.WriteLine("answer");
        Assert.EndsWith(PasteOff + "answer\n", output.ToString());
        terminal.Write("> ");
        Assert.Equal("c", terminal.ReadLine());
        Assert.Equal(2, output.ToString().Split(PasteOn).Length - 1);
        Assert.EndsWith(PasteOff, output.ToString());
        Assert.Empty(exits);
    }

    private static readonly ConsoleKeyInfo CtrlG = new('\a', ConsoleKey.G, false, false, true);

    [Fact]
    public void TheEditorHookRunsWithPasteModeOffAndItIsSwitchedOnAgainWhenNothingWasSaved()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys("d", CtrlG, Esc, "[200~a\rb", Esc, "[201~", Enter), output, exits);
        string? atHook = null;
        string? given = null;
        terminal.Editor = text => { given = text; atHook = output.ToString(); return null; };

        terminal.Write("> ");
        Assert.Equal("da\nb", terminal.ReadLine());
        Assert.Equal("d", given);
        // While the hook ran, paste mode was off; afterwards it is on again and the paste still arrives as one line.
        Assert.EndsWith("\r" + "\u001b[J" + PasteOff, atHook);
        Assert.Equal(1, atHook!.Split(PasteOn).Length - 1);
        string after = output.ToString()[atHook.Length..];
        Assert.StartsWith(PasteOn + "\r> d", after);
        Assert.Contains("> da↵b", after);
        Assert.EndsWith("\r\n" + PasteOff, output.ToString());
        Assert.Equal(2, output.ToString().Split(PasteOn).Length - 1);
        Assert.Equal(2, output.ToString().Split(PasteOff).Length - 1);
        Assert.Empty(exits);
    }

    [Fact]
    public void TheEditorHooksTextEndsTheReadWithOnePasteOff()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys("d", CtrlG), output, exits);
        string? atHook = null;
        terminal.Editor = _ => { atHook = output.ToString(); return "saved text"; };

        terminal.Write("> ");
        Assert.Equal("saved text", terminal.ReadLine());
        Assert.EndsWith(PasteOff, atHook);
        string after = output.ToString()[atHook!.Length..];
        Assert.Equal(PasteOn + "\r> saved text\u001b[K\u001b[J\r\u001b[12C\r\n" + PasteOff, after);
        Assert.Equal(2, output.ToString().Split(PasteOff).Length - 1);
        Assert.Empty(exits);
    }

    [Fact]
    public void CtrlCOnAnEmptyLineSwitchesPasteModeOffBeforeEndingTheSession()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys(CtrlC), output, exits);
        terminal.Write("> ");
        Assert.Throws<SessionInterruptedException>(() => terminal.ReadLine());
        Assert.EndsWith("\r\n" + PasteOff, output.ToString());
        Assert.Empty(exits);
    }

    [Fact]
    public void CtrlDSwitchesPasteModeOff()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys(CtrlD), output, exits);
        terminal.Write("> ");
        Assert.Null(terminal.ReadLine());
        Assert.EndsWith(PasteOff, output.ToString());
        Assert.Empty(exits);
    }

    [Fact]
    public void AKeyReaderThatFailsSwitchesPasteModeOff()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        // The reader fails mid-paste, with the end marker never read.
        using var terminal = PasteTerminal(new Keys(Esc, "[200~partial"), output, exits);
        terminal.Write("> ");
        Assert.Null(terminal.ReadLine());
        Assert.Equal("> " + PasteOn + PasteOff, output.ToString());
        Assert.Empty(exits);
    }

    [Fact]
    public void WithoutTheKeyAvailableSeamNoPasteModeIsWritten()
    {
        var output = new StringWriter();
        using var terminal = Terminal(new Keys(Esc, "[200~a", Enter), output, []);
        terminal.Write("> ");
        Assert.Equal("[200~a", terminal.ReadLine());
        Assert.DoesNotContain("\u001b[?2004", output.ToString());
    }

    [Fact]
    public void ThePlainReaderWritesNoEscapeSequence()
    {
        var output = new StringWriter();
        using var terminal = new ConsoleTerminal(new StringReader("\u001b[200~a\nb\u001b[201~\n"), output, new StringWriter(),
            onExit: _ => { }, width: 80);
        terminal.Write("> ");
        Assert.Equal("\u001b[200~a", terminal.ReadLine());
        Assert.Equal("b\u001b[201~", terminal.ReadLine());
        Assert.Null(terminal.ReadLine());
        Assert.Equal("> ", output.ToString());
    }
}
