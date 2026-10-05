using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class ConsoleTerminalLineEditorTests
{
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);
    private static readonly ConsoleKeyInfo CtrlD = new('\u0004', ConsoleKey.D, false, false, true);
    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);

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

    [Fact]
    public void CtrlCOnAnEmptyLineExitsWithCodeOne()
    {
        var exits = new List<int>();
        using var terminal = Terminal(new Keys("typed", CtrlC, CtrlC), new StringWriter(), exits);
        terminal.Write("> ");
        Assert.Null(terminal.ReadLine());
        Assert.Equal([1], exits);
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

    [Fact]
    public void CtrlCOnAnEmptyLineSwitchesPasteModeOffBeforeExiting()
    {
        var output = new StringWriter();
        var exits = new List<string>();
        using var terminal = PasteTerminal(new Keys(CtrlC), output, exits);
        terminal.Write("> ");
        Assert.Null(terminal.ReadLine());
        string atExit = Assert.Single(exits);
        Assert.EndsWith("\r\n" + PasteOff, atExit);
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
