using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

// Exercise the real editor argument parsing and file exchange, using Git Bash in place of
// /bin/sh on Windows. The separate failure tests deliberately run with the production default.
internal sealed class EditorShell : IDisposable
{
    private readonly string? _original = ExternalEditor.ShellPathOverride.Value;

    public EditorShell()
    {
        if (OperatingSystem.IsWindows())
        {
            ExternalEditor.ShellPathOverride.Value = ExecutablePaths.Require(ExecutablePaths.Bash);
        }
    }

    public void Dispose() => ExternalEditor.ShellPathOverride.Value = _original;

    public static string Script(string root, string name, string body) =>
        ShellQuote.Quote(TestScripts.WriteExecutable(Path.Combine(root, name), "#!/bin/sh\n" + body + "\n"));

    // Failing script on Unix, no /bin/sh to launch it on native Windows.
    public static string Failure(string editor) => OperatingSystem.IsWindows()
        ? $"cannot start editor '{editor}':"
        : $"editor '{editor}' exited with code 7";
}

/// <summary>
/// The REPL's Ctrl+G, through <see cref="ProgramHarness"/>'s virtual terminal reading with the line editor: the text
/// typed so far is put in the file, and the text saved in the editor is the submitted line; a failing editor, a blank
/// file or a Ctrl+C sends nothing. The editor is <c>$EDITOR</c>, else <c>$VISUAL</c>, or the other way round with
/// <c>editor.variable: "VISUAL"</c>, also once <c>/config</c> sets it. <c>VISUAL</c> and <c>EDITOR</c> point at
/// temporary scripts that record the path they were given and its content, so each test can check the temporary file is
/// gone afterwards. The Ctrl+C test drives a <see cref="Repl"/> directly, to hold its terminal.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplEditCommandTests : IDisposable
{
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo CtrlG = new('\a', ConsoleKey.G, false, false, true);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-edit-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");
    private readonly ScriptedChatClient _client = new();

    private string Project => Path.Combine(_root, "project");
    private string StateHome => Path.Combine(_root, "state");
    // Each editor script appends the path it was given here (after checking mode 0600 on Unix).
    private string Opened => Path.Combine(_root, "opened.txt");
    // Each editor script copies the file's content as it found it here.
    private string Found => Path.Combine(_root, "found.txt");

    public ReplEditCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        WriteSettings(editorVariable: null);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("VISUAL", null);
        Environment.SetEnvironmentVariable("EDITOR", null);
        _client.OnGetStreamingResponse = (_, _) => TextStream("ok");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("VISUAL", _originalVisual);
        Environment.SetEnvironmentVariable("EDITOR", _originalEditor);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>The project settings: the mock profile, and <c>editor.variable</c> when it is given.</summary>
    private void WriteSettings(string? editorVariable)
    {
        string editor = editorVariable is null ? "" : $$""", "editor": { "variable": "{{editorVariable}}" }""";
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), $$"""
        {
            "defaultProfile": "t",
            "providers": {
                "t": {"endpoint": "https://t.example.com", "apiKey": "k"}
            },
            "profiles": [
                {"name": "t", "type": "main", "provider": "t", "model": "tm"}
            ]{{editor}}
        }
        """);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextStream(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    /// <summary>Keys for the line editor: a string is typed character by character; the keys end with <c>/exit</c>.</summary>
    private static Func<ConsoleKeyInfo> Keys(params object[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys.Append("/exit").Append(Enter).SelectMany(k => k switch
        {
            string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
            ConsoleKeyInfo key => [key],
            _ => throw new ArgumentException("key")
        }));
        return () => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("stdin closed");
    }

    private async Task<ProgramHarness.Result> RunAsync(params object[] keys) =>
        await ProgramHarness.RunAsync([], clientFactory: _ => _client, stateHome: StateHome, readKey: Keys(keys));

    /// <summary>An editor script that records its file and its content, then runs <paramref name="body"/> with the file as <c>$1</c>.</summary>
    private string Editor(string name, string body)
    {
        string checkMode = OperatingSystem.IsWindows() ? "" :
            "mode=$(stat -c %a \"$1\" 2>/dev/null || stat -f %Lp \"$1\")\n" +
            "[ \"$mode\" = 600 ] || exit 66\n";
        return EditorShell.Script(_root, name, "[ -f \"$1\" ] || exit 65\n" + checkMode +
            $"printf '%s\\n' \"$1\" >> {ShellQuote.Quote(Opened)}\n" +
            $"cat \"$1\" >> {ShellQuote.Quote(Found)}\n" + body);
    }

    /// <summary>The scripts check mode 0600 on Unix; every file must be gone even after failure.</summary>
    private string[] OpenedFiles()
    {
        string[] files = File.ReadAllLines(Opened);
        foreach (string file in files)
        {
            Assert.False(File.Exists(file), $"{file} was not deleted");
            Assert.Equal(Path.GetTempPath(), Path.GetDirectoryName(file) + Path.DirectorySeparatorChar);
            Assert.Matches("^codeninja-prompt-[0-9a-f-]{36}\\.md$", Path.GetFileName(file));
        }
        return files;
    }

    /// <summary>What the editor scripts found in their files, concatenated.</summary>
    private string FoundText() => File.Exists(Found) ? File.ReadAllText(Found) : string.Empty;

    private string UserMessage(int request) => _client.RequestsReceived[request].Last(m => m.Role == ChatRole.User).Text;

    [Fact]
    public async Task TheSavedTextIsSentAsOnePromptAndTheFileHeldTheTypedText()
    {
        using var shell = new EditorShell();
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '\\n  line one\\nline two\\n\\n' > \"$1\""));

        var result = await RunAsync("draft", CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Single(_client.RequestsReceived);
        Assert.EndsWith("line one\nline two", UserMessage(0));
        Assert.DoesNotContain("  line one", UserMessage(0));
        Assert.Equal("draft", FoundText());
        Assert.Single(OpenedFiles());
        Assert.Contains("ask> line one\r\n     line two\r\n", result.Stdout);
    }

    /// <summary>
    /// <c>EDITOR</c> and <c>VISUAL</c> each hold an editor that saves its own name, a blank value or nothing; the one
    /// Ctrl+G opens is the variable <c>editor.variable</c> names (<c>EDITOR</c> when unset), else the other.
    /// </summary>
    [Theory]
    [InlineData("set", "set", null, "from EDITOR")]
    [InlineData("set", "set", "VISUAL", "from VISUAL")]
    [InlineData("set", "set", "EDITOR", "from EDITOR")]
    [InlineData(null, "set", null, "from VISUAL")]
    [InlineData(" \t", "set", null, "from VISUAL")]
    [InlineData("set", null, "VISUAL", "from EDITOR")]
    [InlineData("set", " ", "VISUAL", "from EDITOR")]
    public async Task CtrlG_OpensTheVariableEditorVariableNames_ElseTheOther(string? editor, string? visual, string? setting,
        string expected)
    {
        using var shell = new EditorShell();
        SetEditors(editor, visual);
        WriteSettings(setting);

        var result = await RunAsync(CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.EndsWith(expected, UserMessage(0));
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public async Task CtrlG_WithNeitherVariableSet_NamesEDITORFirst_AndSendsNothing()
    {
        var result = await RunAsync("draft", CtrlG, CtrlC);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Empty(_client.RequestsReceived);
        Assert.Contains("Ctrl+G needs an editor: set $EDITOR or $VISUAL (for example, export EDITOR=nano)", result.Stdout);
        Assert.False(File.Exists(Opened));
    }

    [Fact]
    public async Task ConfigEditorVariable_AppliesToTheNextCtrlGOfTheSession()
    {
        using var shell = new EditorShell();
        SetEditors("set", "set");

        var result = await RunAsync(CtrlG, "/config editor.variable VISUAL", Enter, CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(2, _client.RequestsReceived.Count);
        Assert.EndsWith("from EDITOR", UserMessage(0));
        Assert.EndsWith("from VISUAL", UserMessage(1));
        Assert.Contains("Applied now.", result.Stdout);
        Assert.Equal(2, OpenedFiles().Length);
    }

    /// <summary>
    /// Points <c>EDITOR</c> and <c>VISUAL</c> at editors that save <c>from EDITOR</c> or <c>from VISUAL</c> for
    /// <c>set</c>, and at the given text (blank, or null to unset) otherwise.
    /// </summary>
    private void SetEditors(string? editor, string? visual)
    {
        foreach (var (name, value) in new[] { ("EDITOR", editor), ("VISUAL", visual) })
        {
            Environment.SetEnvironmentVariable(name,
                value == "set" ? Editor($"{name.ToLowerInvariant()}.sh", $"printf 'from {name}' > \"$1\"") : value);
        }
    }

    /// <summary>
    /// A failing editor, a saved file of only white space, and an untouched file with nothing typed: nothing is sent,
    /// the row is cleared and redrawn with the typed text, and the 0600 temporary file is gone.
    /// </summary>
    [Theory]
    [InlineData("draft", "printf 'not sent' > \"$1\"; exit 3", true)]
    [InlineData("draft", "printf '  \\n\\t\\n' > \"$1\"", false)]
    [InlineData("", "true", false)]
    public async Task AFailingEditorOrABlankFileSendsNothing_RestoresTheTypedText_AndDeletesTheFile(string typed, string body,
        bool fails)
    {
        using var shell = new EditorShell();
        string editor = Editor("visual.sh", body);
        Environment.SetEnvironmentVariable("VISUAL", editor);

        // Ctrl+C clears the restored text before /exit.
        var result = await (typed.Length > 0 ? RunAsync(typed, CtrlG, CtrlC) : RunAsync(CtrlG));

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Empty(_client.RequestsReceived);
        Assert.Single(OpenedFiles());
        Assert.Equal(typed, FoundText());
        Assert.Contains($"\rask> {typed}\u001b[K", result.Stdout[result.Stdout.IndexOf("\r\u001b[J", StringComparison.Ordinal)..]);
        if (fails) Assert.Contains(editor, result.Stderr);
        else Assert.DoesNotContain(editor, result.Stderr);
    }

    [Fact]
    public async Task CtrlG_DefaultShellFailure_ReportsTheErrorAndRestoresTheDraft()
    {
        string editor = Editor("fail.sh", "exit 7");
        Environment.SetEnvironmentVariable("EDITOR", editor);

        var result = await RunAsync("draft", CtrlG, CtrlC);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(_client.RequestsReceived);
        Assert.Contains(EditorShell.Failure(editor), result.Stderr);
        Assert.Contains("\rask> draft\u001b[K", result.Stdout[result.Stdout.IndexOf("\r\u001b[J", StringComparison.Ordinal)..]);
        if (OperatingSystem.IsWindows()) Assert.False(File.Exists(Opened));
        else Assert.Single(OpenedFiles());
    }

    [Fact]
    public async Task CtrlCWhileTheEditorRunsSendsNothingAndDoesNotExit()
    {
        using var shell = new EditorShell();
        string started = Path.Combine(_root, "started");
        string release = Path.Combine(_root, "release");
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh",
            $"printf 'not sent' > \"$1\"; : > {ShellQuote.Quote(started)}; while [ ! -f {ShellQuote.Quote(release)} ]; do sleep 0.05; done; exit 130"));
        var settings = new Settings(DefaultProfile: "t", Profiles: [
            new("t", Model: "tm", Endpoint: "https://t.example.com", ApiKey: "k")
        ]);
        var exits = new List<int>();
        var stderr = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader(""), new StringWriter(), stderr, onExit: exits.Add, width: 80,
            readKey: Keys(CtrlG));
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("t"), terminal, new ReplOptions { ClientFactory = _ => _client,
            SessionFolder = Path.Combine(_root, "sessions"), ProfileName = "t",
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });

        var run = Task.Run(() => repl.RunAsync());
        int exitCode;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(started), TimeSpan.FromSeconds(20)), "the editor never started");
            terminal.HandleCancelKey();
        }
        finally
        {
            File.WriteAllText(release, string.Empty);
            exitCode = await run.WaitAsync(TimeSpan.FromSeconds(20));
        }

        Assert.Equal(0, exitCode);
        Assert.Empty(exits);
        Assert.Empty(_client.RequestsReceived);
        Assert.Single(OpenedFiles());
        // A Ctrl+C is Canceled even when the editor then exits non-zero: no exit-code line.
        Assert.DoesNotContain("exited with code", stderr.ToString());
    }
}
