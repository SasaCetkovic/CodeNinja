using System.Collections;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>
///     What the root command was invoked with: the resolved project root (the worktree's with <c>--worktree</c>) and
///     settings, the explicit <c>--profile</c> (name and resolved profile), <c>--resume [&lt;id&gt;]</c>, <c>--prompt</c>,
///     the explicit <c>--mode</c> (null when not given) and <c>--output-format</c> (text when not given). The action's
///     cancellation token travels beside it.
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
    BufferedHookDiagnostics? DiagnosticsBuffer = null,
    OutputFormat OutputFormat = OutputFormat.Text);

/// <summary>
///     The <c>codeninja</c> command line: builds the command tree, parses the arguments and invokes the action. Each action
///     runs in its own scope (<see cref="CommandScopes" />): the root action on the <see cref="SessionCommand" /> it
///     resolves, the subcommands on their own command classes.
/// </summary>
internal sealed partial class CommandLineBuilder(CommandScopes scopes, IStandardStreams streams, ProjectRootResolver projectRoots)
{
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
        var rootCommand = new RootCommand("CodeNinja CLI coding agent for .NET 10");

        var profileOption = new Option<string?>("--profile")
        {
            Description = "Model profile to use"
        };

        rootCommand.Add(profileOption);

        var listProfilesOption = new Option<bool>("--list-profiles")
        {
            Description = "List available model profiles"
        };

        rootCommand.Add(listProfilesOption);

        var resumeOption = new Option<string?>("--resume")
        {
            Description = "Resume a saved session (the latest one for this project when no id is given)",
            Arity = ArgumentArity.ZeroOrOne
        };

        rootCommand.Add(resumeOption);

        var promptOption = new Option<string?>("--prompt", "-p")
        {
            Description = "Prompt to execute in one-shot mode"
        };

        rootCommand.Add(promptOption);

        var modeOption = new Option<string?>("--mode")
        {
            Description = "Mode: ask, plan or edit (default: ask)"
        };

        rootCommand.Add(modeOption);

        var outputFormatOption = new Option<string?>("--output-format")
        {
            Description = "One-shot stdout: text (the final answer) or jsonl (one JSON event per line; default: text)"
        };

        rootCommand.Add(outputFormatOption);

        var worktreeOption = new Option<string?>("--worktree", "-w")
        {
            Description = "Run the session in a git worktree of this repository, creating it when needed"
        };

        rootCommand.Add(worktreeOption);

        // Subcommand: profiles
        var profilesCommand = new Command("profiles", "List and manage model profiles");
        var listSubCommand = new Command("list", "List available model profiles");

        profilesCommand.SetAction((_, cancellationToken) => ListProfilesAsync(cancellationToken));
        listSubCommand.SetAction((_, cancellationToken) => ListProfilesAsync(cancellationToken));

        profilesCommand.Add(listSubCommand);
        rootCommand.Add(profilesCommand);

        // Subcommand: prompt (list, show, edit, reset). It loads no settings.
        rootCommand.Add(PromptCommand.Create(scopes));

        // Subcommand: mcp (list, add, remove). It seeds the user settings file like profiles list, and starts no session.
        rootCommand.Add(McpCommand.Create(scopes));

        // Subcommands: login (chatgpt, status) and logout (chatgpt). They load no settings.
        var (loginCommand, logoutCommand) = LoginCommand.Create(scopes);

        rootCommand.Add(loginCommand);
        rootCommand.Add(logoutCommand);

