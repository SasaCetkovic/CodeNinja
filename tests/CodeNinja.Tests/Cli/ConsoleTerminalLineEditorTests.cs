using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class ConsoleTerminalLineEditorTests
{
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);
    private static readonly ConsoleKeyInfo CtrlD = new('\u0004', ConsoleKey.D, false, false, true);

    private sealed class Keys(params object[] keys)
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new(keys.SelectMany(k => k switch
        {
            string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
            ConsoleKeyInfo key => [key],
            _ => throw new ArgumentException("key")
        }));

        public ConsoleKeyInfo Read() => _keys.Count > 0 ? _keys.Dequeue() : throw new InvalidOperationException("stdin closed");
    }

    private sealed class CountingSource : ISuggestionSource
    {
        public int Prompts { get; private set; }
        public void BeginPrompt() => Prompts++;
        public SuggestionList? Suggest(string line, int cursor) => null;
    }

    private static ConsoleTerminal Terminal(Keys keys, StringWriter output, List<int> exits) =>
        new(new StringReader("ignored\n"), output, new StringWriter(), onExit: exits.Add, width: 80, readKey: keys.Read);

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
}
