using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's <c>/edit</c> (Story 12.2), through <see cref="ProgramHarness"/>'s virtual terminal: the text saved in
/// <c>$VISUAL</c>, else <c>$EDITOR</c>, is the next input. <c>VISUAL</c> and <c>EDITOR</c> point at temporary scripts that
/// record the path they were given, so each test can check the temporary file is gone afterwards. The Ctrl+C test drives
/// a <see cref="Repl"/> directly, to hold its terminal.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplEditCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-edit-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");
    private readonly ScriptedChatClient _client = new();

    private string Project => Path.Combine(_root, "project");
    private string StateHome => Path.Combine(_root, "state");
    // Each editor script appends the path it was given here, and whether that file's mode was 600.
    private string Opened => Path.Combine(_root, "opened.txt");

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

    private ProgramHarness.Result Run(params string[] typedLines) =>
        ProgramHarness.Run([], typedLines, _ => _client, stateHome: StateHome);

    /// <summary>An editor script that records its file, then runs <paramref name="body"/> with the file as <c>$1</c>.</summary>
    private string Editor(string name, string body)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" +
            $"mode=$(stat -c %a \"$1\" 2>/dev/null || stat -f %Lp \"$1\")\n" +
            $"printf '%s %s\\n' \"$mode\" \"$1\" >> '{Opened}'\n" +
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

    private string UserMessage(int request) => _client.RequestsReceived[request].Last(m => m.Role == ChatRole.User).Text;

    [Fact]
    public void TheSavedTextIsSentAsOnePrompt()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '\\n  line one\\nline two\\n\\n' > \"$1\""));

        var result = Run("/edit");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Single(_client.RequestsReceived);
        Assert.EndsWith("line one\nline two", UserMessage(0));
        Assert.DoesNotContain("  line one", UserMessage(0));
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public void VisualWinsOverEditorAndTheCommandIgnoresCase()
    {
        Environment.SetEnvironmentVariable("EDITOR", Editor("editor.sh", "printf 'from editor' > \"$1\""));
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf 'from visual' > \"$1\""));

        var result = Run("/EDIT");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Single(_client.RequestsReceived);
        Assert.EndsWith("from visual", UserMessage(0));
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public void ABlankVisualFallsBackToEditor()
    {
        Environment.SetEnvironmentVariable("VISUAL", "  ");
        Environment.SetEnvironmentVariable("EDITOR", Editor("editor.sh", "printf 'from editor' > \"$1\""));

        var result = Run("/edit");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.EndsWith("from editor", UserMessage(0));
    }

    [Fact]
    public void AnEmptyFileSendsNothing()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '  \\n\\t\\n' > \"$1\""));
        var blank = Run("/edit");
        Environment.SetEnvironmentVariable("VISUAL", Editor("untouched.sh", "true"));
        var untouched = Run("/edit");

        foreach (var result in new[] { blank, untouched })
        {
            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.Equal(1, result.Stdout.Split("Nothing sent: the edited prompt is empty.\n").Length - 1);
        }
        Assert.Empty(_client.RequestsReceived);
        Assert.Equal(2, OpenedFiles().Count);
    }

    [Fact]
    public void WithoutAnEditorItSaysHowToSetOne()
    {
        var result = Run("/edit");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("> /edit needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)\n", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public void AFailingEditorSendsNothingAndTheFileIsDeleted()
    {
        string editor = Editor("fail.sh", "printf 'not sent' > \"$1\"; exit 3");
        Environment.SetEnvironmentVariable("VISUAL", editor);

        var result = Run("/edit");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal($"editor '{editor}' exited with code 3\n", result.Stderr);
        Assert.Empty(_client.RequestsReceived);
        Assert.Single(OpenedFiles());
    }

    [Fact]
    public void AnEditorThatCannotStartSendsNothingAndTheFileIsDeleted()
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
            result = Run("/edit");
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
    public void AnArgumentPrintsTheUsageAndOpensNoEditor()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf 'not sent' > \"$1\""));

        var result = Run("/edit foo");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("> Usage: /edit\n", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
        Assert.False(File.Exists(Opened));
    }

    [Fact]
    public void TheSavedTextGoesThroughTheSameDispatchAsATypedLine()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '/help\\n' > \"$1\""));

        var result = Run("/edit");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Available commands:", result.Stdout);
        Assert.Contains("  /edit                 Write a multi-line prompt in $VISUAL or $EDITOR\n", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public void SavedTextWhoseCommandWordIsFollowedByALineBreakRunsTheCommand()
    {
        Environment.SetEnvironmentVariable("VISUAL", Editor("visual.sh", "printf '/help\\nx\\n' > \"$1\""));

        var result = Run("/edit");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Available commands:", result.Stdout);
        Assert.DoesNotContain("Unknown command", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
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
        var terminal = new ConsoleTerminal(new StringReader("/edit\n"), new StringWriter(), stderr, onExit: exits.Add);
        using var repl = new Repl(Project, settings, settings.Profiles!["t"], terminal, _ => _client,
            sessionFolder: Path.Combine(_root, "sessions"), profileName: "t");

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
