using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Prompts;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     What the root command was invoked with: the resolved project root (the worktree's with <c>--worktree</c>) and
///     settings, the explicit <c>--profile</c> (name and resolved profile), <c>--resume [&lt;id&gt;]</c>, <c>--prompt</c>,
///     the explicit <c>--mode</c> (null when not given) and <c>--output-format</c> (text when not given), the session-log
///     context of the action's log scope, which holds the diagnostics recorded before a session exists until the REPL binds
///     it, the name of the entered <c>--worktree</c> (null without one), and the resolved <c>--add-dir</c> directories
///     (excluding the project root). The action's cancellation token travels beside it.
/// </summary>
public sealed record CliRequest(
    string ProjectRoot,
    Settings Settings,
    Profile? Profile,
    string? ProfileName,
    bool Resume,
    string? ResumeId,
    string? Prompt = null,
    AgentMode? Mode = null,
    SessionLogContext? LogContext = null,
    OutputFormat OutputFormat = OutputFormat.Text,
    string? WorktreeName = null,
    IReadOnlyList<string>? AdditionalDirectories = null);

/// <summary>
///     The <c>codeninja</c> command line: builds the command tree, parses the arguments and invokes the action. Each action
///     runs in its own scope (<see cref="CommandScopes" />): the root action on the <see cref="SessionCommand" /> it
///     resolves, the subcommands on their own command classes.
/// </summary>
internal sealed partial class CommandLineBuilder
{
    private readonly CommandScopes _scopes;
    private readonly IStandardStreams _streams;
    private readonly ProjectRootResolver _projectRoots;
    private readonly SettingsLoader _settingsLoader;
    private readonly FileLogOptions _fileLog;
    private readonly ILogger<CommandLineBuilder> _logger;

    /// <summary>
    ///     The <c>codeninja</c> command line: builds the command tree, parses the arguments and invokes the action. Each action
    ///     runs in its own scope (<see cref="CommandScopes" />): the root action on the <see cref="SessionCommand" /> it
    ///     resolves, the subcommands on their own command classes.
    /// </summary>
    public CommandLineBuilder(
        CommandScopes scopes,
        IStandardStreams streams,
        ProjectRootResolver projectRoots,
        SettingsLoader settingsLoader,
        FileLogOptions fileLog,
        ILogger<CommandLineBuilder> logger)
    {
        _scopes = scopes;
        _streams = streams;
        _projectRoots = projectRoots;
        _settingsLoader = settingsLoader;
        _fileLog = fileLog;
        _logger = logger;
    }

    private const string _RedactedPlaceholder = "[redacted]";
    private static readonly string[] _secretKeyFragments = ["key", "secret", "token", "password", "passwd", "auth", "credential", "cookie", "signature"];

    /// <summary>Parses <paramref name="args" /> and invokes the command tree's action with <paramref name="cancellationToken" />.</summary>
    public Task<int> InvokeAsync(string[] args, CancellationToken cancellationToken)
    {
        return ParseAndInvokeAsync(BuildRootCommand(), args, cancellationToken);
    }

    /// <summary>
    ///     The <c>codeninja</c> command tree. Every action is asynchronous and uses only the token its invocation hands it
    ///     (<see cref="ParseAndInvokeAsync" /> passes the application's shutdown token).
    /// </summary>
    public RootCommand BuildRootCommand()
    {
        var rootCommand = new RootCommand("CodeNinja CLI coding agent for .NET 11");
        var options = new RootOptions();
        options.AddTo(rootCommand);

        // Subcommand: profiles
        rootCommand.Add(BuildProfilesCommand());

        // Subcommand: providers (defaults). It loads no settings.
        rootCommand.Add(BuildProvidersCommand());

        // Subcommand: prompt (list, show, edit, reset). Only edit loads settings, for editor.variable.
        rootCommand.Add(PromptCommand.Create(_scopes));

        // Subcommand: mcp (list, add, remove). It seeds the user settings file like profiles list, and starts no session.
        rootCommand.Add(McpCommand.Create(_scopes));

        // Subcommands: login (chatgpt, status) and logout (chatgpt). They load no settings.
        var (loginCommand, logoutCommand) = LoginCommand.Create(_scopes);

        rootCommand.Add(loginCommand);
        rootCommand.Add(logoutCommand);

        // Hidden subcommand: tmux-pane, the viewer a sub-agent's tmux pane runs (tmux.enabled). It needs no settings or scope.
        rootCommand.Add(TmuxPaneCommand.Create(_streams));

        // Hidden subcommand: tmux-chat, the viewer and inbox writer of the session chat's tmux pane. It needs no settings or scope.
        rootCommand.Add(TmuxChatCommand.Create(_streams));

        // Hidden subcommand: tmux-status, the viewer of the status pane (tmux.statusPane). It needs no settings or scope.
        rootCommand.Add(TmuxStatusCommand.Create(_streams));

        // Hidden subcommand: claude-relay hook, the Claude Code hook of an interactive claude sub-agent
        // (agents.claude.interactive). It needs no settings or scope.
        rootCommand.Add(ClaudeRelayCommand.Create(_streams));

        // The session runs on the SessionCommand of the action's scope.
        rootCommand.SetAction((parseResult, cancellationToken) => _scopes.RunAsync<SessionCommand>(session => CommandFailures.RunAsync(
            () => RunRootAsync(parseResult, options, session, cancellationToken),
            ex => SettingsFailure(ex, sessionStart: true),
            _streams.Error.WriteLine)));

        return rootCommand;
    }

    /// <summary>
    ///     <c>codeninja profiles [list]</c>, and <c>codeninja profiles defaults</c>, which prints the shipped profiles as a
    ///     settings fragment and reads no settings.
    /// </summary>
    private Command BuildProfilesCommand()
    {
        var profilesCommand = new Command("profiles", "List and manage model profiles");
        var listSubCommand = new Command("list", "List available model profiles");
        var defaultsSubCommand = new Command("defaults", "Print the shipped model profiles as a settings \"profiles\" array");

        profilesCommand.SetAction((_, cancellationToken) => ListProfilesAsync(cancellationToken));
        listSubCommand.SetAction((_, cancellationToken) => ListProfilesAsync(cancellationToken));
        defaultsSubCommand.SetAction(_ =>
        {
            _streams.Out.Write(DefaultProfiles.Json());

            return 0;
        });

        profilesCommand.Add(listSubCommand);
        profilesCommand.Add(defaultsSubCommand);

        return profilesCommand;
    }

    /// <summary>
    ///     <c>codeninja providers defaults</c>, which prints the shipped provider definitions as a settings fragment and reads
    ///     no settings. The group itself has no action, as <c>login</c> has none.
    /// </summary>
    private Command BuildProvidersCommand()
    {
        var providersCommand = new Command("providers", "Show the provider definitions profiles name");
        var defaultsSubCommand = new Command("defaults", "Print the shipped provider definitions as a settings \"providers\" map");

        defaultsSubCommand.SetAction(_ =>
        {
            _streams.Out.Write(DefaultProviders.Json());

            return 0;
        });

        providersCommand.Add(defaultsSubCommand);

        return providersCommand;
    }

    /// <summary>
    ///     The root command's action: <c>--list-profiles</c>, or a session, in the worktree <c>--worktree</c> names when it
    ///     is given.
    /// </summary>
    private async Task<int> RunRootAsync(ParseResult parseResult, RootOptions options, SessionCommand session, CancellationToken cancellationToken)
    {
        if (parseResult.GetValue(options.ListProfilesOption))
        {
            await ExecuteListProfilesAsync(cancellationToken);

            return 0;
        }

        // The checks that need nothing but the arguments run before a worktree is entered.
        if (!options.TryRead(parseResult, out var arguments, out var error))
        {
            await _streams.Error.WriteLineAsync(error, cancellationToken);

            return 2;
        }

        var projectRoot = await _projectRoots.ResolveProjectRootAsync(null, cancellationToken);
        try
        {
            if (arguments.WorktreeName == null)
            {
                return await StartSessionAsync(session, arguments, projectRoot, null, cancellationToken);
            }

            var entry = await WorktreeSession.EnterAsync(projectRoot, arguments.WorktreeName, _projectRoots, _streams.Error, cancellationToken);
            if (!entry.Succeeded)
            {
                await _streams.Error.WriteLineAsync(DisplayText.Safe(entry.Error), cancellationToken);

                return 2;
            }

            return await RunInWorktreeAsync(entry.Worktree, session, arguments, cancellationToken);
        }
        finally
        {
            // The REPL is disposed and, if entered, the worktree has been left before advertising a resume command.
            if (session.ExitHint is { } hint)
            {
                try
                {
                    var stdout = _streams.Out;
                    stdout.WriteLine(hint);
                    stdout.Flush();
                }
                catch (IOException)
                {
                    // A closed terminal or broken pipe must not change the exit path.
                }
            }
        }
    }

    /// <summary>Runs the session in the entered <paramref name="worktree" />, then leaves it.</summary>
    private async Task<int> RunInWorktreeAsync(WorktreeSession worktree, SessionCommand session, SessionArguments arguments, CancellationToken cancellationToken)
    {
        // The session's failures are reported before the worktree is left, and leaving never changes the exit code.
        try
        {
            return await CommandFailures.RunAsync(
                () => StartSessionAsync(session, arguments, worktree.ProjectRoot, worktree.Name, cancellationToken),
                ex => SettingsFailure(ex, sessionStart: true),
                _streams.Error.WriteLine);
        }
        finally
        {
            await worktree.LeaveAsync(_streams.Error);
        }
    }

    /// <summary>
    ///     Loads the settings from the session's project root (the worktree's when there is one, named
    ///     <paramref name="worktreeName" />), applies their <c>logging</c> section to the operator log, and runs the session. Everything runs in the log scope of one
    ///     <see cref="SessionLogContext" />, which buffers what is logged before the REPL binds it to the first session.
    /// </summary>
    private async Task<int> StartSessionAsync(SessionCommand session, SessionArguments arguments, string sessionRoot, string? worktreeName, CancellationToken cancellationToken)
    {
        using var logContext = new SessionLogContext();
        using var logScope = _logger.BeginScope(logContext);
        var profileName = arguments.ProfileName;
        var cliOverrides = new Settings(string.IsNullOrEmpty(profileName) ? null : profileName, Effort: arguments.Effort);

        UserSettingsFile.Seed(_streams.Error);
        var settings = LoadSettings(sessionRoot, cliOverrides);

        // Profiles are data in the settings files only: a user file without them, and no other layer with any, runs nothing.
        if (settings.Profiles is not { Count: > 0 })
        {
            await _streams.Error.WriteLineAsync(StartProfileChooser.NoProfilesError(SettingsLoader.ResolveUserConfigPath()), cancellationToken);

            return 2;
        }

        Profile? resolvedProfile = null;
        if (!string.IsNullOrEmpty(profileName))
        {
            // Use the settings name, so errors and CliRequest.ProfileName name the profile as configured.
            profileName = ProfileResolver.CanonicalProfileName(settings, profileName);
            if (ProfileResolver.Find(settings, profileName) is { IsSub: true })
            {
                await _streams.Error.WriteLineAsync(ProfileResolver.SubProfileRefusal(profileName), cancellationToken);

                return 2;
            }

            resolvedProfile = ProfileResolver.ResolveProfile(settings, profileName);
        }

        var additionalDirs = AdditionalDirectoryPaths.Deduplicate(arguments.AdditionalDirectories, sessionRoot);
        var request = new CliRequest(
            sessionRoot,
            settings,
            resolvedProfile,
            string.IsNullOrEmpty(profileName) ? null : profileName,
            arguments.Resume,
            string.IsNullOrWhiteSpace(arguments.ResumeId) ? null : arguments.ResumeId,
            arguments.Prompt,
            arguments.Mode,
            logContext,
            arguments.OutputFormat,
            worktreeName,
            additionalDirs.Count > 0 ? additionalDirs : null);

        return await session.RunAsync(request, cancellationToken);
    }

    /// <summary>
    ///     Loads the settings of <paramref name="projectRoot" /> and applies their <c>logging</c> section to the operator log,
    ///     as the session action and the profile listing do (no other command does): a <c>logging.file</c> that cannot be
    ///     used prints one warning and writes no log file, and an existing file that others can read prints one warning
    ///     and is used as it is.
    /// </summary>
    private Settings LoadSettings(string projectRoot, Settings? cliOverrides)
    {
        var settings = _settingsLoader.Load(projectRoot, cliOverrides);
        if (_fileLog.Configure(settings.Logging, out var warning) is { } problem)
        {
            _streams.Error.WriteLine(DisplayText.Safe($"warning: logging.file '{settings.Logging?.File}': {problem}; not writing a log file"));
        }
        else if (warning is not null)
        {
            _streams.Error.WriteLine(DisplayText.Safe($"warning: logging.file '{_fileLog.FilePath}': {warning}"));
        }

        return settings;
    }

    private Task<int> ListProfilesAsync(CancellationToken cancellationToken)
    {
        return CommandFailures.RunAsync(
            async () =>
            {
                await ExecuteListProfilesAsync(cancellationToken);
                return 0;
            },
            ex => SettingsFailure(ex, sessionStart: false),
            _streams.Error.WriteLine);
    }

    private async Task ExecuteListProfilesAsync(CancellationToken cancellationToken)
    {
        var projectRoot = await _projectRoots.ResolveProjectRootAsync(null, cancellationToken);
        UserSettingsFile.Seed(_streams.Error);
        var settings = LoadSettings(projectRoot, null);
        PrintProfiles(settings, _streams.Out, SettingsLoader.ResolveUserConfigPath());
    }

    /// <summary>
    ///     The exit code 2 line of a settings error: an invalid settings file or an unset <c>${VAR}</c>, and, when a
    ///     session starts, an unknown profile or an unknown or unreadable prompt variant (a config error, caught
    ///     here because System.CommandLine would otherwise report it as an unhandled exception with exit code 1). Null for
    ///     anything else.
    /// </summary>
    private static ExitFailure? SettingsFailure(Exception ex, bool sessionStart)
    {
        return ex switch
        {
            SettingsValidationException or UnsetEnvironmentVariableException => new ExitFailure(2, ex.Message),
            KeyNotFoundException when sessionStart => new ExitFailure(2, ex.Message),
            PromptException when sessionStart => new ExitFailure(2, DisplayText.Safe(ex.Message)),
            _ => null
        };
    }

    /// <summary>
    ///     Parses the command-line arguments and invokes the appropriate action with <paramref name="cancellationToken" />.
    ///     If there are parse errors (e.g. unrecognized options), writes them to stderr and returns exit code 2.
    /// </summary>
    /// <remarks>
    ///     System.CommandLine's process-termination handler (SIGINT and SIGTERM cancel the action token, and the invocation
    ///     is abandoned 2 s later) runs only for <c>login</c> and <c>logout</c>, whose Ctrl+C relies on it. Everywhere else
    ///     it is off (<see cref="InvocationConfiguration.ProcessTerminationTimeout" /> null): a session handles Ctrl+C
    ///     itself (the first cancels the turn, a second exits 1), and SIGTERM and SIGHUP still end the process by the
    ///     signal.
    /// </remarks>
    private Task<int> ParseAndInvokeAsync(RootCommand rootCommand, string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rootCommand);
        var parseResult = rootCommand.Parse(args);
        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                _streams.Error.WriteLine(error.Message);
            }

            return Task.FromResult(2);
        }

        return parseResult.InvokeAsync(InvocationConfigurationFor(parseResult), cancellationToken);
    }

    /// <summary>
    ///     The invocation configuration of <paramref name="parseResult" />: System.CommandLine's default (its
    ///     process-termination handler on, with the default timeout) for <c>login</c>, <c>logout</c> and their subcommands;
    ///     for every other command the same with <see cref="InvocationConfiguration.ProcessTerminationTimeout" /> null.
    /// </summary>
    private static InvocationConfiguration InvocationConfigurationFor(ParseResult parseResult)
    {
        return UsesTerminationHandler(parseResult)
            ? new InvocationConfiguration()
            : new InvocationConfiguration { ProcessTerminationTimeout = null };
    }

    /// <summary>Whether the invoked command is <c>login</c> or <c>logout</c>, or one of their subcommands.</summary>
    private static bool UsesTerminationHandler(ParseResult parseResult)
    {
        for (var result = parseResult.CommandResult; result.Parent is CommandResult parent; result = parent)
        {
            if (parent.Command is RootCommand)
            {
                return result.Command.Name is LoginCommand.LoginName or LoginCommand.LogoutName;
            }
        }

        return false;
    }

    /// <summary>
    ///     The listing of the merged profiles; with none, a note and the hint of the start error, which names
    ///     <paramref name="userSettingsPath" />.
    /// </summary>
    private static void PrintProfiles(Settings settings, TextWriter stdout, string userSettingsPath)
    {
        stdout.WriteLine("Available model profiles:");
        if (settings.Profiles == null || settings.Profiles.Count == 0)
        {
            stdout.WriteLine("  (No profiles configured)");
            stdout.WriteLine(StartProfileChooser.NoProfilesError(userSettingsPath)["error: ".Length..]);
            return;
        }

        foreach (var profile in settings.Profiles)
        {
            PrintProfile(ProfileResolver.WithProviderDefaults(settings, profile), stdout);
        }
    }

    /// <summary>
    ///     One profile of the listing, with its provider's defaults filled in and no <c>${VAR}</c> expanded: its name, then a
    ///     line for each value it sets. A value the profile does not set (null) gets no line rather than a label with nothing
    ///     after it.
    /// </summary>
    private static void PrintProfile(Profile profile, TextWriter stdout)
    {
        WriteLabelled(stdout, $"  - {profile.Name}:");
        WriteLabelled(stdout, $"      Type: {profile.Type}");
        WriteLabelled(stdout, $"      Provider: {profile.Provider}");

        if (profile.Model is { } model)
        {
            WriteLabelled(stdout, $"      Model: {model}");
        }

        if (profile.EffortOptions is { Count: > 0 } options)
        {
            WriteLabelled(stdout, $"      Effort: {string.Join('|', options)}");
        }

        if (profile.Cost is { } cost)
        {
            WriteLabelled(stdout, $"      Cost: {cost}");
        }

        if (profile.Description is { } description)
        {
            WriteLabelled(stdout, $"      Description: {DisplayText.OneLine(description)}");
        }

        PrintEndpoint(profile, stdout);

        if (profile.Protocol is { } protocol)
        {
            WriteLabelled(stdout, $"      Protocol: {protocol}");
        }

        // The Sampling line names only the members the profile sets, and is left out when it sets none.
        if (profile.Sampling is { } sampling && SamplingMembers(sampling) is { Count: > 0 } samplingMembers)
        {
            stdout.WriteLine($"      Sampling: {string.Join(", ", samplingMembers)}");
        }

        PrintRunSettings(profile, stdout);
    }

    /// <summary>The endpoint lines of a profile: its endpoint, its API key (redacted) and the sign-in it needs.</summary>
    private static void PrintEndpoint(Profile profile, TextWriter stdout)
    {
        if (profile.Endpoint is { } endpoint)
        {
            WriteLabelled(stdout, $"      Endpoint: {endpoint}");
        }

        // A profile with no key, such as every chatgpt profile, gets no line either.
        if (profile.ApiKey is { } apiKey)
        {
            WriteLabelled(stdout, $"      API Key: {RedactSecret(apiKey)}");
        }

        // The listing reads no credentials: the line says what the profile needs, not whether it is there.
        if (profile.Auth == ProviderDefinition.ChatGptAuth)
        {
            stdout.WriteLine("      Needs: codeninja login chatgpt");
        }
    }

    /// <summary>The sampling members <paramref name="sampling" /> sets, as <c>Name=value</c>.</summary>
    private static List<string> SamplingMembers(SamplingSettings sampling)
    {
        var samplingMembers = new List<string>();
        if (sampling.Temperature is double temperature)
        {
            samplingMembers.Add($"Temperature={temperature}");
        }

        if (sampling.TopP is double topP)
        {
            samplingMembers.Add($"TopP={topP}");
        }

        if (sampling.TopK is int topK)
        {
            samplingMembers.Add($"TopK={topK}");
        }

        return samplingMembers;
    }

    /// <summary>
    ///     The lines of a profile's prompt variant, edit format, context window, loop limit and extras (secret-bearing values
    ///     redacted).
    /// </summary>
    private static void PrintRunSettings(Profile profile, TextWriter stdout)
    {
        if (profile.PromptVariant is { } promptVariant)
        {
            WriteLabelled(stdout, $"      Prompt Variant: {promptVariant}");
        }

        if (profile.EditFormat is { } editFormat)
        {
            WriteLabelled(stdout, $"      Edit Format: {editFormat}");
        }

        if (profile.ContextWindow is int contextWindow)
        {
            stdout.WriteLine($"      Context Window: {contextWindow.ToString(CultureInfo.InvariantCulture)}");
        }

        if (profile.LoopLimit is int loopLimit)
        {
            stdout.WriteLine($"      Loop Limit: {loopLimit.ToString(CultureInfo.InvariantCulture)}");
        }

        if (profile.Extras != null && profile.Extras.Count > 0)
        {
            var extras = string.Join(", ", profile.Extras.Select(extra => $"{extra.Key}={FormatProfileValue(extra.Key, extra.Value)}"));
            WriteLabelled(stdout, $"      Extras: {extras}");
        }
    }

    /// <summary>
    ///     Prints a line that interpolates settings strings (names, ids, endpoints, extras after redaction) through
    ///     <see cref="DisplayText.Safe" />. The literal parts are printable ASCII without line endings, so labelling the
    ///     whole line equals labelling each value. The Sampling line is not labelled: it holds no settings text, only
    ///     numbers the current culture formats, and some cultures, such as he, ar and fa, put a format mark (for example
    ///     U+200E, U+200F or U+061C) in a negative sign, which Safe would print as '_' and so change an ordinary value. The
    ///     Context Window and Loop Limit lines hold only a positive integer, formatted with the invariant culture, and the
    ///     Needs line is a literal.
    /// </summary>
    private static void WriteLabelled(TextWriter stdout, string line)
    {
        stdout.WriteLine(DisplayText.Safe(line));
    }

    /// <summary>
    ///     Whether a profile value stored under <paramref name="key" /> may hold a secret: <c>header:*</c> keys become HTTP
    ///     headers, and any key naming a key, secret, token, password, auth, credential, cookie or signature is treated as one.
    /// </summary>
    private static bool IsSecretKey(string key)
    {
        return key.StartsWith("header:", StringComparison.OrdinalIgnoreCase)
               || _secretKeyFragments.Any(fragment => key.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Masks a secret string for display: null stays empty, a value that is exactly one <c>${NAME}</c> reference, with
    ///     nothing before or after it, not even a line ending, is shown unchanged (it names a variable and holds no
    ///     secret), anything else prints <see cref="_RedactedPlaceholder" />.
    /// </summary>
    private static string RedactSecret(string? value)
    {
        if (value == null)
        {
            return string.Empty;
        }

        return PureEnvReference().IsMatch(value) ? value : _RedactedPlaceholder;
    }

    [GeneratedRegex(@"^\$\{[A-Za-z_][A-Za-z0-9_]*\}\z")]
    private static partial Regex PureEnvReference();

    /// <summary>
    ///     Renders a profile extra value for listing, redacting it when <paramref name="key" /> is secret-bearing or when
    ///     it is an <c>extras.headers</c> map (whose entries all become HTTP headers). JSON objects and arrays are rendered
    ///     recursively, applying the same rule to each property.
    /// </summary>
    private static string FormatProfileValue(string key, JsonElement value)
    {
        if (string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase))
        {
            return FormatHeadersExtra(value);
        }

        if (IsSecretKey(key))
        {
            return RedactProfileValue(value);
        }

        return FormatJsonElement(value);
    }

    private static string FormatHeadersExtra(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return RedactProfileValue(value);
        }

        return "{" + string.Join(", ", value.EnumerateObject()
            .Select(property => $"{property.Name}={RedactProfileValue(property.Value)}")) + "}";
    }

    private static string RedactProfileValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => RedactSecret(value.GetString()),
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => _RedactedPlaceholder
        };
    }

    private static string FormatJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return "{" + string.Join(", ", element.EnumerateObject()
                    .Select(property => $"{property.Name}={FormatProfileValue(property.Name, property.Value)}")) + "}";
            case JsonValueKind.Array:
                return "[" + string.Join(", ", element.EnumerateArray().Select(FormatJsonElement)) + "]";
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return string.Empty;
            default:
                return element.ToString();
        }
    }

    /// <summary>The root command's session arguments, read and checked before a worktree is entered.</summary>
    private sealed record SessionArguments(
        string? ProfileName,
        string? Effort,
        bool Resume,
        string? ResumeId,
        string? Prompt,
        AgentMode? Mode,
        OutputFormat OutputFormat,
        string? WorktreeName,
        IReadOnlyList<string> AdditionalDirectories);

    /// <summary>The root command's options, and the checks of their values that need nothing but the arguments.</summary>
    private sealed class RootOptions
    {
        public Option<string?> ProfileOption { get; } = new("--profile")
        {
            Description = "Model profile to use"
        };

        public Option<string?> EffortOption { get; } = new("--effort")
        {
            Description = "Reasoning effort level for this invocation (see profiles list)"
        };

        public Option<bool> ListProfilesOption { get; } = new("--list-profiles")
        {
            Description = "List available model profiles"
        };

        public Option<string?> ResumeOption { get; } = new("--resume")
        {
            Description = "Resume a saved session (the latest one for this project when no id is given)",
            Arity = ArgumentArity.ZeroOrOne
        };

        public Option<string?> PromptOption { get; } = new("--prompt", "-p")
        {
            Description = "Prompt to execute in one-shot mode"
        };

        public Option<string?> ModeOption { get; } = new("--mode")
        {
            Description = "Mode: ask, plan or edit (default: ask)"
        };

        public Option<string?> OutputFormatOption { get; } = new("--output-format")
        {
            Description = "One-shot stdout: text (the final answer) or jsonl (one JSON event per line; default: text)"
        };

        public Option<string?> WorktreeOption { get; } = new("--worktree", "-w")
        {
            Description = "Run the session in a git worktree of this repository, creating it when needed"
        };

        public Option<string[]> AddDirOption { get; } = new("--add-dir")
        {
            Description = "Add an additional working directory to the session; repeat for more",
            HelpName = "dir"
        };

        /// <summary>Adds the options to <paramref name="rootCommand" />, in the order its help lists them.</summary>
        public void AddTo(RootCommand rootCommand)
        {
            rootCommand.Add(ProfileOption);
            rootCommand.Add(EffortOption);
            rootCommand.Add(ListProfilesOption);
            rootCommand.Add(ResumeOption);
            rootCommand.Add(PromptOption);
            rootCommand.Add(ModeOption);
            rootCommand.Add(OutputFormatOption);
            rootCommand.Add(WorktreeOption);
            rootCommand.Add(AddDirOption);
        }

        /// <summary>
        ///     Reads the session arguments; false, with the exit code 2 line, for an empty prompt, an unknown mode or output
        ///     format, an invalid worktree name, or a missing/invalid <c>--add-dir</c> directory, checked in that order.
        /// </summary>
        public bool TryRead(ParseResult parseResult, [NotNullWhen(true)] out SessionArguments? arguments, [NotNullWhen(false)] out string? error)
        {
            arguments = null;
            var resume = parseResult.GetResult(ResumeOption) != null;
            var resumeId = resume ? parseResult.GetValue(ResumeOption) : null;

            if (!TryReadPrompt(parseResult, out var prompt, out error)
                || !TryReadMode(parseResult, out var mode, out error)
                || !TryReadOutputFormat(parseResult, out var outputFormat, out error)
                || !TryReadWorktreeName(parseResult, out var worktreeName, out error)
                || !TryReadAdditionalDirectories(parseResult, out var additionalDirs, out error))
            {
                return false;
            }

            var effort = parseResult.GetValue(EffortOption);
            if (effort is not null && (string.IsNullOrWhiteSpace(effort) || effort.Contains('|')))
            {
                error = "--effort requires one nonblank reasoning level.";
                return false;
            }

            arguments = new SessionArguments(
                parseResult.GetValue(ProfileOption),
                effort,
                resume,
                resumeId,
                prompt,
                mode,
                outputFormat,
                worktreeName,
                additionalDirs);

            return true;
        }

        private bool TryReadPrompt(ParseResult parseResult, out string? prompt, [NotNullWhen(false)] out string? error)
        {
            var promptSpecified = parseResult.GetResult(PromptOption) != null;
            prompt = promptSpecified ? parseResult.GetValue(PromptOption) : null;
            if (promptSpecified && string.IsNullOrWhiteSpace(prompt))
            {
                error = "Prompt cannot be empty.";

                return false;
            }

            error = null;

            return true;
        }

        private bool TryReadMode(ParseResult parseResult, out AgentMode? mode, [NotNullWhen(false)] out string? error)
        {
            mode = null;
            error = null;
            if (parseResult.GetResult(ModeOption) == null)
            {
                return true;
            }

            var modeText = parseResult.GetValue(ModeOption);
            if (!AgentModes.TryParse(modeText, out var parsedMode))
            {
                error = $"Unknown mode '{DisplayText.Safe(modeText ?? string.Empty)}'; must be ask, plan or edit";

                return false;
            }

            mode = parsedMode;

            return true;
        }

        private bool TryReadOutputFormat(ParseResult parseResult, out OutputFormat outputFormat, [NotNullWhen(false)] out string? error)
        {
            outputFormat = OutputFormat.Text;
            error = null;
            if (parseResult.GetResult(OutputFormatOption) == null)
            {
                return true;
            }

            var formatText = parseResult.GetValue(OutputFormatOption);
            switch (formatText?.Trim().ToLowerInvariant())
            {
                case "text":
                    return true;
                case "jsonl":
                    outputFormat = OutputFormat.Jsonl;

                    return true;
                default:
                    error = $"Unknown output format '{DisplayText.Safe(formatText ?? string.Empty)}'; must be text or jsonl";

                    return false;
            }
        }

        private bool TryReadWorktreeName(ParseResult parseResult, out string? worktreeName, [NotNullWhen(false)] out string? error)
        {
            worktreeName = parseResult.GetResult(WorktreeOption) != null ? parseResult.GetValue(WorktreeOption) ?? string.Empty : null;
            if (worktreeName != null && !WorktreeSession.IsValidName(worktreeName))
            {
                error = WorktreeSession.InvalidNameLine(worktreeName);

                return false;
            }

            error = null;

            return true;
        }

        private bool TryReadAdditionalDirectories(ParseResult parseResult, out IReadOnlyList<string> directories, [NotNullWhen(false)] out string? error)
        {
            directories = [];
            error = null;
            var rawDirs = parseResult.GetValue(AddDirOption);
            if (rawDirs is not { Length: > 0 })
            {
                return true;
            }

            var envRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
            var baseDir = !string.IsNullOrEmpty(envRoot) ? envRoot : Directory.GetCurrentDirectory();
            var resolved = new List<string>(rawDirs.Length);
            foreach (var raw in rawDirs)
            {
                if (!AdditionalDirectoryPaths.TryResolveExisting(raw, baseDir, null, out var fullPath, out error))
                {
                    return false;
                }

                resolved.Add(fullPath);
            }

            directories = AdditionalDirectoryPaths.Deduplicate(resolved);

            return true;
        }
    }
}
