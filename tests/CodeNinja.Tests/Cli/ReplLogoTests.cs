using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The logo an interactive session starts with: written above the session line on a terminal that reads with the line
/// editor and is wide enough for it, and nowhere else.
/// </summary>
public sealed class ReplLogoTests : IDisposable
{
    private const string SessionLine = "CodeNinja interactive session started (tm).";

    private static readonly string Logo = string.Join('\n',
        $"{Environment.NewLine}{Environment.NewLine}",
        @"  ___|           |       \  |_)      _)",
        @" |      _ \   _` |  _ \   \ | | __ \  |  _` |",
        @" |     (   | (   |  __/ |\  | | |   | | (   |",
        @"\____|\___/ \__,_|\___|_| \_|_|_|  _| |\__,_|",
        @"                                  ___/",
        "",
        "");

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-logo-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task InteractiveTerminal_WritesTheLogoAndABlankLineBeforeTheSessionLine()
    {
        var stdout = await RunAsync(interactive: true, width: 80);

        Assert.StartsWith(Logo + SessionLine, stdout.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InteractiveTerminal_NarrowerThanTheLogo_WritesNoLogo()
    {
        var stdout = await RunAsync(interactive: true, width: 44);

        Assert.StartsWith(SessionLine, stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PipedInput_WritesNoLogo()
    {
        var stdout = await RunAsync(interactive: false, width: 80);

        Assert.StartsWith(SessionLine, stdout, StringComparison.Ordinal);
    }

    private async Task<string> RunAsync(bool interactive, int width)
    {
        var settings = new Settings(DefaultProfile: "t", Profiles: new Dictionary<string, Profile>
        {
            ["t"] = new(ModelId: "tm", Provider: new ProviderSettings("https://t.example.com", "k"))
        });
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        using var stdout = new StringWriter();
        var keys = new Queue<ConsoleKeyInfo>("/exit\r".Select(c => c == '\r'
            ? new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)
            : new ConsoleKeyInfo(c, 0, false, false, false)));
        var terminal = new ConsoleTerminal(new StringReader(interactive ? "" : "/exit\n"), stdout, new StringWriter(),
            width: width, readKey: interactive ? keys.Dequeue : null);
        await using var repl = await Repl.CreateAsync(project, settings, settings.Profiles!["t"], terminal, new ReplOptions { ClientFactory = _ => new ScriptedChatClient(),
            SessionFolder = Path.Combine(_root, "sessions"), ProfileName = "t" });

        Assert.Equal(0, await repl.RunAsync());

        return stdout.ToString();
    }
}