        // The session runs on the SessionCommand of the action's scope.
        rootCommand.SetAction((parseResult, cancellationToken) => scopes.RunAsync<SessionCommand>(session => CommandFailures.RunAsync(async () =>
        {
            var listProfiles = parseResult.GetValue(listProfilesOption);
            if (listProfiles)
            {
                await ExecuteListProfilesAsync(cancellationToken);

                return 0;
            }

            // The checks that need nothing but the arguments run before a worktree is entered.
            var resume = parseResult.GetResult(resumeOption) != null;
            var resumeId = resume ? parseResult.GetValue(resumeOption) : null;

            var promptSpecified = parseResult.GetResult(promptOption) != null;
            var prompt = promptSpecified ? parseResult.GetValue(promptOption) : null;
            if (promptSpecified && string.IsNullOrWhiteSpace(prompt))
            {
                await streams.Error.WriteLineAsync("Prompt cannot be empty.");

                return 2;
            }

            AgentMode? mode = null;
            if (parseResult.GetResult(modeOption) != null)
            {
                var modeText = parseResult.GetValue(modeOption);
                if (!AgentModes.TryParse(modeText, out var parsedMode))
                {
                    await streams.Error.WriteLineAsync($"Unknown mode '{DisplayText.Safe(modeText ?? string.Empty)}'; must be ask, plan or edit");

                    return 2;
                }

                mode = parsedMode;
            }

            var outputFormat = OutputFormat.Text;
            if (parseResult.GetResult(outputFormatOption) != null)
            {
                var formatText = parseResult.GetValue(outputFormatOption);
                switch (formatText?.Trim().ToLowerInvariant())
                {
                    case "text":
                        break;
                    case "jsonl":
                        outputFormat = OutputFormat.Jsonl;

                        break;
                    default:
                        await streams.Error.WriteLineAsync($"Unknown output format '{DisplayText.Safe(formatText ?? string.Empty)}'; must be text or jsonl");

                        return 2;
                }
            }

            var worktreeName = parseResult.GetResult(worktreeOption) != null ? parseResult.GetValue(worktreeOption) ?? string.Empty : null;
            if (worktreeName != null && !WorktreeSession.IsValidName(worktreeName))
            {
                await streams.Error.WriteLineAsync(WorktreeSession.InvalidNameLine(worktreeName));

                return 2;
            }

            var projectRoot = await projectRoots.ResolveProjectRootAsync(null, cancellationToken);
            if (worktreeName == null)
            {
                return await StartSessionAsync(projectRoot);
            }

            var entry = await WorktreeSession.EnterAsync(projectRoot, worktreeName, projectRoots, streams.Error, cancellationToken);
            if (!entry.Succeeded)
            {
                await streams.Error.WriteLineAsync(DisplayText.Safe(entry.Error));

                return 2;
            }

            var worktree = entry.Worktree;

            // The session's failures are reported before the worktree is left, and leaving never changes the exit code.
            try
            {
                return await CommandFailures.RunAsync(() => StartSessionAsync(worktree.ProjectRoot),
                    ex => SettingsFailure(ex, true), streams.Error.WriteLine);
            }
            finally
            {
                await worktree.LeaveAsync(streams.Error);
            }

            // Settings load from the session's project root: the worktree's when there is one.
            async Task<int> StartSessionAsync(string sessionRoot)
            {
                var profileName = parseResult.GetValue(profileOption);
                Settings? cliOverrides = null;
                if (!string.IsNullOrEmpty(profileName))
                {
                    cliOverrides = new Settings(profileName);
                }

                var diagnosticsBuffer = new BufferedHookDiagnostics();
                UserSettingsFile.Seed(streams.Error);
                var settings = SettingsLoader.Load(sessionRoot, cliOverrides, diagnostics: diagnosticsBuffer);

                Profile? resolvedProfile = null;
                if (!string.IsNullOrEmpty(profileName))
                {
                    // DW-160: use the settings key, so errors and CliRequest.ProfileName name the profile as configured.
                    profileName = ProfileResolver.CanonicalProfileName(settings, profileName);
                    resolvedProfile = ProfileResolver.ResolveProfile(settings, profileName);
                }

                return await session.RunAsync(new CliRequest(
                    sessionRoot,
                    settings,
                    resolvedProfile,
                    string.IsNullOrEmpty(profileName) ? null : profileName,
                    resume,
                    string.IsNullOrWhiteSpace(resumeId) ? null : resumeId,
                    prompt,
                    mode,
                    diagnosticsBuffer,
                    outputFormat), cancellationToken);
            }
        }, ex => SettingsFailure(ex, true), streams.Error.WriteLine)));

