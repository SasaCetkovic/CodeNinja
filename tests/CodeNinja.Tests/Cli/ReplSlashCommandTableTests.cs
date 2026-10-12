using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// B9: one slash-command table drives the suggestions, the built-in check, the dispatch and <c>/help</c>; their texts are
/// pinned here verbatim.
/// </summary>
public sealed class ReplSlashCommandTableTests : IDisposable
{
    private static readonly string[] HelpLines =
    [
        "Available commands:",
        "  /profile <name>       Switch model profile for the next turn",
        "  /ask                  Switch to ask mode from the next prompt (read-only)",
        "  /plan                 Switch to plan mode from the next prompt (read-only, plans under .agents/plans/)",
        "  /edit                 Switch to edit mode from the next prompt (read and write everything)",
        "                        After a plan-mode turn writes a plan, you're asked whether to implement it in edit mode",
        "                        (Enter/y accepts, n declines, other text becomes the instructions)",
        "  /resume [<id>]        Resume a saved session (the latest one when no id is given)",
        "  /diff                 Show every change since the session started (git repositories only)",
        "  /context              Show what fills the model's context and how full it is",
        "  /config [<key> [<value>|--unset]] [--project|--local]",
        "                        List the settings, show one, or set or remove one in a settings file (alias /settings)",
        "  /mcp [list]           List the MCP servers the next start configures, and the file of each",
        "  /mcp add <name> --url <url> [--header \"<Name>: <value>\"]... [--project|--local]",
        "  /mcp add <name> [--env <NAME>=<value>]... [--project|--local] -- <command> [<arg>...]",
        "  /mcp remove <name> [--project|--local]",
        "                        Add or remove an MCP server in a settings file; applies from the next start",
        "  /handoff              Write a handoff file and offer to continue in a fresh session",
        "                        /handoff review <file> opens a handoff in $VISUAL or $EDITOR and marks it reviewed",
        "  /reasoning on|off     Toggle reasoning display (always stored in transcript)",
        "  /<skill-name> [text]  Run a skill (Tab after / lists them)",
        "  /help                 Show this help message",
        "  /exit                 Exit the session",
        "Keys at the prompt:",
        "  Shift+Tab             Rotate the mode ask → plan → edit, keeping the typed text",
        "  Ctrl+G                Write the prompt in $VISUAL or $EDITOR, starting from the typed text"
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-slash-table-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Help_PrintsEveryLineVerbatim()
    {
        var stdout = await RunAsync("/help\n/exit\n");

        Assert.Contains(string.Join("\n", HelpLines) + "\n", stdout.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownCommand_NamesItAsTyped_ThenPrintsTheHelp()
    {
        var stdout = await RunAsync("/NoSuch thing\n/exit\n");

        Assert.Contains("Unknown command: /NoSuch\n" + string.Join("\n", HelpLines) + "\n", stdout.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/QUIT")]
    [InlineData("/Exit extra words")]
    public async Task ExitAndItsAlias_EndTheSession_IgnoringCase(string command)
    {
        var stdout = await RunAsync(command + "\n/help\n");

        Assert.DoesNotContain("Available commands:", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Suggestions_ListTheCommandsInHelpOrder_WithTheirDescriptions()
    {
        Assert.Equal(
        [
            ("/profile", "Switch model profile for the next turn"),
            ("/ask", "Switch to ask mode from the next prompt"),
            ("/plan", "Switch to plan mode from the next prompt"),
            ("/edit", "Switch to edit mode from the next prompt"),
            ("/resume", "Resume a saved session"),
            ("/diff", "Show every change since the session started"),
            ("/context", "Show what fills the model's context"),
            ("/config", "View and change settings"),
            ("/mcp", "List, add and remove MCP servers"),
            ("/handoff", "Write a handoff and offer a fresh session"),
            ("/reasoning", "Toggle reasoning display"),
            ("/help", "Show the commands"),
            ("/exit", "Exit the session")
        ], ReplSuggestions.Commands.Select(c => (c.Item, c.Description)));
    }

    [Theory]
    [InlineData("/quit", true)]
    [InlineData("/SETTINGS", true)]
    [InlineData("/Handoff", true)]
    [InlineData("/review-guide", false)]
    [InlineData("/", false)]
    public void BuiltInCheck_CoversNamesAndAliases_IgnoringCase(string word, bool builtIn)
    {
        Assert.Equal(builtIn, ReplSuggestions.IsBuiltInCommand(word));
    }

    private async Task<string> RunAsync(string input)
    {
        var settings = new Settings(DefaultProfile: "t", Profiles: new Dictionary<string, Profile>
        {
            ["t"] = new(ModelId: "tm", Provider: new ProviderSettings("https://t.example.com", "k"))
        });
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        using var stdout = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader(input), stdout, new StringWriter());
        await using var repl = await Repl.CreateAsync(project, settings, settings.Profiles!["t"], terminal, new ReplOptions
        {
            ClientFactory = _ => new ScriptedChatClient(),
            SessionFolder = Path.Combine(_root, "sessions"),
            ProfileName = "t",
            UserHomeOverride = Path.Combine(_root, "home"),
            XdgConfigHomeOverride = Path.Combine(_root, "config")
        });

        Assert.Equal(0, await repl.RunAsync());

        return stdout.ToString();
    }
}
