using System.Globalization;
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

    /// <summary>Thrown when the keys run out, so a test can inspect the editor mid-line.</summary>
    private sealed class OutOfKeys : Exception;

    /// <summary>In a <see cref="Run"/> with a key-availability check: the next key is not available until it is read.</summary>
    private sealed class Idle
    {
        public static readonly Idle Gap = new();
    }

    private sealed class Run
    {
        private readonly Queue<(ConsoleKeyInfo Key, bool Waits)> _keys = new();
        public StringBuilder Output { get; } = new();
        public int Width { get; set; } = 80;
        public Action<int>? OnKey { get; set; }
        public LineEditor Editor { get; }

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
            int read = 0;
            Editor = new LineEditor(() =>
            {
                if (_keys.Count == 0) throw new OutOfKeys();
                OnKey?.Invoke(++read);
                return _keys.Dequeue().Key;
            }, text => Output.Append(text), () => Width, source,
                keyAvailable ? () => _keys.Count > 0 && !_keys.Peek().Waits : null, history, rotate, editor);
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

    /// <summary>Keys for an editor that takes bracketed paste.</summary>
    private static Run PasteKeys(ISuggestionSource? source, params object[] keys) => new(source, keys, keyAvailable: true);

    /// <summary>Keys for an editor recalling <paramref name="history"/> (oldest first).</summary>
    private static Run HistoryKeys(IReadOnlyList<string> history, ISuggestionSource? source, params object[] keys) =>
        new(source, keys, history: history);

    /// <summary>Keys for an editor with the Shift+Tab and Ctrl+G hooks; with <paramref name="keyAvailable"/>, taking paste.</summary>
    private static Run HookKeys(ISuggestionSource? source, Func<string?>? rotate, Func<string, string?>? editor, bool keyAvailable,
        params object[] keys) => new(source, keys, keyAvailable: keyAvailable, rotate: rotate, editor: editor);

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

    private ISuggestionSource Suggestions(params string[] skills) => new ListedSuggestions(ReplSuggestionsFor(skills));

    private ReplSuggestions ReplSuggestionsFor(string[] skills)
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

        // The skill comes after every built-in command, the last of the list.
        int skill = ReplSuggestions.Commands.Count;
        int top = skill + 1 - LineEditor.MaxRows;
        object[] downs = Enumerable.Repeat<object>(Down, skill).ToArray();
        var down = Keys(Suggestions("review-guide"), ["/", .. downs]);
        var editor = down.Pause();
        Assert.Equal(skill, editor.Highlight);
        Assert.Equal("/review-guide", editor.List!.Items[editor.Highlight].Item);
        Assert.Equal(top, editor.Top);
        string[] rows = Rows(down.Output.ToString());
        Assert.Equal(LineEditor.MaxRows, rows.Length);
        Assert.StartsWith(ReplSuggestions.Commands[top].Item, rows[0]);
        Assert.StartsWith("\u001b[7m/review-guide", rows[^1]);
        Assert.Equal("/review-guide ", Keys(Suggestions("review-guide"), ["/", .. downs, Tab, Enter]).Read().Line);

        // Wrapping goes to the bottom and back to the top.
        var up = Keys(Suggestions("review-guide"), "/", Up).Pause();
        Assert.Equal((skill, top), (up.Highlight, up.Top));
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

        Assert.Equal("/reasoning on ", Keys(Suggestions(), "/rea", Enter, "o", Enter, Enter).Read().Line);
    }

    [Fact]
    public void AnArgumentListReadsTheTrimmedArgumentSoEnterSubmitsAndTabAcceptsWhatTheCommandParses()
    {
        // DW-234: whitespace after the exact argument keeps the list, and Enter submits the line unchanged.
        var trailing = Keys(Suggestions(), "/profile alpha ").Pause();
        Assert.Equal(["alpha"], trailing.List!.Items.Select(i => i.Item));
        Assert.Equal("/profile alpha ", Keys(Suggestions(), "/profile alpha ", Enter).Read().Line);

        // DW-235: with the cursor in the tab run before the argument, the list matches it and Tab accepts over it.
        var inRun = PasteKeys(Suggestions(), Paste("/profile\t\tal"), Left, Left, Left).Pause();
        Assert.Equal(9, inRun.Cursor);
        Assert.Equal(["alpha"], inRun.List!.Items.Select(i => i.Item));

        string? line = PasteKeys(Suggestions(), Paste("/profile\t\tal"), Left, Left, Left, Tab, Enter).Read().Line;
        Assert.Equal("/profile\t\talpha ", line);
        Assert.Equal("alpha", line!["/profile".Length..].Trim());

        // With a longer name listed first, the exact name is highlighted, so Enter still submits the line unchanged.
        string project = Directory.CreateDirectory(Path.Combine(_root, "prefix-project")).FullName;
        ReplSuggestions PrefixSharing() => new(project, new Settings(Profiles: new Dictionary<string, Profile>
            {
                ["ds-2"] = new(ModelId: "ds-2-model"),
                ["ds"] = new(ModelId: "ds-model")
            }), () => SkillCatalog.Empty, _ => true, Path.Combine(_root, "sessions"), () => null,
            new SensitiveFiles(project), _ => Task.FromResult(new List<string>()));
        Assert.Equal(["ds", "ds-2"], Keys(PrefixSharing(), "/profile ds ").Pause().List!.Items.Select(i => i.Item));
        Assert.Equal("/profile ds ", Keys(PrefixSharing(), "/profile ds ", Enter).Read().Line);
    }

    [Fact]
    public void ArrowsMoveTheHighlightAndWrap()
    {
        var editor = Keys(Suggestions(), "/", Down, Down, Down, Up).Pause();
        Assert.Equal(2, editor.Highlight);
        Assert.Equal("/exit ", Keys(Suggestions(), "/", Up, Tab, Enter).Read().Line);
    }

    [Fact]
    public void EscHidesTheListUntilTheTokenChanges()
    {
        var hidden = Keys(Suggestions(), "/", Esc).Pause();
        Assert.Null(hidden.List);

        var moved = Keys(Suggestions(), "/", Esc, Left, Right).Pause();
        Assert.Null(moved.List);

        var back = Keys(Suggestions(), "/", Esc, "h").Pause();
        Assert.Equal(["/handoff", "/help"], back.List!.Items.Select(i => i.Item));

        // With the list hidden, Enter submits and Tab does nothing.
        Assert.Equal("/", Keys(Suggestions(), "/", Esc, Tab, Enter).Read().Line);
    }

    private static readonly string[] History = ["a", "b"];

    [Fact]
    public void UpRecallsTheNewestEntryThenOlderOnesAndStaysAtTheOldest()
    {
        var newest = HistoryKeys(History, null, Up).Pause();
        Assert.Equal(("b", 1), (newest.Text, newest.Cursor));
        Assert.Equal("a", HistoryKeys(History, null, Up, Up).Pause().Text);

        var twice = HistoryKeys(History, null, Up, Up);
        var thrice = HistoryKeys(History, null, Up, Up, Up);
        Assert.Equal("a", thrice.Pause().Text);
        twice.Pause();
        // The ↑ at the oldest entry redraws nothing.
        Assert.Equal(twice.Output.ToString(), thrice.Output.ToString());
    }

    [Fact]
    public void DownReturnsToTheDraftWithTheCursorAtItsEnd()
    {
        Assert.Equal("b", HistoryKeys(History, null, "dra", Up).Pause().Text);
        var back = HistoryKeys(History, null, "dra", Up, Down).Pause();
        Assert.Equal(("dra", 3), (back.Text, back.Cursor));
        Assert.Equal("dra", HistoryKeys(History, null, "dra", Up, Up, Down, Down).Pause().Text);
    }

    [Fact]
    public void DownWithNothingNewerChangesNothingAndRedrawsNothing()
    {
        var empty = HistoryKeys(History, null, Down);
        empty.Pause();
        Assert.Equal("", empty.Output.ToString());

        var typed = HistoryKeys(History, null, "x");
        var typedThenDown = HistoryKeys(History, null, "x", Down);
        typed.Pause();
        Assert.Equal(("x", 1), (typedThenDown.Pause().Text, typedThenDown.Editor.Cursor));
        Assert.Equal(typed.Output.ToString(), typedThenDown.Output.ToString());
    }

    [Fact]
    public void WithNoHistoryTheArrowsChangeNothing()
    {
        var plain = Keys(null, "ab");
        var arrows = Keys(null, "ab", Up, Down, Up);
        plain.Pause();
        Assert.Equal(("ab", 2), (arrows.Pause().Text, arrows.Editor.Cursor));
        Assert.Equal(plain.Output.ToString(), arrows.Output.ToString());
    }

    [Fact]
    public void ARecalledEntryIsEditedAndSubmittedLikeTypedText()
    {
        Assert.Equal((LineEditorOutcome.Submitted, "b2"), HistoryKeys(History, null, Up, "2", Enter).Read());
        Assert.Equal("Xb", HistoryKeys(History, null, Up, Left, "X", Enter).Read().Line);
        Assert.Equal("", HistoryKeys(History, null, Up, Backspace, Enter).Read().Line);
    }

    [Fact]
    public void MovingAwayFromAnEditedEntryAndBackShowsItAsSubmitted()
    {
        Assert.Equal("b", HistoryKeys(History, null, Up, "2", Up, Down).Pause().Text);
        Assert.Equal("a", HistoryKeys(History, null, Up, Up, "1", Down, Up).Pause().Text);
    }

    [Fact]
    public void WithTheListOpenTheArrowsMoveTheHighlightAndEscThenUpRecalls()
    {
        var open = HistoryKeys(History, Suggestions(), "/", Up).Pause();
        Assert.Equal("/", open.Text);
        Assert.NotNull(open.List);
        Assert.Equal(open.List!.Items.Count - 1, open.Highlight);

        var recalled = HistoryKeys(History, Suggestions(), "/", Esc, Up).Pause();
        Assert.Equal("b", recalled.Text);
        Assert.Null(recalled.List);
    }

    [Fact]
    public void ARecalledCommandOpensNoListUntilItIsEdited()
    {
        string[] history = ["a", "/pro"];
        var recalled = HistoryKeys(history, Suggestions(), Up).Pause();
        Assert.Equal("/pro", recalled.Text);
        Assert.Null(recalled.List);

        // ↑ goes on through history instead of moving a list highlight.
        Assert.Equal("a", HistoryKeys(history, Suggestions(), Up, Up).Pause().Text);

        var edited = HistoryKeys(history, Suggestions(), Up, "f").Pause();
        Assert.Equal("/prof", edited.Text);
        Assert.Equal(["/profile"], edited.List!.Items.Select(i => i.Item));
    }

    [Fact]
    public void TheDraftIsSavedAgainAfterARoundTrip()
    {
        Assert.Equal("draft", HistoryKeys(History, null, "dra", Up, Down, "ft", Up, Down).Pause().Text);
        // Typed text equal to the newest entry is still the draft.
        var same = HistoryKeys(History, null, "b", Up).Pause();
        Assert.Equal(("b", 1), (same.Text, same.Cursor));
        Assert.Equal("b", HistoryKeys(History, null, "b", Up, Down).Pause().Text);
        Assert.Equal("a", HistoryKeys(History, null, "b", Up, Up).Pause().Text);
    }

    [Fact]
    public void ARecalledMultiLineEntryShowsArrowsOpensNoListAndSubmitsItsLineBreaks()
    {
        var run = HistoryKeys(["x\ny"], Suggestions(), Up);
        var editor = run.Pause();
        Assert.Equal("x\ny", editor.Text);
        Assert.Null(editor.List);
        Assert.Equal("x↵y", LastRow(run.Output.ToString()));
        Assert.Equal("x\ny", HistoryKeys(["x\ny"], Suggestions(), Up, Enter).Read().Line);
    }

    [Fact]
    public void ARecalledEntryIsShownByTheRowsRulesAndSubmittedAsItIs()
    {
        var run = HistoryKeys(["a\u202eb\tc"], null, Up, Enter);
        Assert.Equal("a\u202eb\tc", run.Read().Line);
        Assert.Equal("a_b c", LastRow(run.Output.ToString()));
    }

    [Fact]
    public void CtrlCClearsARecalledEntryAndTheNextUpShowsTheNewest()
    {
        var cleared = HistoryKeys(History, null, Up, Up, CtrlC).Pause();
        Assert.Equal("", cleared.Text);
        Assert.Equal("b", HistoryKeys(History, null, Up, Up, CtrlC, Up).Pause().Text);
        // The draft went with the line.
        Assert.Equal("", HistoryKeys(History, null, "dra", Up, CtrlC, Up, Down).Pause().Text);
        // Ctrl+C inside a paste clears the line the same way.
        Assert.Equal("b", new Run(null, [Up, Up, PasteStart, "abc", CtrlC, Up], keyAvailable: true, history: History).Pause().Text);
    }

    [Fact]
    public void EachReadStartsAtTheNewestEntryOfTheHistoryAsItIsThen()
    {
        var history = new List<string> { "a", "b" };
        var run = HistoryKeys(history, null, Up, Enter, Up, Enter, Up, Up, Enter);
        Assert.Equal("b", run.Read().Line);
        history.Add("c");
        Assert.Equal("c", run.Read().Line);
        Assert.Equal("b", run.Read().Line);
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

    [Fact]
    public void APastedBlockIsHeldUntilEnterAndShownWithArrows()
    {
        var run = PasteKeys(null, Paste("a\rb"), Idle.Gap, Enter);
        var (outcome, line) = run.Read();
        Assert.Equal(LineEditorOutcome.Submitted, outcome);
        Assert.Equal("a\nb", line);
        Assert.Equal("a↵b", LastRow(run.Output.ToString()));
    }

    [Fact]
    public void APasteIsInsertedAtTheCursorBetweenTypedText()
    {
        Assert.Equal("x1\n2y", PasteKeys(null, "x", Paste("1\r2"), "y", Enter).Read().Line);
        Assert.Equal("a1\n2b", PasteKeys(null, "ab", Left, Paste("1\n2"), Enter).Read().Line);
    }

    [Fact]
    public void APasteKeepsTabsJoinsCrLfAndDropsOtherControlCharacters()
    {
        var run = PasteKeys(null, Paste("a\r\n\tb\u0007"), Enter);
        Assert.Equal("a\n\tb", run.Read().Line);
        Assert.Equal("a↵ b", LastRow(run.Output.ToString()));
        Assert.Equal("a\n\nb", PasteKeys(null, Paste("a\n\nb"), Enter).Read().Line);
        Assert.Equal("a\n\nb", PasteKeys(null, Paste("a\r\rb"), Enter).Read().Line);
        Assert.Equal("ab", PasteKeys(null, Paste("a\u0004\u0001\u007fb"), Enter).Read().Line);
        // Enter and Tab keys inside a paste are a line break and a tab, not a submit or an accept.
        Assert.Equal("a\n\tb", PasteKeys(Suggestions(), PasteStart, "a", Enter, Tab, "b", PasteEnd, Enter).Read().Line);
    }

    [Fact]
    public void APasteIsDrawnOnceWhenItEnds()
    {
        var run = PasteKeys(null, PasteStart, "abc\rdef\tghi");
        run.Pause();
        Assert.Equal(string.Empty, run.Output.ToString());

        var ended = PasteKeys(null, Paste("abc\rdef"));
        var editor = ended.Pause();
        Assert.Equal(1, ended.Output.ToString().Split("\r> ").Length - 1);
        Assert.Equal(("abc\ndef", 7), (editor.Text, editor.Cursor));
    }

    [Fact]
    public void TheRowGetsNoRawLineBreakOrTab()
    {
        var run = PasteKeys(Suggestions(), "/", Paste("\tx\ry\r\nz\t"), Left, Left, Enter);
        Assert.Equal("/\tx\ny\nz\t", run.Read().Line);
        string output = run.Output.ToString();
        Assert.DoesNotContain('\t', output);
        Assert.DoesNotContain('\n', output.Replace("\r\n", string.Empty));
    }

    [Fact]
    public void TheCursorColumnIsMeasuredOnTheShownText()
    {
        var run = PasteKeys(null, Paste("a\rb\tc"), Left);
        run.Pause();
        // "> a↵b c" with the cursor before c.
        Assert.Equal(6, CursorColumn(run.Output.ToString()));
    }

    [Fact]
    public void TheRowShowsBidiControlsAsPlaceholders()
    {
        var typed = Keys(null, "a\u202eb\u2066c", Enter);
        Assert.Equal("a\u202eb\u2066c", typed.Read().Line);
        Assert.Equal("a_b_c", LastRow(typed.Output.ToString()));
        Assert.DoesNotContain('\u202e', typed.Output.ToString());
        Assert.DoesNotContain('\u2066', typed.Output.ToString());

        var pasted = PasteKeys(null, Paste("a\u202eb\u2066c"), Enter);
        Assert.Equal("a\u202eb\u2066c", pasted.Read().Line);
        Assert.Equal("a_b_c", LastRow(pasted.Output.ToString()));
        Assert.DoesNotContain('\u202e', pasted.Output.ToString());
        Assert.DoesNotContain('\u2066', pasted.Output.ToString());
    }

    [Fact]
    public void TheCursorColumnCountsABidiPlaceholder()
    {
        var run = Keys(null, "a\u202eb", Left);
        var editor = run.Pause();
        Assert.Equal(("a\u202eb", 2), (editor.Text, editor.Cursor));
        // "> a_" before the cursor.
        Assert.Equal(4, CursorColumn(run.Output.ToString()));
    }

    [Fact]
    public void TheRowKeepsTheJoinersOfEmojiSequences()
    {
        const string family = "\U0001F468\u200d\U0001F469";
        const string flag = "\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F";
        foreach (string text in new[] { family, flag })
        {
            var run = PasteKeys(null, Paste(text), Enter);
            Assert.Equal(text, run.Read().Line);
            Assert.Equal(text, LastRow(run.Output.ToString()));
        }
    }

    [Fact]
    public void TheRowShowsASupplementaryFormatCharacterAsOnePlaceholderPerUnit()
    {
        var run = PasteKeys(null, Paste("a\U000E0001b"), Enter);
        Assert.Equal("a\U000E0001b", run.Read().Line);
        Assert.Equal("a__b", LastRow(run.Output.ToString()));
    }

    [Fact]
    public void TheRowKeepsExactlyTheFormatCharactersThatJoinAGraphemeCluster()
    {
        for (int scalar = 0; scalar <= 0x10FFFF; scalar++)
        {
            if (scalar is >= 0xD800 and <= 0xDFFF) continue;
            string c = char.ConvertFromUtf32(scalar);
            if (CharUnicodeInfo.GetUnicodeCategory(c, 0) != UnicodeCategory.Format) continue;

            // A tag character joins only inside an emoji tag sequence, so it is probed in one.
            (string before, string after) = scalar switch
            {
                >= 0xE0020 and <= 0xE007E => ("\U0001F3F4", "\U000E007F"),
                0xE007F => ("\U0001F3F4\U000E0067", ""),
                _ => ("a", "a")
            };
            bool joins = scalar is >= 0xE0020 and <= 0xE007F
                ? StringInfo.GetNextTextElementLength(before + c + after) == before.Length + c.Length + after.Length
                : StringInfo.GetNextTextElementLength("a" + c) > 1
                    || StringInfo.GetNextTextElementLength(c + "a") > c.Length;
            var run = PasteKeys(null, Paste(before + c + after), Enter);
            Assert.Equal(before + c + after, run.Read().Line);
            string expected = before + (joins ? c : new string('_', c.Length)) + after;
            Assert.True(expected == LastRow(run.Output.ToString()), $"U+{scalar:X4}");
        }
    }

    [Fact]
    public void TheRowShowsTheControlCharactersOfAnAcceptedSuggestionAsPlaceholders()
    {
        const string item = "/x\u001b[2J\u0007\u009b";
        var source = new FixedSource((line, _) => line == "/p" ? new SuggestionList(0, 2, [new(item)], false) : null);
        var run = Keys(source, "/p", Tab);
        var editor = run.Pause();
        Assert.Equal((item, item.Length), (editor.Text, editor.Cursor));
        string row = LastRow(run.Output.ToString());
        Assert.Equal("/x_[2J__", row);
        Assert.DoesNotContain('\u001b', row);
        Assert.DoesNotContain('\u0007', row);
        Assert.DoesNotContain('\u009b', row);
        // "> /x_[2J__" before the cursor.
        Assert.Equal(2 + 8, CursorColumn(run.Output.ToString()));

        Assert.Equal(item, Keys(source, "/p", Tab, Enter).Read().Line);
    }

    [Fact]
    public void TheRowShowsLineAndParagraphSeparatorsAsPlaceholders()
    {
        const string text = "a\u2028b\u2029c";
        foreach (var run in new[] { Keys(null, text, Enter), PasteKeys(null, Paste(text), Enter) })
        {
            Assert.Equal(text, run.Read().Line);
            Assert.Equal("a_b_c", LastRow(run.Output.ToString()));
            Assert.DoesNotContain('\u2028', run.Output.ToString());
            Assert.DoesNotContain('\u2029', run.Output.ToString());
        }
    }

    [Theory]
    [InlineData("a\U000E0041\U000E0042b", "a____b")]
    [InlineData("\U0001F3F4\U000E0067b", "\U0001F3F4__b")]
    [InlineData("a\U000E007F", "a__")]
    [InlineData("\U0001F3F4\U000E007F", "\U0001F3F4__")]
    [InlineData("\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F",
        "\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F")]
    public void TheRowShowsTagCharactersOnlyInsideAnEmojiTagSequence(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Theory]
    [InlineData("\u200da", "_a")]
    [InlineData("a\u200d", "a_")]
    [InlineData("a \u200cb", "a _b")]
    [InlineData("a\u200c\u200db", "a__b")]
    [InlineData("a\u200d\nb", "a_↵b")]
    [InlineData("a\u200c\u2028b", "a__b")]
    [InlineData("a\u2029\u200db", "a__b")]
    [InlineData("\U0001F468\u200d\U0001F469", "\U0001F468\u200d\U0001F469")]
    [InlineData("\U0001F3F3\ufe0f\u200d\U0001F308", "\U0001F3F3\ufe0f\u200d\U0001F308")]
    [InlineData("\u0645\u06cc\u200c\u062e\u0648\u0627\u0647\u0645", "\u0645\u06cc\u200c\u062e\u0648\u0627\u0647\u0645")]
    public void TheRowShowsAJoinerOnlyBetweenTwoJoinableCharacters(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Fact]
    public void TheRowShowsAJoinerNextToALoneSurrogateAsAPlaceholder()
    {
        // A lone surrogate cannot be xUnit inline data.
        foreach (var (text, row) in new[] { ("a\u200d\ud800", "a__"), ("\ud800\u200da", "__a"), ("\udc00\u200da", "__a") })
        {
            var run = PasteKeys(null, Paste(text), Enter);
            Assert.Equal(text, run.Read().Line);
            Assert.Equal(row, LastRow(run.Output.ToString()));
        }
    }

    [Theory]
    [InlineData("\u06001", "\u06001")]
    [InlineData("\u0600 1", "_ 1")]
    [InlineData("1\u0600", "1_")]
    [InlineData("\u0600\n1", "_↵1")]
    public void TheRowShowsAPrependSignOnlyBeforeAJoinableCharacter(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Fact]
    public void TheRowShowsALoneSurrogateAsAPlaceholder()
    {
        // A lone surrogate cannot be xUnit inline data.
        foreach (string text in new[] { "a\ud800b", "a\udc00b" })
        {
            var run = PasteKeys(null, Paste(text), Enter);
            Assert.Equal(text, run.Read().Line);
            string output = run.Output.ToString();
            Assert.Equal("a_b", LastRow(output));
            Assert.DoesNotContain(text[1], output);
        }
    }

    [Theory]
    [InlineData("a\u115Fb\u1160c\u3164d\uFFA0e", "a_b_c_d_e")]
    [InlineData("a\uE000b", "a_b")]
    [InlineData("a\U000F0000b", "a__b")]
    [InlineData("a\uFFFFb", "a_b")]
    [InlineData("a\U0010FFFFb", "a__b")]
    [InlineData("a\u0378b", "a_b")]
    public void TheRowShowsBlankCharactersAsPlaceholders(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Theory]
    [InlineData("\u0301a", "_a")]
    [InlineData("a\n\u0301", "a↵_")]
    [InlineData("\u0301\u0302", "__")]
    [InlineData("a\u202E\u0301", "a__")]
    [InlineData("\uE000\u0301", "__")]
    [InlineData("\u3164\u20DD", "__")]
    [InlineData("\u093Ea", "_a")]
    [InlineData("\t\u0301", " _")]
    public void TheRowShowsAMarkWithoutABaseAsAPlaceholder(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Theory]
    [InlineData("\uFE0Fa", "_a")]
    [InlineData("a\uFE0F\uFE0F", "a\uFE0F_")]
    [InlineData("a\U000E0100\U000E0101", "a\U000E0100__")]
    [InlineData("e\u0301\uFE00", "e\u0301\uFE00")]
    [InlineData("a\u200D\uFE0F", "a\u200D_")]
    [InlineData("e\uFE00\u0301\uFE01", "e\uFE00\u0301_")]
    [InlineData("a\u034F\u034F", "a\u034F_")]
    [InlineData("\u17B4a", "_a")]
    [InlineData("a\u17B5\u17B5", "a\u17B5_")]
    [InlineData("a\u180B\u180F", "a\u180B_")]
    [InlineData("a\u180C\u180D", "a\u180C_")]
    public void TheRowShowsAnInvisibleMarkOnlyDirectlyAfterABaseOrAVisibleMark(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Theory]
    [InlineData("e\u0301\u0302")]
    [InlineData(" \u0301")]
    [InlineData("\u2764\uFE0F")]
    [InlineData("1\uFE0F\u20E3")]
    [InlineData("\U0001F3F3\uFE0F\u200D\U0001F308")]
    [InlineData("\u09B0\u200D\u09CD\u09AF")]
    [InlineData("\u1100\u1161\u11A8")]
    public void TheRowKeepsCorrectlyJoinedSequences(string text)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(text, LastRow(run.Output.ToString()));
    }

    [Theory]
    [InlineData("\uE000\u200Da", "__a")]
    [InlineData("\u0600\uE000", "__")]
    [InlineData("\uE000\u200D\u0301", "___")]
    public void TheRowShowsAJoinerOrPrependSignNextToABlankCharacterAsAPlaceholder(string text, string row)
    {
        var run = PasteKeys(null, Paste(text), Enter);
        Assert.Equal(text, run.Read().Line);
        Assert.Equal(row, LastRow(run.Output.ToString()));
    }

    [Fact]
    public void TheCursorColumnCountsABlankPlaceholder()
    {
        var run = PasteKeys(null, Paste("a\u3164b"), Left);
        var editor = run.Pause();
        Assert.Equal(("a\u3164b", 2), (editor.Text, editor.Cursor));
        // "> a_" before the cursor.
        Assert.Equal(2 + 2, CursorColumn(run.Output.ToString()));

        // "> _a" before the cursor at the end.
        var stranded = PasteKeys(null, Paste("\u0301a"));
        stranded.Pause();
        Assert.Equal(2 + 2, CursorColumn(stranded.Output.ToString()));
    }

    [Fact]
    public void AMultiLineTextShowsNoList()
    {
        var run = PasteKeys(Suggestions(), "/", Paste("a\rb"));
        var editor = run.Pause();
        Assert.Null(editor.List);
        Assert.Equal("/h\ne", PasteKeys(Suggestions(), Paste("/h\re"), Enter).Read().Line);

        // Deleting the line break brings the list back.
        var joined = PasteKeys(Suggestions(), Paste("/h\re"), Backspace, Backspace).Pause();
        Assert.Equal("/h", joined.Text);
        Assert.NotNull(joined.List);
    }

    [Fact]
    public void ALoneEscStillHidesTheList()
    {
        var editor = PasteKeys(Suggestions(), "/", Esc, Idle.Gap, "x").Pause();
        Assert.Null(PasteKeys(Suggestions(), "/", Esc).Pause().List);
        Assert.Equal("/x", editor.Text);
    }

    [Fact]
    public void AnEscWithKeysThatAreNotAMarkerIsHandledThenTheKeysAreTyped()
    {
        var source = new FixedSource((line, _) => line == "/p" ? new SuggestionList(0, 2, [new("/profile")], true) : null);
        var run = PasteKeys(source, "/p", Esc, "[x", Idle.Gap, "y");
        var editor = run.Pause();
        Assert.Equal(("/p[xy", 5), (editor.Text, editor.Cursor));
        // The Esc redrew the line without its list before [ was typed.
        Assert.Contains("\r> /p\u001b[K\u001b[J", run.Output.ToString());

        // A marker cut short by a pause, and one with a wrong last key, are typed too.
        Assert.Equal("[20z", PasteKeys(null, Esc, "[20", Idle.Gap, "z").Pause().Text);
        Assert.Equal("[201~a", PasteKeys(null, Esc, "[201~a", Enter).Read().Line);
        // An Esc right before a real marker is handled, and the paste still starts.
        Assert.Equal("a\nb", PasteKeys(null, Esc, Paste("a\rb"), Enter).Read().Line);
    }

    [Fact]
    public void WithoutAKeyAvailabilityCheckNoPasteIsRecognized()
    {
        var source = new FixedSource((line, _) => line == "/p" ? new SuggestionList(0, 2, [new("/profile")], true) : null);
        var run = Keys(source, "/p", Esc, "[200~a", Enter);
        Assert.Equal("/p[200~a", run.Read().Line);
    }

    [Fact]
    public void AnEscInsideAPasteThatIsNotTheEndMarkerIsDropped()
    {
        Assert.Equal("a[xb", PasteKeys(null, PasteStart, "a", Esc, "[xb", PasteEnd, Enter).Read().Line);
        Assert.Equal("a[200~b", PasteKeys(null, PasteStart, "a", Esc, "[200~b", PasteEnd, Enter).Read().Line);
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
        var run = PasteKeys(null, "x", PasteStart, "abc", CtrlC);
        var editor = run.Pause();
        Assert.Equal((string.Empty, 0), (editor.Text, editor.Cursor));

        // Still reading, and no longer in a paste: Enter submits.
        Assert.Equal("z", PasteKeys(null, PasteStart, "abc", CtrlC, "z", Enter).Read().Line);
        // On an empty line too it only ends the paste; a second Ctrl+C interrupts.
        Assert.Equal(LineEditorOutcome.Interrupted, PasteKeys(null, PasteStart, "abc", CtrlC, CtrlC).Read().Outcome);
    }

    [Fact]
    public void EachReadStartsOutsideAPaste()
    {
        // The key reader fails mid-paste; the next read takes Enter as a submit.
        var run = PasteKeys(null, PasteStart, "ab", "c", Enter);
        bool failed = false;
        run.OnKey = read =>
        {
            if (read == 9 && !failed)
            {
                failed = true;
                throw new IOException("hang-up");
            }
        };
        Assert.Throws<IOException>(() => run.Read());
        Assert.Equal("c", run.Read().Line);
    }

    /// <summary>
    /// A run with <paramref name="suggestions"/> listed for the typed <c>o</c>, at <paramref name="width"/> columns: its
    /// output and the rows of its last redraw without their styling.
    /// </summary>
    private static (string Output, string[] Rows) SuggestionRows(int width, params Suggestion[] suggestions)
    {
        var source = new FixedSource((line, _) => line.Length == 0 ? null : new SuggestionList(0, line.Length, suggestions, true));
        var run = Keys(source, "o");
        run.Width = width;
        run.Pause();
        string output = run.Output.ToString();
        return (output, Rows(output).Select(row => row.Replace("\u001b[7m", "").Replace("\u001b[2m", "")
            .Replace("\u001b[0m", "")).ToArray());
    }

    /// <summary>The lone surrogates, private-use, unassigned and Hangul filler characters of <paramref name="text"/>.</summary>
    private static IEnumerable<string> BlankCharacters(string text)
    {
        for (int i = 0; i < text.Length;)
        {
            int length = char.IsSurrogatePair(text, i) ? 2 : 1;
            if (CharUnicodeInfo.GetUnicodeCategory(text, i) is UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                    or UnicodeCategory.OtherNotAssigned
                || text[i] is '\u115F' or '\u1160' or '\u3164' or '\uFFA0')
                yield return text.Substring(i, length);
            i += length;
        }
    }

    [Theory]
    [InlineData("a\u3164b", "a_b")]
    [InlineData("a\u115Fb\u1160c\uFFA0d", "a_b_c_d")]
    [InlineData("a\uE000b", "a_b")]
    [InlineData("a\U000F0000b", "a__b")]
    [InlineData("a\u0378b", "a_b")]
    [InlineData("a\uFFFFb", "a_b")]
    [InlineData("\u0301x", "_x")]
    [InlineData("a\n\u0301", "a _")]
    [InlineData("a\r\n\u0301", "a _")]
    [InlineData("a\u2029\u0301", "a _")]
    [InlineData("\uE000\u0301", "__")]
    [InlineData("a\uFE0F\uFE0F", "a\uFE0F_")]
    [InlineData("a\u200D\uFE0F", "a__")]
    [InlineData("e\u0301", "e\u0301")]
    [InlineData("\u2764\uFE0F", "\u2764\uFE0F")]
    [InlineData("first\nline\u202E", "first line_")]
    [InlineData("\U0001F468\u200D\U0001F469", "\U0001F468_\U0001F469")]
    [InlineData("\u06001", "_1")]
    [InlineData("a\r\nb", "a b")]
    [InlineData("a\rb\fc\u0085d\u2028e", "a b c d e")]
    [InlineData("a\tb", "a b")]
    [InlineData("a\u001b[31mb", "a_[31mb")]
    [InlineData("a\u009Bb", "a_b")]
    [InlineData("a\u0007b\u007Fc", "a_b_c")]
    [InlineData("\u0646\u200C\u0647", "\u0646_\u0647")]
    [InlineData(Flag, "\U0001F3F4______")]
    [InlineData("1\u0600", "1_")]
    public void SuggestionRowsShowItemsAndDescriptionsByTheRowsPlaceholderRule(string text, string drawn)
    {
        // DW-243: as an item, and as a description, each field on its own.
        var (asItem, itemRows) = SuggestionRows(80, new Suggestion(text));
        Assert.Equal([drawn], itemRows);
        var (asDescription, descriptionRows) = SuggestionRows(80, new Suggestion("x", text));
        Assert.Equal(["x  " + drawn], descriptionRows);
        foreach (string blank in BlankCharacters(text))
        {
            Assert.DoesNotContain(blank, asItem, StringComparison.Ordinal);
            Assert.DoesNotContain(blank, asDescription, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SuggestionRowsShowALoneSurrogateAsAPlaceholder()
    {
        // A lone surrogate cannot be xUnit inline data.
        foreach (string text in new[] { "a\ud800b", "a\udc00b" })
        {
            var (asItem, itemRows) = SuggestionRows(80, new Suggestion(text));
            Assert.Equal(["a_b"], itemRows);
            Assert.DoesNotContain(text[1], asItem);
            var (asDescription, descriptionRows) = SuggestionRows(80, new Suggestion("x", text));
            Assert.Equal(["x  a_b"], descriptionRows);
            Assert.DoesNotContain(text[1], asDescription);
        }
    }

    [Fact]
    public void SuggestionRowsPadTheItemColumnOnTheDrawnText()
    {
        var (output, _) = SuggestionRows(80, new Suggestion("abcd", "d1"), new Suggestion("a\u3164b", "d2"));
        Assert.Contains("\r\n\u001b[7mabcd  d1\u001b[0m\u001b[K", output);
        Assert.Contains("\r\na_b\u001b[2m   d2\u001b[0m\u001b[K", output);

        // Baseless marks take a column each as placeholders, so they widen the item column.
        var (marks, _) = SuggestionRows(80, new Suggestion("a", "d1"), new Suggestion("\u0301\u0302\u0303", "d2"));
        Assert.Contains("\r\n\u001b[7ma    d1\u001b[0m\u001b[K", marks);
        Assert.Contains("\r\n___\u001b[2m  d2\u001b[0m\u001b[K", marks);
    }

    /// <summary>A subdivision flag: an emoji tag sequence of six tag characters.</summary>
    private const string Flag = "\U0001F3F4\U000E0067\U000E0062\U000E0073\U000E0063\U000E0074\U000E007F";

    [Fact]
    public void SuggestionRowsPadTheItemColumnOnKeptFormatCharactersAsPlaceholders()
    {
        // The joiner the rule keeps draws as a _, so the emoji item takes 5 columns.
        var (emoji, _) = SuggestionRows(80, new Suggestion("\U0001F468\u200D\U0001F469", "d1"), new Suggestion("abc", "d2"));
        Assert.Contains("\r\n\u001b[7m\U0001F468_\U0001F469  d1\u001b[0m\u001b[K", emoji);
        Assert.Contains("\r\nabc\u001b[2m    d2\u001b[0m\u001b[K", emoji);

        // The six tag characters draw as one _ each, so the flag item takes 8 columns.
        var (flag, _) = SuggestionRows(80, new Suggestion("a", "d1"), new Suggestion(Flag, "d2"));
        Assert.Contains("\r\n\u001b[7ma" + new string(' ', 7) + "  d1\u001b[0m\u001b[K", flag);
        Assert.Contains("\r\n\U0001F3F4______\u001b[2m  d2\u001b[0m\u001b[K", flag);
    }

    [Fact]
    public void ASuggestionRowIsCutOnTheDrawnText()
    {
        // At 10 columns the prompt is cut too, so the row is read from the whole output.
        var source = new FixedSource((line, _) => line.Length == 0 ? null : new SuggestionList(0, line.Length,
            [new("x", string.Concat(Enumerable.Repeat("\U000F0000", 10)))], true));
        var run = Keys(source, "o");
        run.Width = 10;
        run.Pause();
        string output = run.Output.ToString();
        Assert.Contains("\r\n\u001b[7mx  _____\u2026\u001b[0m\u001b[K", output);
        Assert.DoesNotContain("\U000F0000", output, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptingASuggestionWithABlankCharacterInsertsTheRawItem()
    {
        var source = new FixedSource((line, _) => line == "o"
            ? new SuggestionList(0, line.Length, [new("a\u3164b\u0301", "d")], true)
            : null);
        var run = Keys(source, "o", Tab, Enter);
        Assert.Equal("a\u3164b\u0301 ", run.Read().Line);
        Assert.Contains("\u001b[7ma_b\u0301  d\u001b[0m", run.Output.ToString());
    }

    [Fact]
    public void ShiftTabRotatesThePromptAndKeepsTheTextAndCursor()
    {
        var (rotate, prompts) = Rotation();
        var run = HookKeys(null, rotate, null, false, "fix the", Left, Left, Left, Left, ShiftTab);
        var editor = run.Pause("ask> ");
        Assert.Equal(["plan> "], prompts);
        Assert.Equal(("fix the", 3), (editor.Text, editor.Cursor));
        // The row is redrawn with the new prompt, the cursor after "fix" (6 prompt columns + 3).
        Assert.EndsWith("\rplan> fix the\u001b[K\u001b[J\r\u001b[9C", run.Output.ToString());
    }

    [Fact]
    public void ShiftTabRotatesThroughTheFullCycle()
    {
        var (rotate, prompts) = Rotation();
        var run = HookKeys(null, rotate, null, false, ShiftTab, ShiftTab, ShiftTab, "x", Enter);
        Assert.Equal("x", run.Read("ask> ").Line);
        Assert.Equal(["plan> ", "edit> ", "ask> "], prompts);
        Assert.Contains("\redit> \u001b[K", run.Output.ToString());
        Assert.EndsWith("\rask> x\u001b[K\u001b[J\r\u001b[6C\r\n", run.Output.ToString());
    }

    [Fact]
    public void ShiftTabWithTheListOpenKeepsTheListAndTabThenAccepts()
    {
        var (rotate, prompts) = Rotation();
        var run = HookKeys(Suggestions(), rotate, null, false, "/di", ShiftTab);
        var editor = run.Pause("ask> ");
        Assert.Equal(["plan> "], prompts);
        Assert.Equal("/di", editor.Text);
        Assert.Equal(["/diff"], editor.List!.Items.Select(i => i.Item));
        Assert.Contains("\rplan> /di\u001b[K\r\n\u001b[7m/diff", run.Output.ToString());

        Assert.Equal("/diff ", HookKeys(Suggestions(), rotate, null, false, "/di", ShiftTab, Tab, Enter).Read("ask> ").Line);
        // Tab alone accepts and rotates nothing.
        Assert.Equal("/diff ", HookKeys(Suggestions(), rotate, null, false, "/di", Tab, Enter).Read("ask> ").Line);
        Assert.Equal(2, prompts.Count);
    }

    [Fact]
    public void TheBackTabSequenceRotatesWhenCompleteAndIsTypedOtherwise()
    {
        var (rotate, prompts) = Rotation();
        var complete = HookKeys(null, rotate, null, true, "a", BackTab, "b");
        Assert.Equal("ab", complete.Pause("ask> ").Text);
        Assert.Equal(["plan> "], prompts);

        // Esc then [x with keys available: the Esc is handled as today and [x is typed.
        var incomplete = HookKeys(null, rotate, null, true, "a", Esc, "[x");
        Assert.Equal("a[x", incomplete.Pause("ask> ").Text);
        Assert.Equal(["plan> "], prompts);

        // Without the key-availability check the sequence is not read ahead.
        Assert.Equal("a[Zb", HookKeys(null, rotate, null, false, "a", BackTab, "b").Pause("ask> ").Text);
        Assert.Equal(["plan> "], prompts);
    }

    [Fact]
    public void ARotateHookReturningNullRedrawsNothing()
    {
        int calls = 0;
        var run = HookKeys(null, () => { calls++; return null; }, null, true, "ab", ShiftTab, BackTab);
        var editor = run.Pause("ask> ");
        Assert.Equal(2, calls);
        Assert.Equal(("ab", 2), (editor.Text, editor.Cursor));
        // Nothing was written after the "b" was drawn.
        Assert.EndsWith("\rask> ab\u001b[K\u001b[J\r\u001b[7C", run.Output.ToString());
        Assert.Equal(1, run.Output.ToString().Split("\rask> ab\u001b[K").Length - 1);
    }

    [Fact]
    public void WithoutARotateHookShiftTabDoesNothing()
    {
        var run = Keys(null, "ab", ShiftTab, Left, ShiftTab, "c", Enter);
        Assert.Equal("acb", run.Read().Line);
        Assert.DoesNotContain("plan", run.Output.ToString());
        // The back-tab sequence is still recognised, and swallowed, so it is not typed.
        Assert.Equal("ab", PasteKeys(null, "a", BackTab, "b", Enter).Read().Line);
    }

    [Fact]
    public void CtrlGSubmitsTheTextTheEditorHookReturns()
    {
        string? given = null;
        var run = HookKeys(null, null, text => { given = text; return "full prompt"; }, false, "draft", Left, CtrlG);
        var (outcome, line) = run.Read("ask> ");
        Assert.Equal((LineEditorOutcome.Submitted, "full prompt"), (outcome, line));
        Assert.Equal("draft", given);
        // The row was cleared before the hook ran, then the submitted text was shown and the line ended.
        Assert.Contains("\r\u001b[J", run.Output.ToString());
        Assert.EndsWith("\rask> full prompt\u001b[K\u001b[J\r\u001b[16C\r\n", run.Output.ToString());
    }

    [Fact]
    public void CtrlGWithNothingSavedRedrawsTheTypedText()
    {
        int calls = 0;
        var run = HookKeys(Suggestions(), null, _ => { calls++; return null; }, false, "/pro", CtrlG);
        var editor = run.Pause("ask> ");
        Assert.Equal(1, calls);
        Assert.Equal(("/pro", 4), (editor.Text, editor.Cursor));
        Assert.Equal(["/profile"], editor.List!.Items.Select(i => i.Item));
        Assert.EndsWith("\r\u001b[J\rask> /pro\u001b[K\r\n\u001b[7m/profile  Switch model profile for the next turn\u001b[0m\u001b[K\u001b[J\u001b[1A\r\u001b[9C",
            run.Output.ToString());

        Assert.Equal("/pro!", HookKeys(null, null, _ => null, false, "/pro", CtrlG, "!", Enter).Read("ask> ").Line);
    }

    [Fact]
    public void WithoutAnEditorHookCtrlGDoesNothing()
    {
        var run = Keys(null, "ab", CtrlG, "c", Enter);
        Assert.Equal("abc", run.Read().Line);
        Assert.DoesNotContain('\a', run.Output.ToString());
    }
}
