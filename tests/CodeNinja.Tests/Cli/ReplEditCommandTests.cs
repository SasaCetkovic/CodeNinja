using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's Ctrl+G, through <see cref="ProgramHarness"/>'s virtual terminal reading with the line editor: the text
/// typed so far is put in the file, and the text saved in <c>$VISUAL</c>, else <c>$EDITOR</c>, is the submitted line.
/// <c>VISUAL</c> and <c>EDITOR</c> point at temporary scripts that record the path they were given and its content, so
/// each test can check the temporary file is gone afterwards. The Ctrl+C test drives a <see cref="Repl"/> directly, to
/// hold its terminal.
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
    // Each editor script appends the path it was given here, and whether that file's mode was 600.
    private string Opened => Path.Combine(_root, "opened.txt");
    // Each editor script copies the file's content as it found it here.
    private string Found => Path.Combine(_root, "found.txt");

    public ReplEditCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "t",
            "profiles": {
                "t": { "modelId": "tm", "provider": { "endpoint": "https://t.example.com", "apiKey": "k" } }
            }
        }
        """);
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
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" +
            $"mode=$(stat -c %a \"$1\" 2>/dev/null || stat -f %Lp \"$1\")\n" +
            $"printf '%s %s\\n' \"$mode\" \"$1\" >> '{Opened}'\n" +
            $"cat \"$1\" >> '{Found}'\n" +
            body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    /// <summary>The files the editor scripts opened; each was created with mode 0600 and is gone now.</summary>
    private List<string> OpenedFiles()
    {
        var files = new List<string>();
        foreach (string line in File.ReadAllLines(Opened))
        {
            string[] parts = line.Split(' ', 2);
            Assert.Equal("600", parts[0]);
            Assert.False(File.Exists(parts[1]), $"{parts[1]} was not deleted");
            Assert.Equal(Path.GetTempPath(), Path.GetDirectoryName(parts[1]) + Path.DirectorySeparatorChar);
            Assert.Matches("^codeninja-prompt-[0-9a-f-]{36}\\.md$", Path.GetFileName(parts[1]));
            files.Add(parts[1]);
        }
        return files;
    }

    /// <summary>What the editor scripts found in their files, concatenated.</summary>
    private string FoundText() => File.Exists(Found) ? File.ReadAllText(Found) : string.Empty;

    private string UserMessage(int request) => _client.RequestsReceived[request].Last(m => m.Role == ChatRole.User).Text;

    [Fact]
    public async Task TheSavedTextIsSentAsOnePromptAndTheFileHeldTheTypedText()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '\\n  line one\\nline two\\n\\n' > \"$1\""));

        var result = await RunAsync("draft", CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Single(_client.RequestsReceived);
        Assert.EndsWith("line one\nline two", UserMessage(0));
        Assert.DoesNotContain("  line one", UserMessage(0));
        Assert.Equal("draft", FoundText());
        Assert.Single(OpenedFiles());
        // The submitted text is shown on the row, as a typed line is.
        Assert.Contains("\rask> line one↵line two\u001b[K", result.Stdout);
    }

    [Fact]
    public async Task WithNothingTypedTheFileIsEmpty()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf 'from empty' > \"$1\""));

        var result = await RunAsync(CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.EndsWith("from empty", UserMessage(0));
        Assert.Equal("", FoundText());
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public async Task VisualWinsOverEditor()
    {
        Environment.SetEnvironmentVariable("EDITOR", Editor("editor.sh", "printf 'from editor' > \"$1\""));
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf 'from visual' > \"$1\""));

        var result = await RunAsync(CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Single(_client.RequestsReceived);
        Assert.EndsWith("from visual", UserMessage(0));
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public async Task ABlankVisualFallsBackToEditor()
    {
        Environment.SetEnvironmentVariable("VISUAL", "  ");
        Environment.SetEnvironmentVariable("EDITOR", Editor("editor.sh", "printf 'from editor' > \"$1\""));

        var result = await RunAsync(CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.EndsWith("from editor", UserMessage(0));
    }

    [Fact]
    public async Task AnEmptyFileSendsNothingAndTheTypedTextIsBack()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '  \\n\\t\\n' > \"$1\""));
        // The typed text is back after the failed Ctrl+G; Ctrl+C clears it before /exit.
        var blank = await RunAsync("draft", CtrlG, CtrlC);
        // An untouched file holds the typed text, so only one with nothing typed is empty.
        Environment.SetEnvironmentVariable("VISUAL", Editor("untouched.sh", "true"));
        var untouched = await RunAsync(CtrlG);

        foreach (var result in new[] { blank, untouched })
        {
            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.Equal(1, result.Stdout.Split("Nothing sent: the edited prompt is empty.\n").Length - 1);
        }
        // The row is cleared for the message, then redrawn with the typed text.
        Assert.Contains("\r\u001b[JNothing sent: the edited prompt is empty.\n\rask> draft\u001b[K", blank.Stdout);
        Assert.Contains("\r\u001b[JNothing sent: the edited prompt is empty.\n\rask> \u001b[K", untouched.Stdout);
        Assert.Empty(_client.RequestsReceived);
        Assert.Equal(2, OpenedFiles().Count);
    }

    [Fact]
    public async Task WithoutAnEditorItSaysHowToSetOne()
    {
        var result = await RunAsync("draft", CtrlG, "!", Enter);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("\r\u001b[JCtrl+G needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)\n\rask> draft\u001b[K",
            result.Stdout);
        // The typed text is back and still edited: the line then submitted is the draft with the new text.
        Assert.EndsWith("\ndraft!", UserMessage(0));
        Assert.Single(_client.RequestsReceived);
    }

    [Fact]
    public async Task AFailingEditorSendsNothingAndTheFileIsDeleted()
    {
        string editor = Editor("fail.sh", "printf 'not sent' > \"$1\"; exit 3");
        Environment.SetEnvironmentVariable("VISUAL", editor);

        var result = await RunAsync("draft", CtrlG, CtrlC);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal($"editor '{editor}' exited with code 3\n", result.Stderr);
        Assert.Contains("\rask> draft\u001b[K", result.Stdout[result.Stdout.IndexOf("\r\u001b[J", StringComparison.Ordinal)..]);
        Assert.Empty(_client.RequestsReceived);
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public async Task AnEditorThatCannotStartSendsNothingAndTheFileIsDeleted()
    {
        string editor = Editor("never-runs.sh", "printf 'not sent' > \"$1\"");
        Environment.SetEnvironmentVariable("VISUAL", editor);
        string[] Leftovers() => Directory.GetFiles(Path.GetTempPath(), "codeninja-prompt-*.md");
        string[] before = Leftovers();
        string originalShell = ExternalEditor.ShellPath;
        ExternalEditor.ShellPath = Path.Combine(_root, "no-such-shell");
        ProgramHarness.Result result;
        try
        {
            result = await RunAsync(CtrlG);
        }
        finally
        {
            ExternalEditor.ShellPath = originalShell;
        }

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.StartsWith($"cannot start editor '{editor}': ", result.Stderr);
        Assert.Single(result.Stderr.TrimEnd('\n').Split('\n'));
        Assert.Empty(_client.RequestsReceived);
        Assert.False(File.Exists(Opened));
        Assert.Equal(before.Order(), Leftovers().Order());
    }

    [Fact]
    public async Task TheSavedTextGoesThroughTheSameDispatchAsATypedLine()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '/help\\n' > \"$1\""));

        var result = await RunAsync(CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Available commands:", result.Stdout);
        Assert.Contains("  /edit                 Switch to edit mode from the next prompt (read and write everything)\n", result.Stdout);
        Assert.Contains("  Ctrl+G                Write the prompt in $VISUAL or $EDITOR, starting from the typed text\n", result.Stdout);
        Assert.DoesNotContain("Write a multi-line prompt", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task SavedTextWhoseCommandWordIsFollowedByALineBreakRunsTheCommand()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '/help\\nx\\n' > \"$1\""));

        var result = await RunAsync(CtrlG);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Available commands:", result.Stdout);
        Assert.DoesNotContain("Unknown command", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task ThePlainReaderHasNoEditor()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf 'not sent' > \"$1\""));

        // Piped input: the \a character is text, and nothing opens an editor.
        var result = await ProgramHarness.RunAsync([], ["dr\aaft"], _ => _client, stateHome: StateHome);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.EndsWith("\ndr\aaft", UserMessage(0));
        Assert.False(File.Exists(Opened));
    }

    [Fact]
    public async Task CtrlCWhileTheEditorRunsSendsNothingAndDoesNotExit()
    {
        string started = Path.Combine(_root, "started");
        string release = Path.Combine(_root, "release");
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh",
            $"printf 'not sent' > \"$1\"; : > '{started}'; while [ ! -f '{release}' ]; do sleep 0.05; done; exit 130"));
        var settings = new Settings(DefaultProfile: "t", Profiles: new Dictionary<string, Profile>
        {
            ["t"] = new(ModelId: "tm", Provider: new ProviderSettings("https://t.example.com", "k"))
        });
        var exits = new List<int>();
        var stderr = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader(""), new StringWriter(), stderr, onExit: exits.Add, width: 80,
            readKey: Keys(CtrlG));
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["t"], terminal, new ReplOptions { ClientFactory = _ => _client,
            SessionFolder = Path.Combine(_root, "sessions"), ProfileName = "t" });

        var run = Task.Run(() => repl.RunAsync());
        Assert.True(SpinWait.SpinUntil(() => File.Exists(started), TimeSpan.FromSeconds(20)), "the editor never started");
        terminal.HandleCancelKey();
        File.WriteAllText(release, string.Empty);

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Empty(exits);
        Assert.Empty(_client.RequestsReceived);
        Assert.Single(OpenedFiles());
        // A Ctrl+C is Cancelled even when the editor then exits non-zero: no exit-code line.
        Assert.DoesNotContain("exited with code", stderr.ToString());
    }

    [Fact]
    public void EditorErrorLinesAreDisplaySafe()
    {
        string editor = Path.Combine(_root, "no\u001bsuch-editor");
        string path = Path.Combine(_root, "edited.md");
        string originalShell = ExternalEditor.ShellPath;
        try
        {
            foreach (string shell in new[] { Path.Combine(_root, "no-such-shell"), originalShell })
            {
                ExternalEditor.ShellPath = shell;
                var errors = new List<string>();

                Assert.Equal(EditorOutcome.Failed, ExternalEditor.Edit(editor, path, errors.Add));
                Assert.DoesNotContain('\u001b', Assert.Single(errors));
            }
        }
        finally
        {
            ExternalEditor.ShellPath = originalShell;
        }
    }
}
