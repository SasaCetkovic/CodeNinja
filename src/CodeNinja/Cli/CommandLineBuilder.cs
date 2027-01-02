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
    IReadOnlyList<string>? AdditionalDirectories = null,
    string? MovedFrom = null,
    string? SystemPrompt = null);

internal sealed partial class CommandLineBuilder
{
    private readonly CommandScopes _scopes;
    private readonly IStandardStreams _streams;
    private readonly ProjectRootResolver _projectRoots;
    private readonly SettingsLoader _settingsLoader;
    private readonly FileLogOptions _fileLog;
    private readonly ILogger<CommandLineBuilder> _logger;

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

    public Task<int> InvokeAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args is ["--isolation-worker", ..])
        {
            if (!ExecutionIsolation.IsIsolated)
            {
                _streams.Error.WriteLine("Docker worker verification failed; refusing local execution.");
                return Task.FromResult(2);
            }

            args = args[1..];
        }

        return ParseAndInvokeAsync(BuildRootCommand(), args, cancellationToken);
    }

    public RootCommand BuildRootCommand()
    {
        var rootCommand = new RootCommand("CodeNinja CLI coding agent for .NET 11");
        var options = new RootOptions();
        options.AddTo(rootCommand);

        rootCommand.Add(BuildAcpCommand());
        rootCommand.Add(BuildTrustCommand());
        rootCommand.Add(BuildSessionCommand());
        rootCommand.Add(HerdrAppCommand.Create(_streams, _projectRoots));
        rootCommand.Add(BuildProfilesCommand());
        rootCommand.Add(BuildProvidersCommand());
        rootCommand.Add(IsolatedCommand.Create(_streams));
        rootCommand.Add(PromptCommand.Create(_scopes));
        rootCommand.Add(McpCommand.Create(_scopes));

        var (loginCommand, logoutCommand) = LoginCommand.Create(_scopes);

        rootCommand.Add(loginCommand);
        rootCommand.Add(logoutCommand);

        rootCommand.Add(TmuxPaneCommand.Create(_streams));
        rootCommand.Add(TmuxChatCommand.Create(_streams));
        rootCommand.Add(TmuxStatusCommand.Create(_streams));
        rootCommand.Add(InteractiveRelayCommand.Create(_streams));

        rootCommand.SetAction((parseResult, cancellationToken) => _scopes.RunAsync<SessionCommand>(session => CommandFailures.RunAsync(
            () => RunRootAsync(parseResult, options, session, cancellationToken),
            ex => SettingsFailure(ex, sessionStart: true),
            _streams.Error.WriteLine)));

        return rootCommand;
    }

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

    private async Task<int> RunRootAsync(ParseResult parseResult, RootOptions options, SessionCommand session, CancellationToken cancellationToken)
    {
        var trustProject = parseResult.GetValue(options.TrustProject);
        var trustWorktree = parseResult.GetValue(options.TrustWorktree);
        var restricted = parseResult.GetValue(options.Restricted);
        if (restricted && (trustProject || trustWorktree) || trustWorktree && parseResult.GetResult(options.WorktreeOption) is null)
        {
            _streams.Error.WriteLine("--restricted conflicts with trust flags; --trust-worktree requires --worktree.");
            return 2;
        }

        if (parseResult.GetValue(options.ListProfilesOption))
        {
            if (parseResult.GetResult(options.SystemPromptOption) is not null)
            {
                _streams.Error.WriteLine("--system-prompt cannot be used with --list-profiles.");
                return 2;
            }

            await ExecuteListProfilesAsync(cancellationToken, trustProject, restricted);

            return 0;
        }

        // Invalid arguments must not create a worktree.
        if (!options.TryRead(parseResult, out var arguments, out var error))
        {
            await _streams.Error.WriteLineAsync(error, cancellationToken);

            return 2;
        }

        if (!SessionCommand.CheckOneShotPrompt(arguments.Prompt, arguments.SystemPrompt, arguments.OutputFormat == OutputFormat.Jsonl, _streams))
        {
            return 2;
        }

        var projectRoot = await _projectRoots.ResolveProjectRootAsync(null, cancellationToken);
        try
        {
            var interactive = arguments.Prompt is null && arguments.OutputFormat != OutputFormat.Jsonl;
            var trusted = trustProject;
            if (!trustProject && !restricted)
            {
                (trusted, trustProject) = await ResolveTrustAsync(projectRoot, interactive, cancellationToken);
            }

            foreach (var directory in AdditionalDirectoryPaths.Deduplicate(arguments.AdditionalDirectories, projectRoot))
            {
                if (!trusted || !ProjectTrust.IsGranted(directory))
                {
                    _streams.Error.WriteLine($"--add-dir requires a trusted project and separate trust (trust grant) for {DisplayText.OneLine(directory)}.");
                    return 2;
                }
            }

            if (arguments.WorktreeName == null)
            {
                return await StartSessionAsync(session, arguments, projectRoot, null, trusted, cancellationToken);
            }

            if (!trusted)
            {
                _streams.Error.WriteLine("--worktree requires trust for the source project before running Git.");
                return 2;
            }

            var entry = await WorktreeSession.EnterAsync(projectRoot, arguments.WorktreeName, _projectRoots, _streams.Error, cancellationToken,
                target => trustWorktree || ProjectTrust.IsGranted(target));
            if (!entry.Succeeded)
            {
                await _streams.Error.WriteLineAsync(DisplayText.Safe(entry.Error), cancellationToken);

                return 2;
            }

            return await RunInWorktreeAsync(entry.Worktree, session, arguments, cancellationToken);
        }
        finally
        {
            // Wait for REPL and worktree cleanup so the resume hint is the last line.
            // An isolated session's state dies with its worker. Never suggest resuming it locally.
            if (!ExecutionIsolation.IsIsolated && session.ExitHint is { } hint)
            {
                try
                {
                    var stdout = _streams.Out;
                    ResumeHint.WriteTrustReminder(stdout, trustProject, trustWorktree);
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

    private async Task<int> RunInWorktreeAsync(WorktreeSession worktree, SessionCommand session, SessionArguments arguments, CancellationToken cancellationToken)
    {
        // Worktree cleanup must not mask a session failure or change its exit code.
        try
        {
            return await CommandFailures.RunAsync(
                () => StartSessionAsync(session, arguments, worktree.ProjectRoot, worktree.Name, trusted: true, cancellationToken),
                ex => SettingsFailure(ex, sessionStart: true),
                _streams.Error.WriteLine);
        }
        finally
        {
            await worktree.LeaveAsync(_streams.Error);
        }
    }

    private async Task<int> StartSessionAsync(SessionCommand session, SessionArguments arguments, string sessionRoot, string? worktreeName, bool trusted, CancellationToken cancellationToken)
    {
        // Buffer startup diagnostics until the REPL binds the first session.
        using var logContext = new SessionLogContext();
        using var logScope = _logger.BeginScope(logContext);
        var profileName = arguments.ProfileName;
        var cliOverrides = new Settings(string.IsNullOrEmpty(profileName) ? null : profileName, Effort: arguments.Effort,
            Harness: arguments.Harness is { } preset ? new HarnessSettings(preset) : null);

        var settings = LoadSettings(sessionRoot, cliOverrides, trusted);
        HarnessPolicy.Resolve(settings, arguments.Mode ?? AgentMode.Ask);

        // Shipped profiles seed new settings files only; an empty configuration has no fallback.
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
            additionalDirs.Count > 0 ? additionalDirs : null,
            arguments.MovedFrom,
            arguments.SystemPrompt);

        return await session.RunAsync(request, cancellationToken);
    }

    private Settings LoadSettings(string projectRoot, Settings? cliOverrides, bool trusted, TextWriter? diagnostics = null)
    {
        if (!trusted)
        {
            ProjectTrust.CheckRestrictedStorage(projectRoot);
        }

        diagnostics ??= _streams.Error;
        UserSettingsFile.Seed(diagnostics);
        var settings = trusted ? _settingsLoader.Load(projectRoot, cliOverrides, stderr: diagnostics) : _settingsLoader.LoadRestricted(cliOverrides);
        if (_fileLog.Configure(settings.Logging, out var warning) is { } problem)
        {
            diagnostics.WriteLine(DisplayText.Safe($"warning: logging.file '{settings.Logging?.File}': {problem}; not writing a log file"));
        }
        else if (warning is not null)
        {
            diagnostics.WriteLine(DisplayText.Safe($"warning: logging.file '{_fileLog.FilePath}': {warning}"));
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

    private async Task ExecuteListProfilesAsync(CancellationToken cancellationToken, bool trustProject = false, bool restricted = false)
    {
        var projectRoot = await _projectRoots.ResolveProjectRootAsync(null, cancellationToken);
        var trusted = trustProject || !restricted && ProjectTrust.IsGranted(projectRoot);
        var settings = LoadSettings(projectRoot, null, trusted);
        PrintProfiles(settings, _streams.Out, SettingsLoader.ResolveUserConfigPath());
    }

    // System.CommandLine would otherwise report configuration errors as unhandled exceptions and exit 1 instead of 2.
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

    private Task<int> ParseAndInvokeAsync(RootCommand rootCommand, string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rootCommand);
        // Never allow an @file in the checkout to supply its own trust or isolation flags.
        var parseResult = rootCommand.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        if (parseResult.Errors.Count > 0)
        {
            // An unsupported subcommand can report both the unknown option and its literal value.
            if (parseResult.UnmatchedTokens.Any(token => token == "--system-prompt" ||
                    token.StartsWith("--system-prompt=", StringComparison.Ordinal) || token.StartsWith("--system-prompt:", StringComparison.Ordinal)))
            {
                _streams.Error.WriteLine("--system-prompt is only supported for one-shot sessions.");
                return Task.FromResult(2);
            }

            foreach (var error in parseResult.Errors)
            {
                _streams.Error.WriteLine(error.Message);
            }

            return Task.FromResult(2);
        }

        // Root options before a subcommand parse successfully but are not inherited by its handler.
        // Never silently ignore a requested restriction (or trust a different command by accident).
        if (parseResult.CommandResult.Command is not RootCommand && parseResult.RootCommandResult.Children.OfType<OptionResult>()
                .Any(result => !result.Implicit && result.Option.Name is "--restricted" or "--trust-project" or "--trust-worktree"))
        {
            _streams.Error.WriteLine("Root trust flags cannot precede a subcommand. For Docker, place isolated first.");
            return Task.FromResult(2);
        }

        if (parseResult.CommandResult.Command is not RootCommand && parseResult.RootCommandResult.Children.OfType<OptionResult>()
                .Any(result => !result.Implicit && result.Option.Name == "--system-prompt"))
        {
            _streams.Error.WriteLine("--system-prompt is a one-shot session option; for Docker, place it after isolated.");
            return Task.FromResult(2);
        }

        return parseResult.InvokeAsync(InvocationConfigurationFor(parseResult), cancellationToken);
    }

    // Login, logout and session recovery rely on System.CommandLine for Ctrl+C. Its timeout would cut short
    // a session, where the first Ctrl+C cancels only the turn and the second exits.
    private static InvocationConfiguration InvocationConfigurationFor(ParseResult parseResult)
    {
        return UsesTerminationHandler(parseResult)
            ? new InvocationConfiguration()
            : new InvocationConfiguration { ProcessTerminationTimeout = null };
    }

    private static bool UsesTerminationHandler(ParseResult parseResult)
    {
        for (var result = parseResult.CommandResult; result.Parent is CommandResult parent; result = parent)
        {
            if (parent.Command is RootCommand)
            {
                return result.Command.Name is LoginCommand.LoginName or LoginCommand.LogoutName or "session" or "acp";
            }
        }

        return false;
    }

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

    // Leave ${VAR} references unexpanded so the listing cannot expose environment secrets.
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

        // DisplayText.Safe would replace direction marks in some cultures' negative signs with '_'.
        if (profile.Sampling is { } sampling && SamplingMembers(sampling) is { Count: > 0 } samplingMembers)
        {
            stdout.WriteLine($"      Sampling: {string.Join(", ", samplingMembers)}");
        }

        PrintRunSettings(profile, stdout);
    }

    private static void PrintEndpoint(Profile profile, TextWriter stdout)
    {
        if (profile.Endpoint is { } endpoint)
        {
            WriteLabelled(stdout, $"      Endpoint: {endpoint}");
        }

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

    // Labels are printable ASCII, so sanitizing the whole line leaves them intact.
    private static void WriteLabelled(TextWriter stdout, string line)
    {
        stdout.WriteLine(DisplayText.Safe(line));
    }

    // Both header:* and extras.headers become HTTP headers, which can carry credentials under arbitrary names.
    private static bool IsSecretKey(string key)
    {
        return key.StartsWith("header:", StringComparison.OrdinalIgnoreCase)
               || _secretKeyFragments.Any(fragment => key.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    // A bare ${NAME} reveals only a variable name. Any surrounding text could contain a secret.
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

    private sealed record SessionArguments(
        string? ProfileName,
        string? Effort,
        string? Harness,
        bool Resume,
        string? ResumeId,
        string? Prompt,
        AgentMode? Mode,
        OutputFormat OutputFormat,
        string? WorktreeName,
        IReadOnlyList<string> AdditionalDirectories,
        string? MovedFrom,
        string? SystemPrompt);

    internal static Option<string?> CreateSystemPromptOption() => new("--system-prompt")
    {
        Description = "Replace the system prompt with literal text for this one-shot run (-p or piped stdin)",
        HelpName = "text"
    };

    private sealed class RootOptions
    {
        public Option<bool> TrustProject { get; } = new("--trust-project")
        {
            Description = "Trust this project’s settings, instructions and programs for this run only"
        };

        public Option<bool> TrustWorktree { get; } = new("--trust-worktree")
        {
            Description = "Also trust the named --worktree target for this run only"
        };

        public Option<bool> Restricted { get; } = new("--restricted")
        {
            Description = "Ignore project configuration and disable execution, even for trusted projects"
        };

        public Option<string?> ProfileOption { get; } = new("--profile")
        {
            Description = "Model profile to use"
        };

        public Option<string?> EffortOption { get; } = new("--effort")
        {
            Description = "Reasoning effort level for this invocation (see profiles list)"
        };

        public Option<string?> HarnessOption { get; } = new("--harness")
        {
            Description = "Tool preset: standard, lean, minimal (trusted Docker only) or custom"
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

        public Option<string?> MovedFromOption { get; } = new("--moved-from")
        {
            Description = "With --resume <id>, copy the conversation from its former absolute project root to a new session here",
            HelpName = "old-root"
        };

        public Option<string?> PromptOption { get; } = new("--prompt", "-p")
        {
            Description = "Prompt to execute in one-shot mode"
        };

        public Option<string?> SystemPromptOption { get; } = CreateSystemPromptOption();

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

        // Registration order determines the order in --help.
        public void AddTo(RootCommand rootCommand)
        {
            rootCommand.Add(ProfileOption);
            rootCommand.Add(EffortOption);
            rootCommand.Add(HarnessOption);
            rootCommand.Add(ListProfilesOption);
            rootCommand.Add(ResumeOption);
            rootCommand.Add(MovedFromOption);
            rootCommand.Add(PromptOption);
            rootCommand.Add(SystemPromptOption);
            rootCommand.Add(ModeOption);
            rootCommand.Add(OutputFormatOption);
            rootCommand.Add(WorktreeOption);
            rootCommand.Add(AddDirOption);
            rootCommand.Add(TrustProject);
            rootCommand.Add(Restricted);
            rootCommand.Add(TrustWorktree);
        }

        public bool TryRead(ParseResult parseResult, [NotNullWhen(true)] out SessionArguments? arguments, [NotNullWhen(false)] out string? error)
        {
            arguments = null;
            var profileName = parseResult.GetValue(ProfileOption);
            if (parseResult.GetResult(ProfileOption) != null && string.IsNullOrWhiteSpace(profileName))
            {
                error = "--profile requires a nonblank profile name.";
                return false;
            }

            // Only a bare --resume selects the latest session, not an empty argument from a shell variable.
            var resume = parseResult.GetResult(ResumeOption);
            var resumeId = parseResult.GetValue(ResumeOption);
            if (resume is { Tokens.Count: > 0 } && string.IsNullOrWhiteSpace(resumeId))
            {
                error = "--resume needs a nonblank session ID. Omit the ID to resume the latest session.";
                return false;
            }

            if (!TryReadPrompt(parseResult, out var prompt, out error)
                || !TryReadMode(parseResult, out var mode, out error)
                || !TryReadOutputFormat(parseResult, out var outputFormat, out error)
                || !TryReadWorktreeName(parseResult, out var worktreeName, out error)
                || !TryReadAdditionalDirectories(parseResult, out var additionalDirs, out error))
            {
                return false;
            }

            var movedFrom = parseResult.GetValue(MovedFromOption);
            if (movedFrom != null && (!Guid.TryParse(resumeId, out _) || !Path.IsPathFullyQualified(movedFrom) || worktreeName != null))
            {
                error = "Run --resume <id> --moved-from <absolute-old-root> from the new project or worktree, without --worktree.";
                return false;
            }

            var effort = parseResult.GetValue(EffortOption);
            if (effort is not null && (string.IsNullOrWhiteSpace(effort) || effort.Contains('|')))
            {
                error = "--effort requires one nonblank reasoning level.";
                return false;
            }

            var harness = parseResult.GetValue(HarnessOption);
            if (harness is not null && !HarnessSettings.IsPreset(harness))
            {
                error = "Expected --harness standard|lean|minimal|custom.";
                return false;
            }

            arguments = new SessionArguments(
                profileName,
                effort,
                harness,
                resume != null,
                resumeId,
                prompt,
                mode,
                outputFormat,
                worktreeName,
                additionalDirs,
                movedFrom,
                parseResult.GetValue(SystemPromptOption));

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
