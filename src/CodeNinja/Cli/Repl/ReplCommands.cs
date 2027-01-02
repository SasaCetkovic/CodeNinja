using System.Collections.Frozen;

namespace CodeNinja.Cli;

internal readonly record struct CommandInput(string Input, string[] Words, string Command)
{
    // Names may contain spaces, so Words[1] isn't enough.
    public string Argument => Input.Length > Command.Length ? Input.Substring(Command.Length).Trim() : string.Empty;
}

// RunsBeforeLoad handlers must not depend on state built during background startup.
// Returning true from RunAsync ends the session.
internal sealed record SlashCommand(
    string Name,
    string Description,
    IReadOnlyList<string> Help,
    bool RunsBeforeLoad,
    Func<Repl, CommandInput, CancellationToken, Task<bool>> RunAsync,
    string? Alias = null,
    SlashArguments Arguments = SlashArguments.None);

public partial class Repl
{
    private const string _SkillCommandHelp = "  /<skill-name> [text]  Run a skill (Tab after / lists them)";

    private static readonly Task<bool> _continue = Task.FromResult(false);

    // Order matters: /help and suggestions both follow this list.
    internal static IReadOnlyList<SlashCommand> SlashCommands { get; } =
    [
        new(
            "/profile",
            "Switch model profile for the next turn",
            ["  /profile <name>       Switch model profile for the next turn"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.ProfileCommandAsync(input, ct),
            Arguments: SlashArguments.Profiles),
        new(
            "/effort",
            "Show or change reasoning effort",
            ["  /effort [level]       Show or change reasoning effort (default resets it)"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.EffortCommandAsync(input.Argument, ct),
            Arguments: SlashArguments.EffortLevels),
        new(
            "/ask",
            "Switch to ask mode from the next prompt",
            ["  /ask                  Switch to ask mode from the next prompt (read-only)"],
            RunsBeforeLoad: true,
            static (repl, input, _) => repl.ModeCommand(AgentMode.Ask, input)),
        new(
            "/plan",
            "Switch to plan mode from the next prompt",
            ["  /plan                 Switch to plan mode from the next prompt (read-only, plans under .agents/plans/)"],
            RunsBeforeLoad: true,
            static (repl, input, _) => repl.ModeCommand(AgentMode.Plan, input)),
        new(
            "/edit",
            "Switch to edit mode from the next prompt",
            [
                "  /edit                 Switch to edit mode from the next prompt (read and write everything)",
                "                        After a plan-mode turn writes a plan, you're asked whether to implement it in edit mode",
                "                        (Enter/y accepts, n declines, other text becomes the instructions)"
            ],
            RunsBeforeLoad: true,
            static (repl, input, _) => repl.ModeCommand(AgentMode.Edit, input)),
        new(
            "/resume",
            "Resume a saved session",
            ["  /resume [<id>]        Resume a saved session (the latest one when no id is given)"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.ResumeCommandAsync(input, ct),
            Arguments: SlashArguments.Sessions),
        new(
            "/fork",
            "Branch the conversation through a completed turn",
            ["  /fork [turn]          Branch through a completed reply; both sessions share the current files"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.ForkCommandAsync(input, ct)),
        new(
            "/diff",
            "Show every change since the session started",
            ["  /diff                 Show every change since the session started (git repositories only)",
             "  /diff last|<turn>     Preview one recorded turn"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.DiffCommandAsync(input, ct)),
        new(
            "/undo",
            "Preview and undo the latest turn",
            ["  /undo                 Preview the latest turn; choose files, conversation, both or cancel"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.RewindCommandAsync(input, ct)),
        new(
            "/rewind",
            "Preview and rewind from an earlier turn",
            ["  /rewind [turn]        Preview through the latest turn; choose files, conversation, both or cancel"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.RewindCommandAsync(input, ct)),
        new(
            "/context",
            "Show what fills the model's context",
            ["  /context              Show what fills the model's context and how full it is",
             "  /context reset        Restore archived tool output when context archive is enabled"],
            RunsBeforeLoad: false,
            static (repl, input, _) => repl.ContextCommand(input)),
        new(
            "/usage",
            "Show session token usage and estimated API cost",
            ["  /usage                Show session token usage and estimated API cost, including children"],
            RunsBeforeLoad: true,
            static (repl, input, _) => RunSync(() => repl.UsageCommand(input))),
        new(
            "/config",
            "View and change settings",
            [
                "  /config [<key> [<value>|--unset]] [--project|--local]",
                "                        List the settings, show one, or set or remove one in a settings file (alias /settings)"
            ],
            RunsBeforeLoad: true,
            static (repl, input, _) => RunSync(() => repl.ConfigCommand(input.Input)),
            "/settings",
            SlashArguments.SettingKeys),
        new(
            "/mcp",
            "List, add and remove MCP servers",
            [
                "  /mcp [list]           List the MCP servers the next start configures, and the file of each",
                "  /mcp add <name> --url <url> [--header \"<Name>: <value>\"]... [--project|--local]",
                "  /mcp add <name> [--env <NAME>=<value>]... [--project|--local] -- <command> [<arg>...]",
                "  /mcp remove <name> [--project|--local]",
                "                        Add or remove an MCP server in a settings file; applies from the next start"
            ],
            RunsBeforeLoad: true,
            static (repl, input, ct) => repl.McpServersCommandAsync(input.Input, ct),
            Arguments: SlashArguments.McpSubcommands),
        new(
            "/add-dir",
            "List, add or remove additional working directories",
            [
                "  /add-dir [<path>]     List additional directories, or add one to this session",
                "  /add-dir remove <path>",
                "                        Remove an additional directory from this session"
            ],
            RunsBeforeLoad: true,
            static (repl, input, _) => repl.AddDirCommand(input),
            Arguments: SlashArguments.AddDirSubcommands),
        new(
            "/clear",
            "Clear the conversation and start a fresh session",
            ["  /clear                Clear the conversation and continue in a fresh session"],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.ClearCommandAsync(input, ct)),
        new(
            "/handoff",
            "Write a handoff and offer a fresh session",
            [
                "  /handoff              Write a handoff file and offer to continue in a fresh session",
                "  /handoff skip-notes   Write the handoff from local facts without asking the model for notes",
                "                        /handoff review <file> opens a handoff in $EDITOR or $VISUAL and marks it reviewed"
            ],
            RunsBeforeLoad: false,
            static (repl, input, ct) => repl.HandoffCommandAsync(input, ct)),
        new(
            "/goal",
            "Keep working until a model judges the condition met",
            [
                "  /goal <condition>     Keep working until a model judges the condition met",
                "                        /goal shows the goal; /goal clear removes it"
            ],
            RunsBeforeLoad: false,
            static (repl, input, _) => repl.GoalCommand(input)),
        new(
            "/reasoning",
            "Toggle reasoning display",
            ["  /reasoning on|off     Toggle reasoning display (always stored in transcript)"],
            RunsBeforeLoad: true,
            static (repl, input, _) => repl.ReasoningCommand(input),
            Arguments: SlashArguments.ReasoningValues),
        new(
            "/help",
            "Show the commands",
            ["  /help                 Show this help message"],
            RunsBeforeLoad: true,
            static (repl, _, _) => RunSync(repl.PrintHelp)),
        new(
            "/exit",
            "Exit the session",
            ["  /exit                 Exit the session"],
            RunsBeforeLoad: true,
            static (_, _, _) => Task.FromResult(true),
            "/quit")
    ];

    // Dispatch already lowercases the input. Skills and suggestions check unnormalized words.
    private static readonly FrozenDictionary<string, SlashCommand> _slashCommandsByWord = SlashCommands
        .SelectMany(command => (command.Alias is null ? [command.Name] : new[] { command.Name, command.Alias })
            .Select(word => KeyValuePair.Create(word, command)))
        .ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> _builtInWords =
        _slashCommandsByWord.Keys.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static SlashCommand? FindSlashCommand(string word)
    {
        return _slashCommandsByWord.GetValueOrDefault(word);
    }

    internal static bool IsBuiltInSlashCommand(string word)
    {
        return _builtInWords.Contains(word);
    }

    private static bool RunsBeforeLoad(string input)
    {
        return FindSlashCommand(CommandWord(input).ToLowerInvariant())?.RunsBeforeLoad == true;
    }

    private async Task<bool> HandleSlashCommandAsync(string input, CancellationToken cancellationToken, FollowUpDelivery? delivery)
    {
        var words = CommandWords(input);
        var command = new CommandInput(input, words, words[0].ToLowerInvariant());

        if (FindSlashCommand(command.Command) is { } builtIn)
        {
            if (_settings.Restricted && builtIn.Name is "/handoff" or "/diff")
            {
                _terminal.WriteError($"{builtIn.Name} requires project trust.");
                return false;
            }

            // Built-ins run locally. Delivery is dispatch, not successful completion of the command.
            delivery?.Commit();
            delivery?.RecordHistory();
            return await builtIn.RunAsync(this, command, cancellationToken);
        }

        _terminal.WriteLine($"Unknown command: {DisplayText.Safe(words[0])}");
        PrintHelp();

        return false;
    }

    private void PrintHelp()
    {
        _terminal.WriteLine("Available commands:");
        foreach (var command in SlashCommands)
        {
            if (command.Name == "/help")
            {
                _terminal.WriteLine(_SkillCommandHelp);
            }

            foreach (var line in command.Help)
            {
                _terminal.WriteLine(line);
            }
        }

        _terminal.WriteLine("Keys at the prompt:");
        _terminal.WriteLine("  Shift+Tab             Rotate the mode ask → plan → edit, keeping the typed text");
        _terminal.WriteLine("  Ctrl+G                Write the prompt in $EDITOR or $VISUAL, starting from the typed text");
    }

    private static Task<bool> RunSync(Action command)
    {
        command();

        return _continue;
    }

    private Task<bool> ReasoningCommand(CommandInput input)
    {
        var words = input.Words;
        if (words.Length > 1 && string.Equals(words[1], "on", StringComparison.OrdinalIgnoreCase))
        {
            _terminal.ReasoningVisible = true;
            _terminal.WriteLine("Reasoning display turned ON.");
        }
        else if (words.Length > 1 && string.Equals(words[1], "off", StringComparison.OrdinalIgnoreCase))
        {
            _terminal.ReasoningVisible = false;
            _terminal.WriteLine("Reasoning display turned OFF.");
        }
        else
        {
            _terminal.WriteLine("Usage: /reasoning on|off");
        }

        return _continue;
    }

    private Task<bool> ProfileCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        var profileArg = input.Argument;
        if (string.IsNullOrEmpty(profileArg))
        {
            _terminal.WriteLine("Usage: /profile <name>");
            _terminal.WriteLine($"Current profile: {DisplayText.Safe(CurrentProfileName)} ({DisplayText.Safe(CurrentProfile.Model ?? string.Empty)})");

            return _continue;
        }

        return ChangeProviderAsync(() => SwitchProfile(profileArg), cancellationToken);
    }

    private Task<bool> ModeCommand(AgentMode mode, CommandInput input)
    {
        HandleModeCommand(mode, input.Words);

        return _continue;
    }

    private async Task<bool> DiffCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        if (input.Words.Length > 1)
        {
            return await RewindCommandAsync(input, cancellationToken);
        }

        await ShowDiffAsync(cancellationToken);

        return false;
    }

    private Task<bool> ContextCommand(CommandInput input)
    {
        if (input.Words is [_, "reset"])
        {
            ResetContextArchive();
        }
        else if (input.Words.Length > 1)
        {
            _terminal.WriteLine(ArchiveEnabled ? "Usage: /context [reset]" : "Usage: /context");
        }
        else
        {
            ShowSecurityStatus();
            ShowContext();
            ShowContextArchive();
        }

        return _continue;
    }

    private async Task<bool> HandoffCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        var words = input.Words;
        if (words.Length == 3 && string.Equals(words[1], "review", StringComparison.OrdinalIgnoreCase))
        {
            ReviewHandoff(words[2]);

            return false;
        }

        var skipNotes = words.Length == 2 && string.Equals(words[1], "skip-notes", StringComparison.OrdinalIgnoreCase);
        if (words.Length > 1 && !skipNotes)
        {
            _terminal.WriteLine(_HandoffUsage);

            return false;
        }

        await HandoffAsync(skipNotes, cancellationToken);

        return false;
    }

    private async Task<bool> ResumeCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        var resumeArg = input.Argument;
        if (await ResumeAsync(string.IsNullOrEmpty(resumeArg) ? null : resumeArg, null, cancellationToken: cancellationToken))
        {
            ShowUnreviewedHandoffs();
        }

        return false;
    }
}