        return rootCommand;
    }

    private Task<int> ListProfilesAsync(CancellationToken cancellationToken)
    {
        return CommandFailures.RunAsync(async () =>
        {
            await ExecuteListProfilesAsync(cancellationToken);
            return 0;
        }, ex => SettingsFailure(ex, false), streams.Error.WriteLine);
    }

    private async Task ExecuteListProfilesAsync(CancellationToken cancellationToken)
    {
        var projectRoot = await projectRoots.ResolveProjectRootAsync(null, cancellationToken);
        UserSettingsFile.Seed(streams.Error);
        var settings = SettingsLoader.Load(projectRoot);
        PrintProfiles(settings, streams.Out);
    }

    /// <summary>
    ///     The exit code 2 line of a settings error: an invalid settings file or an unset <c>${VAR}</c>, and, when a
    ///     session starts, an unknown profile or an unknown or unreadable prompt variant (a config error, AD-14, caught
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
                streams.Error.WriteLine(error.Message);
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

    private static void PrintProfiles(Settings settings, TextWriter stdout)
    {
        stdout.WriteLine("Available model profiles:");
        if (settings.Profiles == null || settings.Profiles.Count == 0)
        {
            stdout.WriteLine("  (No profiles configured)");
            return;
        }

        // Group by model id or name to avoid duplicate alias lines in summary
        var seenModelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, profile) in settings.Profiles)
        {
            var key = profile.ModelId ?? name;

            if (!seenModelIds.Add(key))
            {
                continue;
            }

            WriteLabelled($"  - {name}:");

            // A value the profile does not set (null) gets no line rather than a label with nothing after it.
            if (profile.ModelId is { } modelId)
            {
                WriteLabelled($"      Model ID: {modelId}");
            }

            if (profile.Provider?.Endpoint is { } endpoint)
            {
                WriteLabelled($"      Provider Endpoint: {endpoint}");
            }

            // The same holds for a profile with no key, such as every chatgpt-auth profile.
            if ((profile.Provider?.ApiKey ?? profile.ApiKey) is string apiKey)
            {
                WriteLabelled($"      Provider ApiKey: {RedactSecret(apiKey)}");
            }

            if (profile.Provider?.Auth is { } auth)
            {
                WriteLabelled($"      Provider Auth: {auth}");

                // The listing reads no credentials: the line says what the profile needs, not whether it is there.
                if (auth == ProviderSettings.ChatGptAuth)
                {
                    stdout.WriteLine("      Needs: codeninja login chatgpt");
                }
            }

            if (profile.Protocol is { } protocol)
            {
                WriteLabelled($"      Protocol: {protocol}");
            }

            // The Sampling line names only the members the profile sets, and is left out when it sets none.
            if (profile.Sampling is { } sampling)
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

                if (samplingMembers.Count > 0)
                {
                    stdout.WriteLine($"      Sampling: {string.Join(", ", samplingMembers)}");
                }
            }

            if (profile.ReasoningEffort is { } reasoningEffort)
            {
                WriteLabelled($"      Reasoning Effort: {reasoningEffort}");
            }

            if (profile.PromptVariant is { } promptVariant)
            {
                WriteLabelled($"      Prompt Variant: {promptVariant}");
            }

            if (profile.EditFormat is { } editFormat)
            {
                WriteLabelled($"      Edit Format: {editFormat}");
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
                var extrasStr = string.Join(", ", profile.Extras.Select(kvp => $"{kvp.Key}={FormatProfileValue(kvp.Key, kvp.Value)}"));
                WriteLabelled($"      Extras: {extrasStr}");
            }
        }

        // Prints a line that interpolates settings strings (names, ids, endpoints, extras after redaction) through
        // DisplayText.Safe. The literal parts are printable ASCII without line endings, so labelling the whole line
        // equals labelling each value. The Sampling line is not labelled: it holds no settings text, only numbers the
        // current culture formats, and some cultures, such as he, ar and fa, put a format mark (for example U+200E,
        // U+200F or U+061C) in a negative sign, which Safe would print as '_' and so change an ordinary value. The
        // Context Window and Loop Limit lines hold only a positive integer, formatted with the invariant culture, and
        // the Needs line is a literal.
        void WriteLabelled(string line)
        {
            stdout.WriteLine(DisplayText.Safe(line));
        }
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
    ///     Renders a profile value for listing, redacting it when <paramref name="key" /> is secret-bearing. JSON objects,
    ///     arrays and dictionaries are rendered recursively, applying the same rule to each property.
    /// </summary>
    private static string FormatProfileValue(string key, object? value)
    {
        if (IsSecretKey(key))
        {
            return value switch
            {
                null => string.Empty,
                string text => RedactSecret(text),
                JsonElement { ValueKind: JsonValueKind.String } element => RedactSecret(element.GetString()),
                JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => string.Empty,
                _ => _RedactedPlaceholder
            };
        }

        return FormatValue(value);
    }

    private static string FormatValue(object? value)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case string text:
                return text;
            case JsonElement element:
                return FormatJsonElement(element);
            case IDictionary dictionary:
            {
                var parts = new List<string>();
                foreach (DictionaryEntry entry in dictionary)
                {
                    var entryKey = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    parts.Add($"{entryKey}={FormatProfileValue(entryKey, entry.Value)}");
                }

                return "{" + string.Join(", ", parts) + "}";
            }
            case IEnumerable sequence:
            {
                var parts = new List<string>();
                foreach (var item in sequence)
                {
                    parts.Add(FormatValue(item));
                }

                return "[" + string.Join(", ", parts) + "]";
            }
            default:
                return value.ToString() ?? string.Empty;
        }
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
}
