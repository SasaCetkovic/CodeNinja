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
    private static readonly ConsoleKeyInfo ShiftTab = new('\t', ConsoleKey.Tab, true, false, false);
    private static readonly object[] BackTab = [Esc, "[Z"];

    private static IEnumerable<ConsoleKeyInfo> Type(string text) => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false));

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
        var settings = new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["alpha"] = new(ModelId: "alpha-model"),
            ["beta"] = new(ModelId: "beta-model")
        });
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

        Assert.Equal((LineEditorOutcome.Submitted, "x"), Keys(null, "some text", CtrlC, "x", Enter).Read());
        Assert.Equal((LineEditorOutcome.Interrupted, (string?)null), Keys(null, "some text", CtrlC, CtrlC).Read());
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

    [Theory]
    [InlineData("a\rb\tc", "a↵b c")] // a line break and a tab
    [InlineData("a\u202Eb\u2066c", "a_b_c")] // bidi controls
    [InlineData("a\u2028b\u2029c", "a_b_c")] // line and paragraph separators
    public void TheRowShowsPlaceholdersForLineBreaksTabsAndBidiControlsAndTheRawTextIsSubmitted(string pasted, string row)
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
}
