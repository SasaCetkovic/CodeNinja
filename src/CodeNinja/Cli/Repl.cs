using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Interactive REPL loop for CodeNinja sessions (FR1, AC).
/// Supports streaming answers, reasoning visibility toggle, profile switching,
/// help, and session exit.
/// </summary>
public class Repl
{
    private readonly string _projectRoot;
    private readonly Settings _settings;
    private readonly ITerminal _terminal;
    private readonly Func<Profile, IChatClient> _clientFactory;

    private Profile _currentProfile;
    private readonly Session.Session _session;
    private IChatClient _currentClient;
    private ChatMessage _currentPrefix;
    private readonly IReadOnlyList<AITool> _tools;
    private readonly ToolSettings _toolSettings;
    private readonly ToolInvoker _toolInvoker;
    private readonly DiagnosticsLog _diagnostics;
    private readonly AITool _invalidToolCall;
    private readonly int _maxRepairs;

    public Session.Session Session => _session;
    public Profile CurrentProfile => _currentProfile;

    /// <summary>
    /// The client turns run through: the profile's protocol client wrapped in the repair decorator and FICC with the choke point.
    /// </summary>
    public IChatClient Client => _currentClient;

    /// <summary>
    /// The session's tools parameter (part of the stable prefix), sorted by name.
    /// </summary>
    public IReadOnlyList<AITool> Tools => _tools;

    public ToolInvoker ToolInvoker => _toolInvoker;

    public Repl(
        string projectRoot,
        Settings settings,
        Profile initialProfile,
        ITerminal terminal,
        Func<Profile, IChatClient>? clientFactory = null,
        string? sessionFolder = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _currentProfile = initialProfile ?? throw new ArgumentNullException(nameof(initialProfile));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));

        _clientFactory = clientFactory ?? (p => new ChatCompletionsClient(new HttpClient(), p));

        _session = new Session.Session(_projectRoot, _currentProfile);

        // Tools and the choke point are built once per session (AD-5, AD-7).
        _toolSettings = _settings.Tools ?? new ToolSettings();
        _tools = PromptAssembler.BuildToolsParameter(BuiltInTools.Create(_projectRoot, _settings));
        string resolvedSessionFolder = sessionFolder ?? SessionPaths.GetSessionFolder(_projectRoot);
        _toolInvoker = new ToolInvoker(resolvedSessionFolder, _session.SessionId, _toolSettings);
        _diagnostics = new DiagnosticsLog(resolvedSessionFolder, _session.SessionId);
        _invalidToolCall = InvalidToolCallTool.Create(_tools.Select(t => t.Name));
        _maxRepairs = _settings.Providers?.MaxRepairs ?? ProvidersSettings.DefaultMaxRepairs;

        _currentClient = CreateClient(_currentProfile);
        _currentPrefix = PromptAssembler.BuildStablePrefix(_projectRoot, _currentProfile);
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        _terminal.WriteLine($"CodeNinja interactive session started ({_currentProfile.ModelId}). Type /help for commands, Ctrl+D or /exit to quit.");

        while (!cancellationToken.IsCancellationRequested)
        {
            _terminal.Write("> ");
            string? line = _terminal.ReadLine();

            // Null input indicates EOF / Ctrl+D (AC)
            if (line == null)
            {
                _terminal.WriteLine();
                break;
            }

            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (trimmed.StartsWith("/"))
            {
                bool shouldExit = HandleSlashCommand(trimmed);
                if (shouldExit)
                {
                    break;
                }
                continue;
            }

            // Normal user prompt: execute turn through TurnLoop (AD-2, AD-5)
            var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools);
            await turnLoop.RunTurnAsync(trimmed, _currentPrefix, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    private IChatClient CreateClient(Profile profile) =>
        FunctionInvocation.Wrap(
            new RepairChatClient(_clientFactory(profile), _maxRepairs, a => _diagnostics.Write("retry", a)),
            _toolSettings,
            _toolInvoker,
            additionalTools: [_invalidToolCall]);

    private bool HandleSlashCommand(string input)
    {
        string[] parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string command = parts[0].ToLowerInvariant();

        switch (command)
        {
            case "/exit":
            case "/quit":
                return true;

            case "/help":
                PrintHelp();
                return false;

            case "/reasoning":
                if (parts.Length > 1 && string.Equals(parts[1], "on", StringComparison.OrdinalIgnoreCase))
                {
                    _terminal.ReasoningVisible = true;
                    _terminal.WriteLine("Reasoning display turned ON.");
                }
                else if (parts.Length > 1 && string.Equals(parts[1], "off", StringComparison.OrdinalIgnoreCase))
                {
                    _terminal.ReasoningVisible = false;
                    _terminal.WriteLine("Reasoning display turned OFF.");
                }
                else
                {
                    _terminal.WriteLine("Usage: /reasoning on|off");
                }
                return false;

            case "/profile":
                string profileArg = input.Length > command.Length ? input.Substring(command.Length).Trim() : string.Empty;
                if (string.IsNullOrEmpty(profileArg))
                {
                    _terminal.WriteLine("Usage: /profile <name>");
                    _terminal.WriteLine($"Current profile: {_currentProfile.ModelId}");
                    return false;
                }

                string profileName = profileArg;
                try
                {
                    var resolved = ProfileResolver.ResolveProfile(_settings, profileName);
                    _currentProfile = resolved;
                    _session.CurrentProfile = resolved;
                    _currentClient = CreateClient(resolved);
                    _currentPrefix = PromptAssembler.BuildStablePrefix(_projectRoot, resolved);
                    _terminal.WriteLine($"Switched to profile '{profileName}' for the next turn.");
                }
                catch (Exception ex)
                {
                    _terminal.WriteError($"Cannot switch to profile '{profileName}': {ex.Message}");
                    _terminal.WriteLine("Available profiles:");
                    if (_settings.Profiles != null)
                    {
                        foreach (var name in _settings.Profiles.Keys)
                        {
                            _terminal.WriteLine($"  - {name}");
                        }
                    }
                }
                return false;

            default:
                // Unknown command prints /help's list without sending anything to the model (AC)
                _terminal.WriteLine($"Unknown command: {command}");
                PrintHelp();
                return false;
        }
    }

    private void PrintHelp()
    {
        _terminal.WriteLine("Available commands:");
        _terminal.WriteLine("  /profile <name>    Switch model profile for the next turn");
        _terminal.WriteLine("  /reasoning on|off  Toggle reasoning display (always stored in transcript)");
        _terminal.WriteLine("  /help              Show this help message");
        _terminal.WriteLine("  /exit              Exit the session");
    }
}
