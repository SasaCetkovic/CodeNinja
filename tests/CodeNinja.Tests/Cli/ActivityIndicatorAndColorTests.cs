using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ActivityIndicatorAndColorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-indicator-color-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ActivityIndicatorAndColorTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ActivityIndicator_LoadsTwelveGrayDashesOnePerSecond_AndCyclesFiveTimesPerMinute()
    {
        var clock = new ManualTimeProvider();
        var stdout = new StringWriter();
        using var terminal = new ConsoleTerminal(
            new StringReader(string.Empty),
            stdout,
            new StringWriter(),
            width: 80,
            useColor: true,
            showActivityIndicator: true,
            timeProvider: clock);

        using (terminal.BeginActivity())
        {
            Assert.Equal(string.Empty, stdout.ToString());

            // Seconds 1..12 load 1..12 gray dashes one by one.
            var fullFrames = 0;
            for (var second = 1; second <= 60; second++)
            {
                var before = stdout.ToString().Length;
                clock.Advance(TimeSpan.FromSeconds(1));
                var written = stdout.ToString()[before..];
                var expectedCount = ((second - 1) % 12) + 1;
                var expected = $"\r\u001b[90m{new string('-', expectedCount)}\u001b[0m\u001b[K";
                Assert.Equal(expected, written);
                if (expectedCount == 12)
                {
                    fullFrames++;
                }
            }

            Assert.Equal(5, fullFrames);
        }

        // Disposing clears the indicator line and stops further ticks.
        Assert.EndsWith(ActivityIndicator.ClearSequence, stdout.ToString());
        var afterDispose = stdout.ToString().Length;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(afterDispose, stdout.ToString().Length);
    }

    [Fact]
    public void ActivityIndicator_UsesPlainDashesWhenColorIsDisabled()
    {
        var clock = new ManualTimeProvider();
        var stdout = new StringWriter();
        using var terminal = new ConsoleTerminal(
            new StringReader(string.Empty),
            stdout,
            new StringWriter(),
            width: 80,
            useColor: false,
            showActivityIndicator: true,
            timeProvider: clock);

        using (terminal.BeginActivity())
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal("\r-\u001b[K\r--\u001b[K" + ActivityIndicator.ClearSequence, stdout.ToString());
    }

    [Fact]
    public void ActivityIndicator_ClearsBeforeOutput_ResetsQuietCountdown_AndSkipsMidLine()
    {
        var clock = new ManualTimeProvider();
        var stdout = new StringWriter();
        using var terminal = new ConsoleTerminal(
            new StringReader(string.Empty),
            stdout,
            new StringWriter(),
            width: 80,
            useColor: true,
            showActivityIndicator: true,
            timeProvider: clock);

        using (terminal.BeginActivity())
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            var beforeWrite = stdout.ToString().Length;
            terminal.Write("partial");

            // Visible dashes were erased immediately before writing.
            Assert.Equal(ActivityIndicator.ClearSequence + "partial", stdout.ToString()[beforeWrite..]);

            // While mid-line, no dashes are drawn.
            var midLineLen = stdout.ToString().Length;
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(midLineLen, stdout.ToString().Length);

            // Ending the line resets the quiet timer; 0.5s later nothing yet, at 1s it restarts at 1 dash.
            terminal.WriteLine(" done");
            var afterLineLen = stdout.ToString().Length;
            clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(afterLineLen, stdout.ToString().Length);

            clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal("\r\u001b[90m-\u001b[0m\u001b[K", stdout.ToString()[afterLineLen..]);
        }
    }

    [Fact]
    public void ActivityIndicator_ClearsStdoutBeforeStderrWrite_AndRespectsPauseAndNarrowWidth()
    {
        var clock = new ManualTimeProvider();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var terminal = new ConsoleTerminal(
            new StringReader(string.Empty),
            stdout,
            stderr,
            width: 6,
            useColor: false,
            showActivityIndicator: true,
            timeProvider: clock);

        using (terminal.BeginActivity())
        {
            // Width 6 -> capped at 5 dashes so it never wraps, then wraps back to 1.
            for (var i = 1; i <= 6; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            Assert.EndsWith("\r-----\u001b[K\r-\u001b[K", stdout.ToString());

            // Writing to stderr clears the stdout indicator first so streams never collide on one row.
            var beforeErr = stdout.ToString().Length;
            terminal.WriteError("Agent 1: done");
            Assert.Equal(ActivityIndicator.ClearSequence, stdout.ToString()[beforeErr..]);
            Assert.Contains("Agent 1: done", stderr.ToString());

            // PauseActivity suspends ticks until disposed.
            clock.Advance(TimeSpan.FromSeconds(1));
            var beforePause = stdout.ToString().Length;
            using (terminal.PauseActivity())
            {
                Assert.Equal(ActivityIndicator.ClearSequence, stdout.ToString()[beforePause..]);
                var pausedLen = stdout.ToString().Length;
                clock.Advance(TimeSpan.FromSeconds(4));
                Assert.Equal(pausedLen, stdout.ToString().Length);
            }

            var afterResume = stdout.ToString().Length;
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("\r-\u001b[K", stdout.ToString()[afterResume..]);
        }
    }

    [Fact]
    public void OneShotTerminal_DrawsIndicatorOnStderr_ClearsBeforeFinalAnswer_AndSkipsJsonLines()
    {
        var clock = new ManualTimeProvider();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using (var terminal = new OneShotTerminal(
                   stdout,
                   stderr,
                   width: 80,
                   useColor: true,
                   showActivityIndicator: true,
                   timeProvider: clock))
        {
            using (terminal.BeginActivity())
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                Assert.Equal(string.Empty, stdout.ToString());
                Assert.Equal("\r\u001b[90m-\u001b[0m\u001b[K\r\u001b[90m--\u001b[0m\u001b[K", stderr.ToString());

                terminal.DeliverFinalAnswer("Final answer.");
                Assert.Equal("Final answer." + Environment.NewLine, stdout.ToString());
                Assert.EndsWith(ActivityIndicator.ClearSequence, stderr.ToString());
            }
        }

        // JSONL mode never enables the indicator.
        var jsonOut = new StringWriter();
        var jsonErr = new StringWriter();
        var jsonLines = new JsonLinesOutput(jsonOut);
        using (var terminal = new OneShotTerminal(
                   jsonOut,
                   jsonErr,
                   jsonLines: jsonLines,
                   showActivityIndicator: true,
                   timeProvider: clock))
        {
            using (terminal.BeginActivity())
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                Assert.Equal(string.Empty, jsonErr.ToString());
            }
        }
    }

    [Theory]
    [InlineData(false, "xterm-256color", null, true)]
    [InlineData(false, "xterm-256color", "", true)]
    [InlineData(false, null, null, true)]
    [InlineData(true, "xterm-256color", null, false)]
    [InlineData(false, "dumb", null, false)]
    [InlineData(false, "xterm-256color", "1", false)]
    public void TerminalStyle_Evaluate_RespectsRedirectionTermAndNoColor(
        bool redirected,
        string? term,
        string? noColor,
        bool expected)
    {
        Assert.Equal(expected, TerminalStyle.Evaluate(redirected, term, noColor));
    }

    [Fact]
    public void ToolActivityRenderer_ColorsToolNamesOrange_OutcomesRedOrYellow_DiffsAndStatusLines()
    {
        var terminal = new ColorRecordingTerminal { UseColor = true, UseErrorColor = true, Rewritable = true };
        var renderer = new ToolActivityRenderer(terminal, Project);

        // Orange tool name with default argument.
        var readCall = MakeCall("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "src", "a.cs") });
        renderer.Started(new ToolCallStarted(readCall.Context, readCall.Function, readCall.Arguments));
        Assert.Equal("\u001b[38;5;208mRead\u001b[0m src/a.cs\n", Assert.Single(terminal.Activity));

        // Untrusted control sequence in tool name is sanitized BEFORE coloring (no ANSI injection).
        terminal.Activity.Clear();
        var evilCall = MakeCall("mcp\u001b[31m__x", new Dictionary<string, object?> { ["arg"] = "v" });
        renderer.Started(new ToolCallStarted(evilCall.Context, evilCall.Function, evilCall.Arguments));
        Assert.Equal("\u001b[38;5;208mmcp_[31m__x\u001b[0m v\n", Assert.Single(terminal.Activity));

        // Narrow terminal truncating inside tool name still colors cleanly.
        terminal.Activity.Clear();
        terminal.TerminalWidth = 3;
        renderer.Started(new ToolCallStarted(readCall.Context, readCall.Function, readCall.Arguments));
        Assert.Equal("\u001b[38;5;208mRe…\u001b[0m\n", Assert.Single(terminal.Activity));
        terminal.TerminalWidth = 80;

        // Failed outcome -> red; blocked outcome -> yellow.
        terminal.Activity.Clear();
        renderer.Completed(new ToolCallCompleted(
            readCall.Context, readCall.Function, readCall.Arguments,
            Started: false, ToolCallOutcome.Failed, null, "error: missing", null));
        Assert.Equal("\u001b[38;5;208mRead\u001b[0m src/a.cs\n  \u001b[31merror: missing\u001b[0m\n", Assert.Single(terminal.Activity));

        terminal.Activity.Clear();
        renderer.Completed(new ToolCallCompleted(
            readCall.Context, readCall.Function, readCall.Arguments,
            Started: false, ToolCallOutcome.BlockedByGate, "ask mode is read-only", "blocked", null));
        Assert.Equal(
            "\u001b[38;5;208mRead\u001b[0m src/a.cs\n  \u001b[33mblocked by mode gate: ask mode is read-only\u001b[0m\n",
            Assert.Single(terminal.Activity));

        // Diff lines -> cyan @@, red -, green +, default context, gray truncation note.
        terminal.Activity.Clear();
        var editCall = MakeCall("Edit", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Started(new ToolCallStarted(editCall.Context, editCall.Function, editCall.Arguments));
        renderer.Completed(new ToolCallCompleted(
            editCall.Context, editCall.Function, editCall.Arguments,
            Started: true, ToolCallOutcome.Succeeded, null, "ok",
            new ToolFileChange("a", "one\ntwo\n", "one\nTWO\n")));
        Assert.Equal(
            "  \u001b[36m@@ -1,2 +1,2 @@\u001b[0m\n   one\n  \u001b[31m-two\u001b[0m\n  \u001b[32m+TWO\u001b[0m\n",
            terminal.Activity[1]);

        // Status lines -> gray, warning yellow, error red.
        renderer.WriteStatus("Agent 1: started: inspect");
        renderer.WriteStatus("warning: skill truncated");
        renderer.WriteStatus("error: something failed");
        Assert.Contains("err:\u001b[90mAgent 1: started: inspect\u001b[0m", terminal.Writes);
        Assert.Contains("err:\u001b[33mwarning: skill truncated\u001b[0m", terminal.Writes);
        Assert.Contains("err:\u001b[31merror: something failed\u001b[0m", terminal.Writes);
    }

    [Fact]
    public void ConsoleTerminal_ColorsPromptsWithoutBreakingLineEditorCursorColumn_AndColorsStderrSemantics()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var keys = new Queue<ConsoleKeyInfo>([
            new('h', ConsoleKey.H, false, false, false),
            new('i', ConsoleKey.I, false, false, false),
            new('\r', ConsoleKey.Enter, false, false, false),
            new('\r', ConsoleKey.Enter, false, false, false)
        ]);

        using var terminal = new ConsoleTerminal(
            new StringReader(string.Empty),
            stdout,
            stderr,
            width: 80,
            readKey: () => keys.Dequeue(),
            keyAvailable: () => keys.Count > 0,
            useColor: true);

        terminal.WritePrompt("edit> ");
        Assert.Equal("hi", terminal.ReadLine());

        var output = stdout.ToString();
        // Prompt is styled green; cursor after typing 'h' sits at column 7 (6 visible prompt columns + 1 char),
        // proving ANSI codes did not inflate prompt width measurement.
        Assert.StartsWith("\u001b[32medit> \u001b[0m", output);
        Assert.Contains("\r\u001b[32medit> \u001b[0mh\u001b[K\u001b[J\r\u001b[7C", output);
        // Submitting re-renders the command in a full-width shaded bar (clearing below before setting the background).
        Assert.Contains("\r\u001b[J\u001b[48;5;237;1;32medit> \u001b[1;97mhi\u001b[K\u001b[0m\r\n", output);

        // Submitting a blank line does not paint a shaded bar.
        var beforeBlank = stdout.ToString().Length;
        terminal.WritePrompt("edit> ");
        Assert.Equal(string.Empty, terminal.ReadLine());
        Assert.DoesNotContain("\u001b[48;5;237;", stdout.ToString()[beforeBlank..], StringComparison.Ordinal);

        // Retries and stderr semantic colors.
        terminal.WriteRetry("rate limit");
        terminal.WriteError("Error: boom");
        terminal.WriteError("Turn canceled.");
        terminal.WriteError("warning: the context is 85% full (context.warnPercent is 80); type /handoff to continue in a fresh session");
        terminal.WriteError("context 42% · 54k / 128k");

        Assert.Contains("\u001b[33m↻ retrying: rate limit\u001b[0m", stdout.ToString());
        var err = stderr.ToString();
        Assert.Contains("\u001b[31mError: boom\u001b[0m", err);
        Assert.Contains("\u001b[33mTurn canceled.\u001b[0m", err);
        Assert.Contains("\u001b[33mwarning: the context is 85% full", err);
        Assert.Contains("\u001b[90mcontext 42% · 54k / 128k\u001b[0m", err);
    }

    [Fact]
    public async Task Repl_ColoredInteractiveRun_ColorsToolNamesAndPrompts_WithoutPollutingTranscript()
    {
        var target = Path.Combine(Project, "a.txt");
        File.WriteAllText(target, "before\n");

        var handler = new ScriptedHandler(
            [ToolCallChunk("c1", "Edit", new { file_path = target, old_string = "before", new_string = "after" })],
            [ContentChunk("All set.")]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: [new("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")],
            Tools: new ToolSettings(MaxIterations: 10),
            Jev: new JevSettings(ApiKey: ""));

        using var terminal = new ConsoleTerminal(
            new StringReader("update a.txt\n/exit\n"),
            stdout,
            stderr,
            width: 120,
            useColor: true);

        await using (var repl = await TestRepl.CreateAsync(
            Project,
            settings,
            settings.ProfileNamed("p"),
            terminal,
            new ReplOptions
            {
                ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p),
                SessionFolder = Sessions,
                ProfileName = "p",
                InitialMode = AgentMode.Edit,
                UserHomeOverride = Path.Combine(_root, "home"),
                XdgConfigHomeOverride = Path.Combine(_root, "config")
            }))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var output = stdout.ToString();
        Assert.Contains("\u001b[32medit> \u001b[0m", output);
        Assert.Contains("\u001b[38;5;208mEdit\u001b[0m a.txt", output);
        Assert.Contains("\u001b[31m-before\u001b[0m", output);
        Assert.Contains("\u001b[32m+after\u001b[0m", output);
        Assert.Contains("\u001b[90mcontext ", stderr.ToString());

        // Blank submission does not emit a shaded command bar.
        Assert.DoesNotContain("\u001b[48;5;237;", TerminalStyle.StylePrompt("edit> "), StringComparison.Ordinal);

        // Nothing colored leaks into the session file or provider requests (neither raw ESC nor JSON-escaped).
        var sessionFile = SessionFiles.Single(Sessions);
        var sessionText = File.ReadAllText(sessionFile);
        Assert.DoesNotContain("\u001b[", sessionText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u001b", sessionText, StringComparison.Ordinal);
        Assert.All(handler.Bodies, body =>
        {
            Assert.DoesNotContain("\u001b[", body, StringComparison.Ordinal);
            Assert.DoesNotContain("\\u001b", body, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ActivityIndicator_ClearsAndSuspendsWhileComposingMidTurnInput()
    {
        var clock = new ManualTimeProvider();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var keyGate = new ManualResetEventSlim(false);
        var submitted = new TaskCompletionSource<MidTurnInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new Queue<ConsoleKeyInfo>([
            new('g', ConsoleKey.G, false, false, false),
            new('o', ConsoleKey.O, false, false, false),
            new('\r', ConsoleKey.Enter, false, false, false)
        ]);

        using var terminal = new ConsoleTerminal(
            new StringReader(string.Empty),
            stdout,
            stderr,
            width: 80,
            readKey: () => keys.Dequeue(),
            keyAvailable: () => keyGate.IsSet && keys.Count > 0,
            useColor: true,
            showActivityIndicator: true,
            timeProvider: clock);

        using (terminal.BeginActivity())
        await using (terminal.BeginMidTurnInput(input => submitted.TrySetResult(input)))
        {
            // While idle before composing, dashes appear.
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal("\r\u001b[90m-\u001b[0m\u001b[K\r\u001b[90m--\u001b[0m\u001b[K", stdout.ToString());

            // Release keys so mid-turn compose opens, clears dashes, styles `steer> ` orange, and submits.
            var beforeCompose = stdout.ToString().Length;
            keyGate.Set();
            var input = await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MidTurnInputKind.Steer, input.Kind);
            Assert.Equal("go", input.Text);

            var duringCompose = stdout.ToString()[beforeCompose..];
            Assert.StartsWith(ActivityIndicator.ClearSequence + "\u001b[38;5;208msteer> \u001b[0m", duringCompose);
        }
    }

    private static (FunctionInvocationContext Context, AIFunction Function, AIFunctionArguments Arguments) MakeCall(
        string name,
        IDictionary<string, object?> arguments)
    {
        var function = new ToolFunction(name, "d", """{"type":"object"}""", ToolAccess.Read, (_, _) => Task.FromResult("ok"));
        var args = new AIFunctionArguments(arguments);

        return (new FunctionInvocationContext { Function = function, Arguments = args }, function, args);
    }

    private static string ContentChunk(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options);

    private static string ToolCallChunk(string id, string name, object arguments) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, TestJson.Options);

    private sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            int index;
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }

            var chunks = index < responses.Length ? responses[index] : [ContentChunk("extra")];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class ColorRecordingTerminal : ITerminal
    {
        public int TerminalWidth = 80;
        public bool Rewritable;
        public bool UseColor { get; set; }
        public bool UseErrorColor { get; set; }
        public bool CanReplaceErrorLine => Rewritable;
        public List<string> Writes { get; } = [];
        public List<string> Activity { get; } = [];
        public bool ReasoningVisible { get; set; }
        public int Width => TerminalWidth;
        public string? ReadLine() => null;
        public void ReplaceErrorLine(string line) => Writes.Add("replace:" + line);

        public void WriteToolActivity(string lines)
        {
            Activity.Add(lines);
            Writes.Add("out:" + lines);
        }

        public void Write(string text) { }
        public void WriteLine(string? line = null) { }
        public void WriteReasoningDelta(string delta) { }
        public void CollapseReasoning(TimeSpan duration) { }
        public void WriteRetry(string reason) { }
        public void WriteError(string error) => Writes.Add("err:" + error);
        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts) => NoOpDisposable.Instance;
    }
}
