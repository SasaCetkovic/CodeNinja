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
    private static readonly ConsoleKeyInfo CtrlG = new('\a', ConsoleKey.G, false, false, true);
    private static readonly ConsoleKeyInfo CtrlR = new('\u0012', ConsoleKey.R, false, false, true);

    private static readonly ConsoleKeyInfo ShiftTab = new('\t', ConsoleKey.Tab, true, false, false);
    private static readonly ConsoleKeyInfo ShiftEnter = new('\r', ConsoleKey.Enter, true, false, false);
    private static readonly ConsoleKeyInfo CtrlT = new('\u0014', ConsoleKey.T, false, false, true);
    private static readonly ConsoleKeyInfo CtrlK = new('\v', ConsoleKey.K, false, false, true);
    private static readonly ConsoleKeyInfo CtrlU = new('\u0015', ConsoleKey.U, false, false, true);
    private static readonly ConsoleKeyInfo CtrlW = new('\u0017', ConsoleKey.W, false, false, true);
    // Ctrl+H, and Ctrl+Backspace on Unix: the \b byte.
    private static readonly ConsoleKeyInfo CtrlH = new('\b', ConsoleKey.Backspace, false, false, true);
    // The keys .NET parses ESC DEL, ESC ^H, ESC d/b/f, ESC[3;3~, ESC[3;5~ and ESC[1;3D/C, ESC[1;5D/C into.
    private static readonly ConsoleKeyInfo AltBackspace = new('\u007f', ConsoleKey.Backspace, false, true, false);
    private static readonly ConsoleKeyInfo AltCtrlH = new('\b', ConsoleKey.Backspace, false, true, true);
    private static readonly ConsoleKeyInfo AltD = new('d', ConsoleKey.D, false, true, false);
    private static readonly ConsoleKeyInfo AltB = new('b', ConsoleKey.B, false, true, false);
    private static readonly ConsoleKeyInfo AltF = new('f', ConsoleKey.F, false, true, false);
    private static readonly ConsoleKeyInfo AltDelete = new('\0', ConsoleKey.Delete, false, true, false);
    private static readonly ConsoleKeyInfo CtrlDelete = new('\0', ConsoleKey.Delete, false, false, true);
    private static readonly ConsoleKeyInfo AltLeft = new('\0', ConsoleKey.LeftArrow, false, true, false);
    private static readonly ConsoleKeyInfo CtrlLeft = new('\0', ConsoleKey.LeftArrow, false, false, true);
    private static readonly ConsoleKeyInfo AltRight = new('\0', ConsoleKey.RightArrow, false, true, false);
    private static readonly ConsoleKeyInfo CtrlRight = new('\0', ConsoleKey.RightArrow, false, false, true);
    private static readonly object[] BackTab = [Esc, "[Z"];

    private static IEnumerable<ConsoleKeyInfo> Type(string text) => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false));

    [Fact]
    public void RecallRejectsNonemptyInputWithoutMovingTheCursorOrWithdrawing()
    {
        var keys = new Queue<ConsoleKeyInfo>([.. Type("xy"), Left, CtrlR, .. Type("!"), Enter]);
        var output = new StringBuilder();
        var editor = new LineEditor(keys.Dequeue, text => output.Append(text), () => 80)
        {
            RecallInput = () => throw new InvalidOperationException("must not withdraw")
        };

        Assert.Equal("x!y", editor.ReadLine("steer> ").Line);
        Assert.Contains("Clear the line, then press Ctrl+R to recall.", output.ToString());
    }

    [Fact]
    public void RecallIntoEmptyEditor_RestoresMultilineInputAndKindWithoutSubmitting()
    {
        var keys = new Queue<ConsoleKeyInfo>([CtrlR, Up, Down, Left, .. Type("!"), Enter]);
        var output = new StringBuilder();
        var editor = new LineEditor(keys.Dequeue, text => output.Append(text), () => 80, history: ["past"])
        {
            RecallInput = () => ("  one\n two ", "queue> ")
        };

        Assert.Equal("  one\n two! ", editor.ReadLine("steer> ").Line);
        Assert.Contains("queue>   one", output.ToString());
        Assert.Empty(keys);
    }

    /// <summary>Thrown when the keys run out, so a test can read the output of an editor still reading.</summary>
    private sealed class OutOfKeys : Exception;

    /// <summary>In a <see cref="Run"/> with a key-availability check: the next key is not available until it is read.</summary>
    private sealed class Idle
    {
        public static readonly Idle Gap = new();
    }

    private sealed class Run
    {
        private readonly Queue<(ConsoleKeyInfo Key, bool Waits)> _keys = new();
        private readonly LineEditor _editor;
        public StringBuilder Output { get; } = new();
        public int Width { get; set; } = 80;

        /// <param name="keyAvailable">Whether the editor gets a key-availability check (true while a key is queued and
        /// no <see cref="Idle.Gap"/> comes before it), so it takes bracketed paste.</param>
        /// <param name="history">The lines ↑ and ↓ recall, oldest first.</param>
        /// <param name="rotate">The Shift+Tab hook.</param>
        /// <param name="editor">The Ctrl+G hook.</param>
        public Run(ISuggestionSource? source, IEnumerable<object> keys, bool keyAvailable = false,
            IReadOnlyList<string>? history = null, Func<string?>? rotate = null, Func<string, string?>? editor = null)
        {
            static IEnumerable<object> Flatten(IEnumerable<object> items) =>
                items.SelectMany(item => item is object[] nested ? Flatten(nested) : [item]);

            bool waits = false;
            foreach (object k in Flatten(keys))
            {
                if (k is Idle)
                {
                    waits = true;
                    continue;
                }
                foreach (var key in k switch
                {
                    string text => Type(text),
                    ConsoleKeyInfo one => [one],
                    _ => throw new ArgumentException("key")
                })
                {
                    _keys.Enqueue((key, waits));
                    waits = false;
                }
            }
            _editor = new LineEditor(() => _keys.Count > 0 ? _keys.Dequeue().Key : throw new OutOfKeys(),
                text => Output.Append(text), () => Width, source,
                keyAvailable ? () => _keys.Count > 0 && !_keys.Peek().Waits : null, history, rotate, editor);
        }

        public (LineEditorOutcome Outcome, string? Line) Read(string prompt = "> ")
        {
            var r = _editor.ReadLine(prompt);
            return (r.Outcome, r.Line);
        }

        /// <summary>Feeds every key, then returns the output of the editor still reading.</summary>
        public string Pause(string prompt = "> ")
        {
            Assert.Throws<OutOfKeys>(() => _editor.ReadLine(prompt));
            return Output.ToString();
        }
    }

    private static Run Keys(ISuggestionSource? source, params object[] keys) => new(source, keys);

    /// <summary>Keys for an editor that takes bracketed paste.</summary>
    private static Run PasteKeys(ISuggestionSource? source, params object[] keys) => new(source, keys, keyAvailable: true);

    /// <summary>Keys for an editor recalling <paramref name="history"/> (oldest first).</summary>
    private static Run HistoryKeys(IReadOnlyList<string> history, params object[] keys) => new(null, keys, history: history);

    /// <summary>Keys for an editor with the Shift+Tab and Ctrl+G hooks.</summary>
    private static Run HookKeys(ISuggestionSource? source, Func<string?>? rotate, Func<string, string?>? editor,
        params object[] keys) => new(source, keys, rotate: rotate, editor: editor);

    /// <summary>A rotate hook cycling the prompt ask → plan → edit → ask from ask, recording the prompts it returned.</summary>
    private static (Func<string?> Rotate, List<string> Prompts) Rotation()
    {
        string[] modes = ["ask", "plan", "edit"];
        int index = 0;
        var prompts = new List<string>();
        return (() =>
        {
            index = (index + 1) % modes.Length;
            prompts.Add(modes[index] + "> ");
            return prompts[^1];
        }, prompts);
    }

    private static readonly object[] PasteStart = [Esc, "[200~"];
    private static readonly object[] PasteEnd = [Esc, "[201~"];

    /// <summary>A bracketed paste of <paramref name="text"/>, its keys arriving together.</summary>
    private static object[] Paste(string text) => [.. PasteStart, text, .. PasteEnd];

    /// <summary>
    /// The REPL's suggestions whose prompt start also waits for the background file listing, so the keys that follow see
    /// the files as a user typing after the listing would.
    /// </summary>
    private sealed class ListedSuggestions(ReplSuggestions inner) : ISuggestionSource
    {
        public void BeginPrompt()
        {
            inner.BeginPrompt();
            Assert.True(SpinWait.SpinUntil(() => inner.FileListing.IsCompleted, TimeSpan.FromSeconds(10)), "the file listing never finished");
        }

        public SuggestionList? Suggest(string line, int cursor) => inner.Suggest(line, cursor);
    }

    /// <summary>The REPL's suggestions over two profiles, alpha and beta, and three project files.</summary>
    private ISuggestionSource Suggestions()
    {
        string project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var settings = new Settings(Profiles: [
            new("alpha", Model: "alpha-model"),
            new("beta", Model: "beta-model")
        ]);
        return new ListedSuggestions(new ReplSuggestions(project, settings, () => SkillCatalog.Empty, _ => true,
            Path.Combine(_root, "sessions"), () => null, new SensitiveFiles(project),
            _ => Task.FromResult(new List<string>
            {
                Path.Combine(project, "src", "CodeNinja", "Cli", "Repl.cs"),
                Path.Combine(project, "src", "CodeNinja", "Cli", "ReplSuggestions.cs"),
                Path.Combine(project, "README.md")
            })));
    }

    /// <summary>The input shown by the last redraw of a <c>&gt; </c> prompt.</summary>
    private static string LastRow(string output)
    {
        int start = output.LastIndexOf("\r> ", StringComparison.Ordinal) + 3;
        return output[start..output.IndexOf("\u001b[K", start, StringComparison.Ordinal)];
    }

    /// <summary>The list rows of the last redraw of a <c>&gt; </c> prompt, without their styling.</summary>
    private static string[] Rows(string output)
    {
        int start = output.LastIndexOf("\r> ", StringComparison.Ordinal);
        int end = output.IndexOf("\u001b[J", start, StringComparison.Ordinal);
        return output[start..end].Split("\r\n").Skip(1)
            .Select(row => row.Replace("\u001b[K", "").Replace("\u001b[7m", "").Replace("\u001b[2m", "").Replace("\u001b[0m", ""))
            .ToArray();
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
    public void PrintableKeysInsertAndEditingKeysMoveAndDelete()
    {
        var run = Keys(null, "abc", Left, Left, "X", Home, "Y", End, "Z", Backspace, CtrlA, Delete, CtrlE, "!",
            Left, Right, Enter);
        var (outcome, line) = run.Read();
        Assert.Equal(LineEditorOutcome.Submitted, outcome);
        Assert.Equal("aXbc!", line);
    }

    [Theory]
    [InlineData("\U0001F977")] // a surrogate pair
    [InlineData("e\u0301\u0302")] // a letter and two combining marks
    [InlineData("\U0001F468\u200D\U0001F469\u200D\U0001F467")] // a ZWJ emoji sequence
    public void EditingKeysStepOverAWholeGraphemeCluster(string cluster)
    {
        string text = "a" + cluster + "b";
        Assert.Equal("ax" + cluster + "b", Keys(null, text, Left, Left, "x", Enter).Read().Line);
        Assert.Equal("a" + cluster + "xb", Keys(null, text, Home, Right, Right, "x", Enter).Read().Line);
        Assert.Equal("ab", Keys(null, text, Left, Backspace, Enter).Read().Line);
        Assert.Equal("ab", Keys(null, text, Home, Right, Delete, Enter).Read().Line);
    }

    [Fact]
    public void CtrlDEndsInputOnlyOnAnEmptyLineAndCtrlCClearsThenInterrupts()
    {
        Assert.Equal((LineEditorOutcome.EndOfInput, (string?)null), Keys(null, CtrlD).Read());
        Assert.Equal((LineEditorOutcome.Submitted, "ab"), Keys(null, "ab", CtrlD, Enter).Read());
        // On a typed line it deletes at the cursor, so a line it empties does not end input either.
        Assert.Equal((LineEditorOutcome.Submitted, "ac"), Keys(null, "abc", Home, Right, CtrlD, Enter).Read());
        Assert.Equal((LineEditorOutcome.Submitted, ""), Keys(null, "a", Home, CtrlD, Enter).Read());

        Assert.Equal((LineEditorOutcome.Submitted, "x"), Keys(null, "some text", CtrlC, "x", Enter).Read());
        Assert.Equal((LineEditorOutcome.Interrupted, (string?)null), Keys(null, "some text", CtrlC, CtrlC).Read());
    }

    [Theory]
    [InlineData("abcd", 2, "acb!d")] // the cluster before the cursor and the one at it, then past both
    [InlineData("abc", 3, "acb!")] // at the end: the two before the cursor
    [InlineData("ab", 0, "!ab")] // at the start: nothing
    [InlineData("a", 1, "a!")] // one cluster: nothing
    [InlineData("aa", 2, "aa!")] // two equal clusters: nothing
    [InlineData("a\U0001F468\u200D\U0001F469\u200D\U0001F467b", 2, "ab\U0001F468\u200D\U0001F469\u200D\U0001F467!")] // over clusters
    public void CtrlTTransposesTheClustersAroundTheCursor(string text, int clusters, string expected)
    {
        object[] rights = [.. Enumerable.Repeat<object>(Right, clusters)];
        Assert.Equal(expected, Keys(null, text, Home, rights, CtrlT, "!", Enter).Read().Line);
    }

    [Fact]
    public void CtrlTAndCtrlDWithNothingToChangeRedrawNothing()
    {
        Assert.Single(Keys(null, "ab", Home, CtrlT).Pause().Split("\r> ab\u001b[K\u001b[J\r\u001b[2C")[1..]);
        Assert.Single(Keys(null, "a", CtrlT).Pause().Split("\r> a\u001b[K\u001b[J\r\u001b[3C")[1..]);
        Assert.Single(Keys(null, "aa", CtrlT).Pause().Split("\r> aa\u001b[K\u001b[J\r\u001b[4C")[1..]);
        Assert.Single(Keys(null, "ab", CtrlD).Pause().Split("\r> ab\u001b[K\u001b[J\r\u001b[4C")[1..]);
    }

    [Fact]
    public void CtrlTSwapsAPastedLineBreakAndCountsACursorInsideAClusterFromTheNextBoundary()
    {
        Assert.Equal("ab\n!", PasteKeys(null, Paste("a\rb"), CtrlT, "!", Enter).Read().Line);
        Assert.Equal("\na!b", PasteKeys(null, Paste("a\rb"), Left, Left, CtrlT, "!", Enter).Read().Line);
        // A letter typed before a bare mark joins it, leaving the cursor inside the cluster "e\u0301": it counts from
        // the boundary after it, so that cluster swaps with the "c" at it and the cursor moves past both.
        Assert.Equal("ce\u0301!", Keys(null, "\u0301c", Home, "e", CtrlT, "!", Enter).Read().Line);
    }

    [Fact]
    public void CtrlKAndCtrlUDeleteToTheEndAndTheStartOfTheWholeLine()
    {
        Assert.Equal("ab!", Keys(null, "abcd", Left, Left, CtrlK, "!", Enter).Read().Line);
        Assert.Equal("!cd", Keys(null, "abcd", Left, Left, CtrlU, "!", Enter).Read().Line);
        // The line is the whole input, also across a pasted line break.
        Assert.Equal("a\nb!", PasteKeys(null, Paste("a\rb\rc"), Left, Left, CtrlK, "!", Enter).Read().Line);
        Assert.Equal("!c", PasteKeys(null, Paste("a\rb\rc"), Left, CtrlU, "!", Enter).Read().Line);

        // With nothing to delete, nothing is redrawn.
        Assert.Single(Keys(null, "abcd", CtrlK).Pause().Split("\r> abcd\u001b[K\u001b[J\r\u001b[6C")[1..]);
        Assert.Single(Keys(null, "abcd", Home, CtrlU).Pause().Split("\r> abcd\u001b[K\u001b[J\r\u001b[2C")[1..]);
    }

    [Theory]
    [InlineData("git  commit -m", "git  commit ")] // a run of non-whitespace
    [InlineData("foo bar  ", "foo ")] // the whitespace before the cursor, then the word
    [InlineData("src/foo_bar", "")]
    [InlineData("", "")]
    public void CtrlWDeletesTheShellWordBeforeTheCursor(string text, string expected)
    {
        Assert.Equal(expected + "!", Keys(null, text, CtrlW, "!", Enter).Read().Line);
    }

    [Fact]
    public void CtrlWAndAltBackspaceDeleteAcrossAPastedLineBreak()
    {
        Assert.Equal("foo\n!", PasteKeys(null, Paste("foo\rbar"), CtrlW, "!", Enter).Read().Line);
        Assert.Equal("!", PasteKeys(null, Paste("foo\rbar"), CtrlW, CtrlW, "!", Enter).Read().Line);
        Assert.Equal("foo\n!", PasteKeys(null, Paste("foo\rbar"), AltBackspace, "!", Enter).Read().Line);
        Assert.Equal("!", PasteKeys(null, Paste("foo\rbar"), AltBackspace, AltBackspace, "!", Enter).Read().Line);
    }

    [Fact]
    public void AWordMoveAtTheEdgeOfTheLineRedrawsNothing()
    {
        foreach (var key in new[] { AltF, AltRight, CtrlRight })
        {
            Assert.Single(Keys(null, "ab cd", key).Pause().Split("\r> ab cd\u001b[K\u001b[J\r\u001b[7C")[1..]);
        }

        foreach (var key in new[] { AltB, AltLeft, CtrlLeft })
        {
            Assert.Single(Keys(null, "ab cd", Home, key).Pause().Split("\r> ab cd\u001b[K\u001b[J\r\u001b[2C")[1..]);
        }
    }

    [Fact]
    public void AWordKeyWithTheCursorInsideAClusterCountsTheCursorsCluster()
    {
        // A letter typed before a bare mark joins it, leaving the cursor inside "e\u0301": the backward keys count the
        // cluster as before the cursor and the forward keys as after it, deleting up to the cursor as Backspace and Delete do.
        Assert.Equal("!\u0301", Keys(null, "\u0301", Home, "e", CtrlW, "!", Enter).Read().Line);
        Assert.Equal("!e\u0301", Keys(null, "\u0301", Home, "e", AltB, "!", Enter).Read().Line);
        Assert.Equal("e!", Keys(null, "\u0301", Home, "e", AltD, "!", Enter).Read().Line);
        Assert.Equal("e\u0301!", Keys(null, "\u0301", Home, "e", AltF, "!", Enter).Read().Line);
    }

    [Fact]
    public void CtrlHDeletesOneCluster()
    {
        Assert.Equal("foo ba", Keys(null, "foo bar", CtrlH, Enter).Read().Line);
        Assert.Equal("a", Keys(null, "a\U0001F600", CtrlH, Enter).Read().Line);
    }

    public static TheoryData<object[]> AltBackspaceKeys => new()
    {
        new object[] { AltBackspace },
        new object[] { AltCtrlH },
        new object[] { Esc, "\u007f" },
        new object[] { Esc, "\b" }
    };

    [Theory]
    [MemberData(nameof(AltBackspaceKeys))]
    public void AltBackspaceDeletesTheLetterOrDigitWordBeforeTheCursor(object[] key)
    {
        Assert.Equal("src/foo_!", PasteKeys(null, "src/foo_bar", key, "!", Enter).Read().Line);
        Assert.Equal("src/!_bar", PasteKeys(null, "src/foo_bar", Left, Left, Left, Left, key, "!", Enter).Read().Line);
        Assert.Equal("!", PasteKeys(null, "  ", key, "!", Enter).Read().Line);
    }

    public static TheoryData<object[]> DeleteWordForwardKeys => new()
    {
        new object[] { AltD },
        new object[] { AltDelete },
        new object[] { CtrlDelete },
        new object[] { Esc, "d" },
        new object[] { Esc, "D" },
        new object[] { Esc, Delete }
    };

    [Theory]
    [MemberData(nameof(DeleteWordForwardKeys))]
    public void AltDAltDeleteAndCtrlDeleteDeleteTheWordAfterTheCursor(object[] key)
    {
        Assert.Equal("a!.bar", PasteKeys(null, "a  foo.bar", Home, Right, key, "!", Enter).Read().Line);
        Assert.Equal("a!", PasteKeys(null, "a  foo.bar", Home, Right, key, key, "!", Enter).Read().Line);
        Assert.Equal("ab!", PasteKeys(null, "ab", key, "!", Enter).Read().Line);
    }

    public static TheoryData<object[]> WordLeftKeys => new()
    {
        new object[] { AltB },
        new object[] { AltLeft },
        new object[] { CtrlLeft },
        new object[] { Esc, "b" },
        new object[] { Esc, "B" },
        new object[] { Esc, Left }
    };

    [Theory]
    [MemberData(nameof(WordLeftKeys))]
    public void AltBAltLeftAndCtrlLeftMoveToTheStartOfTheWordBefore(object[] key)
    {
        Assert.Equal("foo bar.!baz", PasteKeys(null, "foo bar.baz", key, "!", Enter).Read().Line);
        Assert.Equal("foo !bar.baz", PasteKeys(null, "foo bar.baz", key, key, "!", Enter).Read().Line);
        Assert.Equal("!foo bar.baz", PasteKeys(null, "foo bar.baz", key, key, key, key, "!", Enter).Read().Line);
        // A word holds whole clusters: a letter with its marks.
        Assert.Equal("a !e\u0301\u0302b", PasteKeys(null, "a e\u0301\u0302b", key, "!", Enter).Read().Line);
    }

    public static TheoryData<object[]> WordRightKeys => new()
    {
        new object[] { AltF },
        new object[] { AltRight },
        new object[] { CtrlRight },
        new object[] { Esc, "f" },
        new object[] { Esc, "F" },
        new object[] { Esc, Right }
    };

    [Theory]
    [MemberData(nameof(WordRightKeys))]
    public void AltFAltRightAndCtrlRightMoveToTheEndOfTheWordAfter(object[] key)
    {
        Assert.Equal("foo! bar", PasteKeys(null, "foo bar", Home, key, "!", Enter).Read().Line);
        Assert.Equal("foo bar!", PasteKeys(null, "foo bar", Home, key, key, "!", Enter).Read().Line);
        Assert.Equal("foo bar!", PasteKeys(null, "foo bar", Home, key, key, key, "!", Enter).Read().Line);
    }

    [Fact]
    public void AnEscWithNoKeyReadyOrAnotherKeyAfterItStaysAnEsc()
    {
        // The key after an Esc is read ahead only while it is available; else the Esc is an Esc and the key is typed.
        Assert.Equal("foob", PasteKeys(null, "foo", Esc, Idle.Gap, "b", Enter).Read().Line);
        Assert.Equal("foob", Keys(null, "foo", Esc, "b", Enter).Read().Line);
        Assert.Equal("foox", PasteKeys(null, "foo", Esc, "x", Enter).Read().Line);
        // The Esc still hides the list, and the key replayed after it edits the token.
        Assert.Equal("/", PasteKeys(Suggestions(), "/", Esc, Tab, Enter).Read().Line);
        // A second Esc is put back and read as an Esc again, so it still hides the list and starts an Alt key.
        Assert.Equal("/", PasteKeys(Suggestions(), "/", Esc, Esc, Tab, Enter).Read().Line);
        Assert.Equal("foo !bar", PasteKeys(null, "foo bar", Esc, Esc, "b", "!", Enter).Read().Line);
    }

    [Fact]
    public void AltGrCharactersOnTheEditingLettersAreNotEditingKeys()
    {
        // Windows reports AltGr as Ctrl+Alt with the character it types (a Croatian layout's | on W, { on B).
        ConsoleKeyInfo altGrW = new('|', ConsoleKey.W, false, true, true);
        ConsoleKeyInfo altGrB = new('{', ConsoleKey.B, false, true, true);
        ConsoleKeyInfo altGrK = new('ł', ConsoleKey.K, false, true, true);
        ConsoleKeyInfo altGrF = new('[', ConsoleKey.F, false, true, true);
        Assert.Equal("foo bar|{ł[!", Keys(null, "foo bar", altGrW, altGrB, altGrK, altGrF, "!", Enter).Read().Line);
        Assert.Equal("foo bł{[!ar", Keys(null, "foo bar", Left, Left, altGrK, altGrB, altGrF, "!", Enter).Read().Line);
    }

    [Theory]
    [InlineData(ConsoleKey.Oem2, false, false)]
    [InlineData(ConsoleKey.Divide, false, false)]
    [InlineData(ConsoleKey.D7, true, false)]
    [InlineData(ConsoleKey.Oem2, false, true)]
    [InlineData(ConsoleKey.Oem4, true, true)] // psmux: U+002F with Ctrl+Alt+Shift.
    public void PrintableSlashOpensCommandSuggestionsAndWorksInsidePaths(ConsoleKey key, bool shift, bool altGr)
    {
        var slash = new ConsoleKeyInfo('/', key, shift, alt: altGr, control: altGr);
        Assert.Equal("/help ", PasteKeys(Suggestions(), slash, "he", Tab, Enter).Read().Line);
        Assert.Equal("src/file", PasteKeys(Suggestions(), "src", slash, "file", Enter).Read().Line);
    }

    [Fact]
    public void AKillOrWordKeyUpdatesTheSuggestionList()
    {
        // A word move redraws and asks for the list at the new cursor: back in the command word, the commands show.
        Assert.Contains("/profile", Rows(Keys(Suggestions(), "/profile al", AltB, AltB).Pause())[0]);
        Assert.Contains("alpha", Rows(Keys(Suggestions(), "/profile al", AltB, AltB, AltF, AltF).Pause())[0]);
        Assert.Equal(["alpha  alpha-model", "beta   beta-model"], Rows(Keys(Suggestions(), "/profile alpha", CtrlW).Pause()));
        Assert.Equal("/profile beta ", Keys(Suggestions(), "/profile al", CtrlW, "b", Tab, Enter).Read().Line);
        Assert.Equal("/help ", Keys(Suggestions(), "/hexx", AltBackspace, "he", Tab, Enter).Read().Line);
        Assert.Contains("/profile", Rows(Keys(Suggestions(), "/prozz", Left, Left, CtrlK).Pause())[0]);
        Assert.Contains("/profile", Rows(Keys(Suggestions(), "/por", CtrlT).Pause())[0]);
        Assert.Equal("/profile alpha ", Keys(Suggestions(), "/por", CtrlT, Tab, Tab, Enter).Read().Line);
        Assert.Equal(["alpha  alpha-model", "beta   beta-model"],
            Rows(PasteKeys(Suggestions(), "/profile alpha", Left, Left, Left, Left, Left, Esc, "d").Pause()));
    }

    [Fact]
    public void TheSlashListAcceptsOnTabSubmitsAnExactMatchOnEnterAndHidesOnEsc()
    {
        // Tab accepts the command, and the list switches to its arguments.
        string output = Keys(Suggestions(), "/pro", Tab).Pause();
        Assert.Equal("/profile ", LastRow(output));
        Assert.Equal(["alpha  alpha-model", "beta   beta-model"], Rows(output));
        Assert.Equal("/profile alpha ", Keys(Suggestions(), "/pro", Tab, Tab, Enter).Read().Line);

        // Enter submits a token equal to the highlighted item, and otherwise accepts it.
        Assert.Equal("/help", Keys(Suggestions(), "/help", Enter).Read().Line);
        Assert.Equal("/help ", Keys(Suggestions(), "/he", Enter, Enter).Read().Line);
        Assert.Equal("/reasoning on ", Keys(Suggestions(), "/rea", Enter, "o", Enter, Enter).Read().Line);

        // Esc hides the list: Tab does nothing and Enter submits, until the token changes.
        Assert.Empty(Rows(Keys(Suggestions(), "/", Esc).Pause()));
        Assert.Equal("/", Keys(Suggestions(), "/", Esc, Tab, Enter).Read().Line);
        Assert.Equal("/help ", Keys(Suggestions(), "/", Esc, "he", Tab, Enter).Read().Line);
    }

    private static readonly string[] History = ["a", "b"];

    [Fact]
    public void UpRecallsNewestToOldestDownRestoresTheDraftAndRecalledEntriesEditLikeTypedText()
    {
        Assert.Equal("b", HistoryKeys(History, Up, Enter).Read().Line);
        Assert.Equal("a", HistoryKeys(History, Up, Up, Enter).Read().Line);
        // ↑ at the oldest entry changes nothing.
        Assert.Equal("a", HistoryKeys(History, Up, Up, Up, Enter).Read().Line);

        // ↓ returns to the draft, with the cursor at its end; ↓ at the draft changes nothing.
        Assert.Equal("b", HistoryKeys(History, "dra", Up, Enter).Read().Line);
        Assert.Equal("draft", HistoryKeys(History, "dra", Up, Down, "ft", Enter).Read().Line);
        Assert.Equal("dra", HistoryKeys(History, "dra", Up, Up, Down, Down, Down, Enter).Read().Line);

        // A recalled entry edits like typed text, the cursor at its end; moving away and back shows it as submitted.
        Assert.Equal((LineEditorOutcome.Submitted, "b2"), HistoryKeys(History, Up, "2", Enter).Read());
        Assert.Equal("Xb", HistoryKeys(History, Up, Left, "X", Enter).Read().Line);
        Assert.Equal("", HistoryKeys(History, Up, Backspace, Enter).Read().Line);
        Assert.Equal("b", HistoryKeys(History, Up, "2", Up, Down, Enter).Read().Line);
    }

    [Fact]
    public void APasteIsHeldUntilEnterAndInsertedAtTheCursorWithReturnsAsLineBreaksTabsKeptAndControlsDropped()
    {
        // Nothing is drawn before the end marker, and a pasted return does not submit.
        Assert.Equal("", PasteKeys(null, PasteStart, "abc\rdef\tghi").Pause());
        Assert.Equal((LineEditorOutcome.Submitted, "a\nb"), PasteKeys(null, Paste("a\rb"), Idle.Gap, Enter).Read());

        Assert.Equal("x1\n2y", PasteKeys(null, "x", Paste("1\r2"), "y", Enter).Read().Line);
        Assert.Equal("a1\n2b", PasteKeys(null, "ab", Left, Paste("1\n2"), Enter).Read().Line);

        Assert.Equal("a\n\tb", PasteKeys(null, Paste("a\r\n\tb\u0007"), Enter).Read().Line);
        Assert.Equal("a\n\nb", PasteKeys(null, Paste("a\r\rb"), Enter).Read().Line);
        Assert.Equal("ab", PasteKeys(null, Paste("a\u0004\u0001\u007fb"), Enter).Read().Line);
        // Enter and Tab keys inside a paste are a line break and a tab, not a submit or an accept.
        Assert.Equal("a\n\tb", PasteKeys(Suggestions(), PasteStart, "a", Enter, Tab, "b", PasteEnd, Enter).Read().Line);
    }

    [Fact]
    public void AnEndMarkerSplitAcrossChunksStillEndsThePaste()
    {
        // A large paste arrives in chunks; the Esc is the last key of one, the rest of the marker starts the next.
        Assert.Equal("a\nb", PasteKeys(null, PasteStart, "a\rb", Esc, Idle.Gap, "[201~", Enter).Read().Line);
        Assert.Equal("a\nb", PasteKeys(null, PasteStart, "a\rb", Esc, "[20", Idle.Gap, "1~", Enter).Read().Line);
        // A split Esc whose keys turn out not to be the marker are pasted text.
        Assert.Equal("a[xb", PasteKeys(null, PasteStart, "a", Esc, Idle.Gap, "[xb", PasteEnd, Enter).Read().Line);
    }

    [Fact]
    public void CtrlCInsideAPasteEndsItAndClearsTheLine()
    {
        // The typed text goes too; still reading, and no longer in a paste: Enter submits.
        Assert.Equal((LineEditorOutcome.Submitted, ""), PasteKeys(null, "x", PasteStart, "abc", CtrlC, Enter).Read());
        Assert.Equal("z", PasteKeys(null, PasteStart, "abc", CtrlC, "z", Enter).Read().Line);
        // On an empty line too it only ends the paste; a second Ctrl+C interrupts.
        Assert.Equal(LineEditorOutcome.Interrupted, PasteKeys(null, PasteStart, "abc", CtrlC, CtrlC).Read().Outcome);
    }

    [Fact]
    public void LongAndWideInputScrollsOnOneRowAndTheCursorColumnCountsDisplayWidth()
    {
        // At 80 columns, "> " and 77 letters fit; the cursor stays on the row.
        string letters = string.Concat(Enumerable.Range(0, 300).Select(i => (char)('a' + i % 26)));
        string output = Keys(null, letters).Pause();
        Assert.DoesNotContain("\n", output);
        Assert.Equal(letters[^77..], LastRow(output));
        Assert.Equal(79, CursorColumn(output));
        output = Keys(null, letters, Home).Pause();
        Assert.Equal(letters[..77], LastRow(output));
        Assert.Equal(2, CursorColumn(output));

        // Wide characters take two columns each, so 38 fit.
        string wide = string.Concat(Enumerable.Range(0, 60).Select(i => (char)(0x4E00 + i)));
        output = Keys(null, wide).Pause();
        Assert.DoesNotContain("\n", output);
        Assert.Equal(wide[^38..], LastRow(output));
        Assert.Equal(78, CursorColumn(output));
        output = Keys(null, wide, Home).Pause();
        Assert.Equal(wide[..38], LastRow(output));
        Assert.Equal(2, CursorColumn(output));

        // A wide character or an emoji counts two columns, a combining mark none.
        Assert.Equal(2 + 6, CursorColumn(Keys(null, "日本語").Pause()));
        Assert.Equal(2 + 3, CursorColumn(Keys(null, "a\U0001F600").Pause()));
        Assert.Equal(2 + 1, CursorColumn(Keys(null, "a\U0001F600", Left).Pause()));
        Assert.Equal(2 + 2, CursorColumn(Keys(null, "e\u0301x").Pause()));
        Assert.Equal(2 + 1, CursorColumn(Keys(null, "e\u0301x", Left).Pause()));
    }

    [Fact]
    public void ShiftEnterInsertsANewlineAtTheCursorInsteadOfAcceptingOrSubmitting()
    {
        Assert.Equal("/pro\nnext", Keys(Suggestions(), "/pro", ShiftEnter, "next", Enter).Read().Line);
        Assert.Equal("a\n\nb", Keys(null, "ab", Left, ShiftEnter, ShiftEnter, Enter).Read().Line);
        Assert.Equal("ab", Keys(null, "a", ShiftEnter, Backspace, "b", Enter).Read().Line);
        Assert.Equal("a\nb", Keys(null, "a", new ConsoleKeyInfo('\n', ConsoleKey.J, false, false, true), "b", Enter).Read().Line);
        Assert.Equal("a\nb", PasteKeys(null, "a", Esc, "[13;2u", "b", Enter).Read().Line);
        Assert.Equal("a\nb", PasteKeys(null, "a", Esc, "[27;2;13~", "b", Enter).Read().Line);
        Assert.Equal("a[13;2b", PasteKeys(null, "a", Esc, "[13;2", "b", Enter).Read().Line);
    }

    [Fact]
    public void MultilineRedrawTracksTheActiveRowAndClearsRemovedRows()
    {
        var output = Keys(null, "a界", ShiftEnter, ShiftEnter, "b", Left, Left, Left).Pause();
        Assert.EndsWith("\u001b[1A\r> a界\u001b[K\r\n  \u001b[K\r\n  b\u001b[K\u001b[J\u001b[2A\r\u001b[5C", output);
        Assert.EndsWith("\u001b[1A\r> a\u001b[K\u001b[J\r\u001b[3C", Keys(null, "a", ShiftEnter, Backspace).Pause());
        Assert.EndsWith("\r> a\u001b[K\r\n  b c\u001b[K\u001b[J\r\u001b[5C", PasteKeys(null, Paste("a\rb\tc")).Pause());
    }

    [Fact]
    public void PreemptingAMultilineDraftClearsFromTheTopAndRestoresTheCursor()
    {
        var keys = new Queue<ConsoleKeyInfo>([Left]);
        var output = new List<string>();
        var editor = new LineEditor(keys.Dequeue, output.Add, () => 80, keyAvailable: () => keys.Count > 0,
            styleSubmitted: (prefix, text) => $"[{prefix}{text}]");
        var draft = editor.ReadLine("> ", "a\nbc", 4, preempt: () => true);
        Assert.Equal(LineEditorOutcome.Preempted, draft.Outcome);
        Assert.Equal(3, draft.Cursor);
        Assert.Equal("\u001b[1A\r\u001b[J", output[^1]);

        keys.Enqueue(new ConsoleKeyInfo('!', 0, false, false, false));
        keys.Enqueue(Enter);
        Assert.Equal("a\nb!c", editor.ReadLine("> ", draft.Line!, draft.Cursor).Line);
        Assert.Equal("\u001b[1A\r\u001b[J[> a]\r\n[  b!c]\r\n", output[^1]);
    }

    [Fact]
    public void ShortPaneKeepsThePromptAndSelectedSuggestionVisible()
    {
        var keys = new Queue<ConsoleKeyInfo>([.. Type("/"), Down, Down, Tab, Enter]);
        var output = new List<string>();
        var editor = new LineEditor(keys.Dequeue, output.Add, () => 80, Suggestions(), height: () => 3);

        Assert.Equal("/ask ", editor.ReadLine("> ").Line);
        Assert.Equal(2, Rows(output[0]).Length);
        var scrolled = Rows(output[2]);
        Assert.Equal(2, scrolled.Length);
        Assert.StartsWith("/effort", scrolled[0]);
        Assert.StartsWith("/ask", scrolled[1]);
        Assert.Contains("\u001b[7m/ask", output[2]);
        Assert.Contains("\u001b[2A", output[2]);
    }

    [Fact]
    public void OneRowPaneDoesNotAcceptInvisibleSuggestions()
    {
        var keys = new Queue<ConsoleKeyInfo>([.. Type("/he"), Enter, Enter]);
        var output = new List<string>();
        var editor = new LineEditor(keys.Dequeue, output.Add, () => 80, Suggestions(), height: () => 1);

        Assert.Equal("/he", editor.ReadLine("> ").Line);
        Assert.Empty(Rows(output[0]));
    }

    [Fact]
    public void TallDraftScrollsWithCursorAndSubmitsAllRowsFromTheFirstRow()
    {
        var keys = new Queue<ConsoleKeyInfo>([Home, Enter]);
        var output = new List<string>();
        var editor = new LineEditor(keys.Dequeue, output.Add, () => 80, height: () => 2);
        const string text = "first\r\nsecond\nlast";
        Assert.Equal(text, editor.ReadLine("> ", text, text.Length).Line);
        Assert.Equal("\r> second\u001b[K\r\n  last\u001b[K\u001b[J\r\u001b[6C", output[0]);
        Assert.Equal("\u001b[1A\r> first\u001b[K\r\n  second\u001b[K\u001b[J\u001b[1A\r\u001b[2C", output[1]);
        Assert.Equal("\r\u001b[J> first\r\n  second\r\n  last\r\n", output[2]);
    }

    [Theory]
    [InlineData("a\tb", "a b")]
    [InlineData("a\u202Eb\u2066c", "a_b_c")] // bidi controls
    [InlineData("a\u2028b\u2029c", "a_b_c")] // line and paragraph separators
    public void TheRowShowsPlaceholdersForTabsAndUnsafeCharactersAndTheRawTextIsSubmitted(string pasted, string row)
    {
        var run = PasteKeys(null, Paste(pasted), Enter);
        Assert.Equal(pasted.Replace('\r', '\n'), run.Read().Line);
        string output = run.Output.ToString();
        Assert.Equal(row, LastRow(output));
        Assert.DoesNotContain(output.Replace("\r\n", ""), c => c is '\n' or '\t' or '\u202E' or '\u2066' or '\u2028' or '\u2029');
    }

    [Fact]
    public void AcceptingAFileReplacesTheAtQueryWithTheRelativePath()
    {
        Assert.Equal("see src/CodeNinja/Cli/Repl.cs and more",
            Keys(Suggestions(), "see  and more", Home, Right, Right, Right, Right, "@src/Repl", Tab, Enter).Read().Line);
    }

    [Fact]
    public void ShiftTabRotatesThePromptAndKeepsTheTextAndCursor()
    {
        var (rotate, prompts) = Rotation();
        string output = HookKeys(null, rotate, null, "fix the", Left, Left, Left, Left, ShiftTab).Pause("ask> ");
        Assert.Equal(["plan> "], prompts);
        // The row is redrawn with the new prompt, the cursor after "fix" (6 prompt columns + 3).
        Assert.EndsWith("\rplan> fix the\u001b[K\u001b[J\r\u001b[9C", output);
        Assert.Equal("fix! the", HookKeys(null, Rotation().Rotate, null, "fix the", Left, Left, Left, Left, ShiftTab, "!", Enter)
            .Read("ask> ").Line);

        // Without a rotate hook Shift+Tab does nothing, and the back-tab sequence is swallowed, not typed.
        Assert.Equal("acb", Keys(null, "ab", ShiftTab, Left, ShiftTab, "c", Enter).Read().Line);
        Assert.Equal("ab", PasteKeys(null, "a", BackTab, "b", Enter).Read().Line);
    }

    [Fact]
    public void CtrlGSubmitsTheTextTheEditorHookReturns()
    {
        string? given = null;
        var run = HookKeys(null, null, text => { given = text; return "full prompt"; }, "draft", Left, CtrlG);
        Assert.Equal((LineEditorOutcome.Submitted, "full prompt"), run.Read("ask> "));
        Assert.Equal("draft", given);
        // The row was cleared before the hook ran, then the submitted text was shown and the line ended.
        Assert.Contains("\r\u001b[J", run.Output.ToString());
        Assert.EndsWith("\rask> full prompt\u001b[K\u001b[J\r\u001b[16C\r\n", run.Output.ToString());

        // With nothing saved, the typed text is redrawn with its list, and editing goes on.
        Assert.Contains("\r\u001b[J\rask> /pro\u001b[K\r\n\u001b[7m/profile",
            HookKeys(Suggestions(), null, _ => null, "/pro", CtrlG).Pause("ask> "));
        Assert.Equal("/pro!", HookKeys(null, null, _ => null, "/pro", CtrlG, "!", Enter).Read("ask> ").Line);
    }

    [Fact]
    public void Preempt_WhileWaitingForAKey_EndsTheRead_ClearsTheRow_AndReturnsTheDraftAndCursor()
    {
        var keys = new Queue<ConsoleKeyInfo>(Type("ab").Append(Left));
        var output = new StringBuilder();
        int asked = 0;
        var editor = new LineEditor(() => keys.Dequeue(), text => output.Append(text), () => 80, keyAvailable: () => keys.Count > 0);

        var result = editor.ReadLine("> ", preempt: () => ++asked > 0 && keys.Count == 0);

        Assert.Equal(LineEditorOutcome.Preempted, result.Outcome);
        Assert.Equal("ab", result.Line);
        Assert.Equal(1, result.Cursor);
        Assert.EndsWith("\r\u001b[J", output.ToString());
        Assert.True(asked > 0);
    }

    [Fact]
    public void ARead_StartsWithTheInitialTextAndCursor_ShownAtOnce()
    {
        var keys = new Queue<ConsoleKeyInfo>(Type("X").Append(Enter));
        var output = new StringBuilder();
        var editor = new LineEditor(() => keys.Dequeue(), text => output.Append(text), () => 80, keyAvailable: () => keys.Count > 0);

        var result = editor.ReadLine("> ", "abc", 1, preempt: () => false);

        Assert.Equal((LineEditorOutcome.Submitted, "aXbc"), (result.Outcome, result.Line));
        Assert.StartsWith("\r> abc", output.ToString());
    }

    [Fact]
    public void Preempt_WithoutAKeyAvailabilityCheck_IsNeverAsked()
    {
        var keys = new Queue<ConsoleKeyInfo>(Type("hi").Append(Enter));
        var editor = new LineEditor(() => keys.Dequeue(), _ => { }, () => 80);

        var result = editor.ReadLine("> ", preempt: () => throw new InvalidOperationException("asked"));

        Assert.Equal((LineEditorOutcome.Submitted, "hi"), (result.Outcome, result.Line));
    }
}
