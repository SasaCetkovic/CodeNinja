using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Skills;

namespace CodeNinja.Tests.Cli;

public sealed class LineEditorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-line-editor-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Tab = new('\t', ConsoleKey.Tab, false, false, false);
    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);
    private static readonly ConsoleKeyInfo Up = new('\0', ConsoleKey.UpArrow, false, false, false);
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, false, false, false);
    private static readonly ConsoleKeyInfo Left = new('\0', ConsoleKey.LeftArrow, false, false, false);
    private static readonly ConsoleKeyInfo Right = new('\0', ConsoleKey.RightArrow, false, false, false);
    private static readonly ConsoleKeyInfo Home = new('\0', ConsoleKey.Home, false, false, false);
    private static readonly ConsoleKeyInfo End = new('\0', ConsoleKey.End, false, false, false);
    private static readonly ConsoleKeyInfo Backspace = new('\u007f', ConsoleKey.Backspace, false, false, false);
    private static readonly ConsoleKeyInfo Delete = new('\0', ConsoleKey.Delete, false, false, false);
    private static readonly ConsoleKeyInfo CtrlA = new('\u0001', ConsoleKey.A, false, false, true);
    private static readonly ConsoleKeyInfo CtrlE = new('\u0005', ConsoleKey.E, false, false, true);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);
    private static readonly ConsoleKeyInfo CtrlD = new('\u0004', ConsoleKey.D, false, false, true);

    private static IEnumerable<ConsoleKeyInfo> Type(string text) => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false));

    /// <summary>Thrown when the keys run out, so a test can inspect the editor mid-line.</summary>
    private sealed class OutOfKeys : Exception;

    private sealed class Run
    {
        private readonly Queue<ConsoleKeyInfo> _keys;
        public StringBuilder Output { get; } = new();
        public int Width { get; set; } = 80;
        public Action<int>? OnKey { get; set; }
        public LineEditor Editor { get; }

        public Run(ISuggestionSource? source, IEnumerable<object> keys)
        {
            _keys = new Queue<ConsoleKeyInfo>(keys.SelectMany(k => k switch
            {
                string text => Type(text),
                ConsoleKeyInfo key => [key],
                _ => throw new ArgumentException("key")
            }));
            int read = 0;
            Editor = new LineEditor(() =>
            {
                if (_keys.Count == 0) throw new OutOfKeys();
                OnKey?.Invoke(++read);
                return _keys.Dequeue();
            }, text => Output.Append(text), () => Width, source);
        }

        public (LineEditorOutcome Outcome, string? Line) Read(string prompt = "> ") => Editor.ReadLine(prompt);

        /// <summary>Feeds every key, then returns the editor still reading.</summary>
        public LineEditor Pause(string prompt = "> ")
        {
            Assert.Throws<OutOfKeys>(() => Editor.ReadLine(prompt));
            return Editor;
        }
    }

    private static Run Keys(ISuggestionSource? source, params object[] keys) => new(source, keys);

    private sealed class FixedSource(Func<string, int, SuggestionList?> suggest) : ISuggestionSource
    {
        public int Prompts { get; private set; }
        public bool FailBeginPrompt { get; init; }
        public void BeginPrompt()
        {
            Prompts++;
            if (FailBeginPrompt) throw new InvalidOperationException("broken");
        }
        public SuggestionList? Suggest(string line, int cursor) => suggest(line, cursor);
    }

    private ReplSuggestions Suggestions(params string[] skills)
    {
        string project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        foreach (string skill in skills)
        {
            string folder = Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", skill)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {skill}\ndescription: The {skill} skill\n---\nbody");
        }
        var catalog = SkillCatalog.Discover(project, userHomeOverride: Path.Combine(_root, "home"),
            xdgConfigHomeOverride: Path.Combine(_root, "config"));
        var settings = new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["alpha"] = new(ModelId: "alpha-model"),
            ["beta"] = new(ModelId: "beta-model")
        });
        return new ReplSuggestions(project, settings, () => catalog, _ => true, Path.Combine(_root, "sessions"),
            () => null, new SensitiveFiles(project),
            _ => Task.FromResult(new List<string>
            {
                Path.Combine(project, "src", "CodeNinja", "Cli", "Repl.cs"),
                Path.Combine(project, "src", "CodeNinja", "Cli", "ReplSuggestions.cs"),
                Path.Combine(project, "README.md")
            }));
    }

    [Fact]
    public void PrintableKeysInsertAndEditingKeysMoveAndDelete()
    {
        var run = Keys(null, "abc", Left, Left, "X", Home, "Y", End, "Z", Backspace, CtrlA, Delete, CtrlE, "!",
            Left, Right, Enter);
        var (outcome, line) = run.Read();
        Assert.Equal(LineEditorOutcome.Submitted, outcome);
        Assert.Equal("aXbc!", line);
    }

    [Fact]
    public void BackspaceAtStartAndDeleteAtEndChangeNothing()
    {
        var run = Keys(null, "ab", Delete, Home, Backspace, Enter);
        Assert.Equal("ab", run.Read().Line);
    }

    [Fact]
    public void EditingKeysStepOverASurrogatePairAsOneCharacter()
    {
        const string emoji = "\U0001F977";
        Assert.Equal(1, Keys(null, "a" + emoji + "b", Left, Left).Pause().Cursor);
        Assert.Equal(3, Keys(null, "a" + emoji + "b", Home, Right, Right).Pause().Cursor);
        Assert.Equal("ab", Keys(null, "a" + emoji + "b", Left, Backspace, Enter).Read().Line);
        Assert.Equal("ab", Keys(null, "a" + emoji + "b", Home, Right, Delete, Enter).Read().Line);
        Assert.Equal("a" + emoji + "xb", Keys(null, "a" + emoji + "b", Home, Right, Right, "x", Enter).Read().Line);
    }

    [Fact]
    public void EditingKeysStepOverACombiningMarkSequenceAsOneCluster()
    {
        const string cluster = "e\u0301\u0302";
        const string text = "a" + cluster + "b";
        Assert.Equal(1, Keys(null, text, Left, Left).Pause().Cursor);
        Assert.Equal(4, Keys(null, text, Home, Right, Right).Pause().Cursor);
        Assert.Equal("ab", Keys(null, text, Left, Backspace, Enter).Read().Line);
        Assert.Equal("ab", Keys(null, text, Home, Right, Delete, Enter).Read().Line);
        Assert.Equal("a" + cluster + "xb", Keys(null, text, Home, Right, Right, "x", Enter).Read().Line);
    }

    [Fact]
    public void EditingKeysStepOverAnEmojiZwjSequenceAsOneCluster()
    {
        const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        const string text = "a" + family + "b";
        Assert.Equal(8, family.Length);
        Assert.Equal(1, Keys(null, text, Left, Left).Pause().Cursor);
        Assert.Equal(9, Keys(null, text, Home, Right, Right).Pause().Cursor);
        Assert.Equal("ab", Keys(null, text, Left, Backspace, Enter).Read().Line);
        Assert.Equal("ab", Keys(null, text, Home, Right, Delete, Enter).Read().Line);
        Assert.Equal("a" + family + "xb", Keys(null, text, Home, Right, Right, "x", Enter).Read().Line);
    }

    [Fact]
    public void EditingKeysFromInsideAClusterStepToItsBoundaries()
    {
        // A letter typed before a bare mark joins it, leaving the cursor between the two.
        Assert.Equal(1, Keys(null, "\u0301x", Home, "e").Pause().Cursor);
        Assert.Equal(0, Keys(null, "\u0301x", Home, "e", Left).Pause().Cursor);
        Assert.Equal(2, Keys(null, "\u0301x", Home, "e", Right).Pause().Cursor);
        var backspace = Keys(null, "\u0301x", Home, "e", Backspace).Pause();
        Assert.Equal(("\u0301x", 0), (backspace.Text, backspace.Cursor));
        var delete = Keys(null, "\u0301x", Home, "e", Delete).Pause();
        Assert.Equal(("ex", 1), (delete.Text, delete.Cursor));
    }

    [Fact]
    public void EditingKeysAtTheLineEdgesChangeNothing()
    {
        var empty = Keys(null, Backspace, Delete, Left, Right).Pause();
        Assert.Equal((string.Empty, 0), (empty.Text, empty.Cursor));
        var start = Keys(null, "e\u0301x", Home, Left, Backspace).Pause();
        Assert.Equal(("e\u0301x", 0), (start.Text, start.Cursor));
        var end = Keys(null, "e\u0301x", Right, Delete).Pause();
        Assert.Equal(("e\u0301x", 3), (end.Text, end.Cursor));
    }

    [Fact]
    public void PrintableKeysWithAltInsertNothing()
    {
        var altB = new ConsoleKeyInfo('b', ConsoleKey.B, false, true, false);
        Assert.Equal("ac", Keys(null, "a", altB, "c", Enter).Read().Line);
    }

    [Fact]
    public void AThrowingSourceShowsNoListAndTheLineStillWorks()
    {
        var source = new FixedSource((_, _) => throw new InvalidOperationException("broken"))
        {
            FailBeginPrompt = true
        };
        var run = Keys(source, "/pro", Tab, Enter);
        Assert.Equal((LineEditorOutcome.Submitted, "/pro"), run.Read());
        Assert.Null(run.Editor.List);
    }

    [Fact]
    public void CtrlDOnAnEmptyLineEndsInputAndIsIgnoredOtherwise()
    {
        Assert.Equal((LineEditorOutcome.EndOfInput, (string?)null), Keys(null, CtrlD).Read());
        Assert.Equal((LineEditorOutcome.Submitted, "ab"), Keys(null, "ab", CtrlD, Enter).Read());
    }

    [Fact]
    public void CtrlCClearsATypedLineThenInterruptsOnTheEmptyOne()
    {
        var cleared = Keys(null, "some text", CtrlC).Pause();
        Assert.Equal("", cleared.Text);
        Assert.Equal(0, cleared.Cursor);

        var run = Keys(null, "some text", CtrlC, CtrlC);
        Assert.Equal((LineEditorOutcome.Interrupted, (string?)null), run.Read());
    }

    [Fact]
    public void CtrlCHidesTheList()
    {
        var editor = Keys(Suggestions(), "/pro", CtrlC).Pause();
        Assert.Null(editor.List);
        Assert.Equal("", editor.Text);
    }

    [Fact]
    public void SlashListsBuiltInCommandsThenSkillsWithTheFirstHighlighted()
    {
        var editor = Keys(Suggestions("review-guide"), "/").Pause();
        var list = Assert.IsType<SuggestionList>(editor.List);
        Assert.Equal(ReplSuggestions.Commands.Select(c => c.Item).Append("/review-guide"), list.Items.Select(i => i.Item));
        Assert.Equal(0, editor.Highlight);
        Assert.Equal(0, editor.Top);

        // The skill shows once the filter leaves room for it.
        var filtered = Keys(Suggestions("review-guide"), "/r").Pause();
        Assert.Equal(["/resume", "/reasoning", "/review-guide"], filtered.List!.Items.Select(i => i.Item));
    }

    [Fact]
    public void TheListShowsEightRowsAndScrollsToKeepTheHighlightVisible()
    {
        var run = Keys(Suggestions("review-guide"), "/");
        run.Pause();
        string first = run.Output.ToString();
        Assert.Equal(LineEditor.MaxRows, Rows(first).Length);
        Assert.DoesNotContain("/review-guide", first);

        var down = Keys(Suggestions("review-guide"), "/", Down, Down, Down, Down, Down, Down, Down, Down);
        var editor = down.Pause();
        Assert.Equal(8, editor.Highlight);
        Assert.Equal("/review-guide", editor.List!.Items[editor.Highlight].Item);
        Assert.Equal(1, editor.Top);
        string[] rows = Rows(down.Output.ToString());
        Assert.Equal(LineEditor.MaxRows, rows.Length);
        Assert.StartsWith("/mode", rows[0]);
        Assert.StartsWith("\u001b[7m/review-guide", rows[^1]);
        Assert.Equal("/review-guide ", Keys(Suggestions("review-guide"), "/", Down, Down, Down, Down, Down, Down, Down, Down, Tab, Enter).Read().Line);

        // Wrapping goes to the bottom and back to the top.
        var up = Keys(Suggestions("review-guide"), "/", Up).Pause();
        Assert.Equal((8, 1), (up.Highlight, up.Top));
        var back = Keys(Suggestions("review-guide"), "/", Up, Down).Pause();
        Assert.Equal((0, 0), (back.Highlight, back.Top));
    }

    /// <summary>The list rows of the last redraw.</summary>
    private static string[] Rows(string output)
    {
        int start = output.LastIndexOf("\r> ", StringComparison.Ordinal);
        int end = output.IndexOf("\u001b[J", start, StringComparison.Ordinal);
        return output[start..end].Split("\r\n").Skip(1).Select(row => row.Replace("\u001b[K", "")).ToArray();
    }

    [Fact]
    public void TabAcceptsACommandAndTheListSwitchesToItsArguments()
    {
        var editor = Keys(Suggestions(), "/pro", Tab).Pause();
        Assert.Equal("/profile ", editor.Text);
        Assert.Equal(9, editor.Cursor);
        Assert.Equal(["alpha", "beta"], editor.List!.Items.Select(i => i.Item));
        Assert.Equal("alpha-model", editor.List.Items[0].Description);
    }

    [Fact]
    public void FilteringIsCaseInsensitive()
    {
        var editor = Keys(Suggestions(), "/PRO").Pause();
        Assert.Equal(["/profile"], editor.List!.Items.Select(i => i.Item));
    }

    [Fact]
    public void EnterSubmitsWhenTheTokenEqualsTheHighlightedItemAndAcceptsOtherwise()
    {
        Assert.Equal("/help", Keys(Suggestions(), "/help", Enter).Read().Line);

        var accepted = Keys(Suggestions(), "/he", Enter).Pause();
        Assert.Equal("/help ", accepted.Text);
        Assert.Null(accepted.List);

        Assert.Equal("/mode plan ", Keys(Suggestions(), "/mo", Enter, "p", Enter, Enter).Read().Line);
    }

    [Fact]
    public void ArrowsMoveTheHighlightAndWrap()
    {
        var editor = Keys(Suggestions(), "/mode ", Down, Down, Down, Up).Pause();
        Assert.Equal(2, editor.Highlight);
        Assert.Equal("/mode edit ", Keys(Suggestions(), "/mode ", Up, Tab, Enter).Read().Line);
    }

    [Fact]
    public void EscHidesTheListUntilTheTokenChanges()
    {
        var hidden = Keys(Suggestions(), "/", Esc).Pause();
        Assert.Null(hidden.List);

        var moved = Keys(Suggestions(), "/", Esc, Left, Right).Pause();
        Assert.Null(moved.List);

        var back = Keys(Suggestions(), "/", Esc, "h").Pause();
        Assert.Equal(["/help"], back.List!.Items.Select(i => i.Item));

        // With the list hidden, Enter submits and Tab does nothing.
        Assert.Equal("/", Keys(Suggestions(), "/", Esc, Tab, Enter).Read().Line);
    }

    [Fact]
    public void NoMatchShowsNoListAndEnterSubmits()
    {
        var editor = Keys(Suggestions(), "/zzz").Pause();
        Assert.Null(editor.List);
        Assert.Equal("/zzz", Keys(Suggestions(), "/zzz", Enter).Read().Line);
    }

    [Fact]
    public void AcceptingAFileReplacesTheAtQueryWithTheRelativePath()
    {
        Assert.Equal("see src/CodeNinja/Cli/Repl.cs and more",
            Keys(Suggestions(), "see  and more", Home, Right, Right, Right, Right, "@src/Repl", Tab, Enter).Read().Line);
    }

    [Fact]
    public void TheListIsErasedBeforeTheLineIsSubmittedAndTheLineStays()
    {
        var run = Keys(Suggestions(), "/help", Enter);
        run.Read();
        string output = run.Output.ToString();
        Assert.Contains("\r\n\u001b[7m/help  Show the commands\u001b[0m", output);
        Assert.EndsWith("\r> /help\u001b[K\u001b[J\r\u001b[7C\r\n", output);
    }

    [Fact]
    public void RowsAreSafeCutToTheWidthAndTheHighlightedOneIsInverse()
    {
        var source = new FixedSource((line, _) => line.Length == 0 ? null : new SuggestionList(0, line.Length,
        [
            new("one", "first\nline\u202e"),
            new("two-longer", new string('d', 40))
        ], true));
        var run = Keys(source, "o");
        run.Width = 30;
        run.Pause();
        string output = run.Output.ToString();
        Assert.Contains("\r\n\u001b[7m" + "one".PadRight(10) + "  first line_\u001b[0m\u001b[K", output);
        Assert.Contains("\r\ntwo-longer\u001b[2m  " + new string('d', 16) + "…\u001b[0m\u001b[K", output);
        Assert.Contains("\u001b[J\u001b[2A\r\u001b[3C", output);
    }

    [Fact]
    public void WideInputScrollsOnOneRowAndKeepsTheCursorVisible()
    {
        string text = string.Concat(Enumerable.Range(0, 300).Select(i => (char)('a' + i % 26)));
        var run = Keys(null, text);
        run.Pause();
        string output = run.Output.ToString();
        Assert.DoesNotContain("\n", output);
        string last = LastRow(output);
        Assert.Equal(text[^77..], last);
        Assert.EndsWith("\r\u001b[79C", output);

        var home = Keys(null, text, Home);
        home.Pause();
        Assert.Equal(text[..77], LastRow(home.Output.ToString()));
        Assert.EndsWith("\r\u001b[2C", home.Output.ToString());
    }

    [Fact]
    public void TheWidthIsReadAtEveryRedraw()
    {
        var run = Keys(null, new string('x', 50));
        run.OnKey = key => { if (key == 46) run.Width = 40; };
        run.Pause();
        string output = run.Output.ToString();
        // The redraw after the 45th key used 80 columns; the next one already uses 40.
        Assert.Contains("\r> " + new string('x', 45) + "\u001b[K", output);
        Assert.DoesNotContain("\r> " + new string('x', 46) + "\u001b[K", output);
        Assert.Equal(37, LastRow(output).Length);
    }

    [Fact]
    public void ALongPromptKeepsRoomForTheInput()
    {
        var run = Keys(null, "abcdefghijkl");
        run.Width = 20;
        run.Pause(new string('p', 30));
        string output = run.Output.ToString();
        int rowStart = output.LastIndexOf('\r', output.LastIndexOf("\u001b[K", StringComparison.Ordinal));
        string row = output[(rowStart + 1)..output.LastIndexOf("\u001b[K", StringComparison.Ordinal)];
        Assert.Equal(new string('p', 11) + "efghijkl", row);
    }

    /// <summary>The column the last redraw left the cursor at.</summary>
    private static int CursorColumn(string output)
    {
        int start = output.LastIndexOf('\r') + 1;
        if (start == output.Length) return 0;
        Assert.StartsWith("\u001b[", output[start..]);
        Assert.EndsWith("C", output);
        return int.Parse(output[(start + 2)..^1], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void TheCursorColumnCountsWideCharactersAsTwo()
    {
        var run = Keys(null, "日本語");
        run.Pause();
        Assert.Equal("日本語", LastRow(run.Output.ToString()));
        Assert.Equal(8, CursorColumn(run.Output.ToString()));
    }

    [Fact]
    public void TheCursorColumnCountsACombiningMarkAsNone()
    {
        var run = Keys(null, "e\u0301x");
        run.Pause();
        Assert.Equal(4, CursorColumn(run.Output.ToString()));

        // Left steps over the x, one column, then over the letter and its mark together.
        var left = Keys(null, "e\u0301x", Left);
        Assert.Equal(2, left.Pause().Cursor);
        Assert.Equal(3, CursorColumn(left.Output.ToString()));
        var twice = Keys(null, "e\u0301x", Left, Left);
        Assert.Equal(0, twice.Pause().Cursor);
        Assert.Equal(2, CursorColumn(twice.Output.ToString()));

        // A letter typed before a bare mark leaves the cursor between the letter and its mark.
        var inside = Keys(null, "\u0301x", Home, "e");
        Assert.Equal(1, inside.Pause().Cursor);
        Assert.Equal("e\u0301x", LastRow(inside.Output.ToString()));
        Assert.Equal(3, CursorColumn(inside.Output.ToString()));
    }

    [Fact]
    public void TheCursorColumnCountsAnEmojiAsTwo()
    {
        var run = Keys(null, "a\U0001F600");
        run.Pause();
        Assert.Equal(5, CursorColumn(run.Output.ToString()));

        var left = Keys(null, "a\U0001F600", Left);
        Assert.Equal(1, left.Pause().Cursor);
        Assert.Equal(3, CursorColumn(left.Output.ToString()));
    }

    [Fact]
    public void WideCharacterInputScrollsByColumns()
    {
        string text = string.Concat(Enumerable.Range(0, 60).Select(i => (char)(0x4E00 + i)));
        var run = Keys(null, text);
        run.Pause();
        string output = run.Output.ToString();
        Assert.DoesNotContain("\n", output);
        Assert.Equal(text[^38..], LastRow(output));
        Assert.Equal(78, CursorColumn(output));

        var home = Keys(null, text, Home);
        home.Pause();
        Assert.Equal(text[..38], LastRow(home.Output.ToString()));
        Assert.Equal(2, CursorColumn(home.Output.ToString()));
    }

    [Fact]
    public void AShortenedWideLineRefillsTheRow()
    {
        string text = string.Concat(Enumerable.Range(0, 60).Select(i => (char)(0x4E00 + i)));
        var run = Keys(null, text, Backspace, Backspace);
        run.Pause();
        Assert.Equal(text[20..58], LastRow(run.Output.ToString()));
        Assert.Equal(78, CursorColumn(run.Output.ToString()));
    }

    [Fact]
    public void TheVisibleInputStartsAtAClusterBoundary()
    {
        // 100 clusters of a letter and a combining mark, one column each; 77 fit.
        string text = string.Concat(Enumerable.Repeat("e\u0301", 100));
        var run = Keys(null, text);
        run.Pause();
        string row = LastRow(run.Output.ToString());
        Assert.Equal(string.Concat(Enumerable.Repeat("e\u0301", 77)), row);
        Assert.Equal(79, CursorColumn(run.Output.ToString()));

        // With the cursor between a letter and its mark (the letter typed before a bare mark), the row still starts
        // with the whole cluster.
        var inside = Keys(null, text[1..], Home, "e");
        Assert.Equal(1, inside.Pause().Cursor);
        Assert.Equal(string.Concat(Enumerable.Repeat("e\u0301", 77)), LastRow(inside.Output.ToString()));
        Assert.Equal(3, CursorColumn(inside.Output.ToString()));

        // The row starts at the woman, the cursor before her; a ZWJ typed there joins the man and the woman into one
        // cluster around the cursor, and the row scrolls left to start with that whole cluster, not its ZWJ.
        const string man = "\U0001F468", woman = "\U0001F469";
        string letters = new('a', 100);
        object[] typed = [new string('b', 50) + man + woman + letters, .. Enumerable.Repeat<object>(Left, 101)];
        var before = Keys(null, typed);
        Assert.Equal(52, before.Pause().Cursor);
        Assert.Equal(woman + letters[..75], LastRow(before.Output.ToString()));
        Assert.Equal(2, CursorColumn(before.Output.ToString()));

        var scrolled = Keys(null, [.. typed, "\u200D"]);
        Assert.Equal(53, scrolled.Pause().Cursor);
        Assert.Equal(man + "\u200D" + woman + letters[..73], LastRow(scrolled.Output.ToString()));
        Assert.Equal(4, CursorColumn(scrolled.Output.ToString()));
    }

    [Fact]
    public void TheClusterHoldingTheCursorIsOnTheRow()
    {
        // 75 letters, a man and a woman: a ZWJ typed between the two joins them into one 4-column cluster that does
        // not fit beside all 75 letters, and leaves the cursor inside it.
        const string man = "\U0001F468", woman = "\U0001F469";
        string letters = new('a', 75);
        var run = Keys(null, letters + woman, Left, man, "\u200D");
        Assert.Equal(78, run.Pause().Cursor);
        Assert.Equal(letters[2..] + man + "\u200D" + woman, LastRow(run.Output.ToString()));
        Assert.Equal(77, CursorColumn(run.Output.ToString()));
    }

    [Fact]
    public void AShortenedLineThatExactlyFillsTheRowRefillsIt()
    {
        string text = string.Concat(Enumerable.Range(0, 100).Select(i => (char)('a' + i % 26)));
        var run = Keys(null, text, Backspace);
        run.Pause();
        Assert.Equal(text[22..99], LastRow(run.Output.ToString()));
        Assert.Equal(79, CursorColumn(run.Output.ToString()));
    }

    [Fact]
    public void AWidePromptIsCutByColumns()
    {
        string prompt = string.Concat(Enumerable.Range(0, 10).Select(i => (char)(0x4E00 + i)));
        var run = Keys(null, "abcdefghijkl");
        run.Width = 20;
        run.Pause(prompt);
        string output = run.Output.ToString();
        int end = output.LastIndexOf("\u001b[K", StringComparison.Ordinal);
        string row = output[(output.LastIndexOf('\r', end) + 1)..end];
        // 11 columns are left for the prompt: five wide characters, the sixth would not fit.
        Assert.Equal(prompt[..5] + "defghijkl", row);
        Assert.Equal(19, CursorColumn(output));
    }

    [Fact]
    public void RowItemsArePaddedByColumns()
    {
        var source = new FixedSource((line, _) => line.Length == 0 ? null : new SuggestionList(0, line.Length,
        [
            new("日本", "first"),
            new("abc", "second")
        ], true));
        var run = Keys(source, "x");
        run.Pause();
        string output = run.Output.ToString();
        // Both descriptions start at column 6: the items are padded to 4 columns.
        Assert.Contains("\r\n\u001b[7m日本  first\u001b[0m\u001b[K", output);
        Assert.Contains("\r\nabc\u001b[2m   second\u001b[0m\u001b[K", output);
    }

    [Theory]
    [InlineData(30, 10)] // 8 + 20 columns, then the ellipsis: 29
    [InlineData(31, 10)] // one more column cannot hold half a character
    [InlineData(32, 11)]
    public void RowsAreCutByColumnsWithoutHalfACharacter(int width, int kept)
    {
        string description = new('語', 40);
        var source = new FixedSource((line, _) => line.Length == 0 ? null : new SuggestionList(0, line.Length,
            [new("日本語", description), new("b", "")], true));
        var run = Keys(source, "x", Down);
        run.Width = width;
        run.Pause();
        string row = Rows(run.Output.ToString())[0];
        Assert.Equal("日本語\u001b[2m  " + description[..kept] + "…\u001b[0m", row);
        Assert.True(DisplayWidth.Of("日本語  " + description[..kept] + "…") <= width - 1);
    }

    [Theory]
    [InlineData("日本語のテキストを入力しています。これは長い行です。")]
    [InlineData("a\U0001F600b\U0001F468\u200D\U0001F469\u200D\U0001F467c\U0001F977\U0001F977\U0001F977\U0001F977\U0001F977")]
    [InlineData("e\u0301e\u0301日e\u0301本\u3099x\u0301\u0302語語語語語語")]
    [InlineData("plain ascii text that is long enough to scroll on narrow rows")]
    [InlineData("\u1100\u1161\u11A8한글ＡＢab\u00ADcd")]
    public void NoRowIsWiderThanTheWidthLessOne(string text)
    {
        var source = new FixedSource((line, _) => line.Length == 0 ? null : new SuggestionList(0, line.Length,
            [new(line, line), new("日本" + line, "説明" + line), new("x", "")], true));
        foreach (string prompt in new[] { "> ", "", "プロンプト: ", new string('界', 30) })
        {
            for (int width = 0; width <= 45; width++)
            {
                var run = Keys(source, text, Left, Left, Left, Down, Home, Right, Right, Right, Delete, End, Backspace, CtrlA, Up);
                run.Width = width;
                run.Pause(prompt);
                int limit = Math.Max(2, width) - 1;
                foreach (string piece in run.Output.ToString().Split('\r', '\n'))
                {
                    string row = System.Text.RegularExpressions.Regex.Replace(piece, "\u001b\\[[0-9]*[A-Za-z]", "");
                    Assert.True(DisplayWidth.Of(row) <= limit, $"width {width}, prompt '{prompt}': '{row}' takes {DisplayWidth.Of(row)} columns");
                }
                // The cursor stays on the row too.
                Assert.True(CursorColumn(run.Output.ToString()) <= limit);
            }
        }
    }

    /// <summary>The input shown by the last redraw of a <c>&gt; </c> prompt.</summary>
    private static string LastRow(string output)
    {
        int start = output.LastIndexOf("\r> ", StringComparison.Ordinal) + 3;
        return output[start..output.IndexOf("\u001b[K", start, StringComparison.Ordinal)];
    }
}
