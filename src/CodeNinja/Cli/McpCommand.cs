using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>
///     <c>codeninja mcp [list]</c>, <c>mcp add</c> and <c>mcp remove</c>, and the REPL's <c>/mcp</c> with the same syntax:
///     one System.CommandLine definition serves both, so they cannot drift apart. It lists the MCP servers the next start
///     configures, and adds or removes a whole <c>mcp.servers</c> definition in a CodeNinja settings file through
///     <see cref="SettingsEditor" />: the user file, or with <c>--project</c> or <c>--local</c> the project's. Nothing
///     connects to a server or reaches a model; a change applies from the next start. The CLI form seeds the user settings
///     file first (<see cref="UserSettingsFile.Seed" />), after its arguments are checked. Exit codes: 0 on success, 2 for a
///     usage error, 1 when the change cannot be made or a file cannot be read, written or validated. Every line goes
///     through <see cref="DisplayText.Safe" />; header and env values are never printed. Each CLI action runs on an
///     instance resolved from its own scope (<see cref="CommandScopes" />), with the standard streams and the project root
///     resolver.
/// </summary>
internal sealed partial class McpCommand(IStandardStreams streams, ProjectRootResolver projectRoots)
{
    private const string _ReplUsage =
        "Usage: /mcp [list] | /mcp add <name> --url <url> [--header \"<Name>: <value>\"]... [--project|--local] | " +
        "/mcp add <name> [--env <NAME>=<value>]... [--project|--local] -- <command> [<arg>...] | " +
        "/mcp remove <name> [--project|--local]";

    private const string _NoServers = "No MCP servers configured.";

    private const string _NextStart = "Applies from the next start.";
    private const int _Failed = 1;
    private const int _UsageError = 2;

    // The charset of mcp__<server>__<tool> aliases, so a new server's tool names show its name unchanged, unless the
    // alias passes 64 characters.
    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>
    ///     The <c>codeninja mcp</c> subcommand, writing to the standard streams, for the project of
    ///     <see cref="ProjectRootResolver" />.
    /// </summary>
    /// <param name="scopes">Runs each action on a <see cref="McpCommand" /> of its own scope.</param>
    public static Command Create(CommandScopes scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        return Build(run => scopes.RunAsync<McpCommand>(command => run(command.CliIo())));
    }

    /// <summary>The CLI's I/O: the standard streams, the resolved project's settings and the user settings seeding.</summary>
    private Io CliIo()
    {
        return new Io(
            async cancellationToken => new SettingsEditor(await projectRoots.ResolveProjectRootAsync(null, cancellationToken)),
            line => streams.Out.WriteLine(line),
            line => streams.Error.WriteLine(line),
            () => UserSettingsFile.Seed(streams.Error));
    }

    /// <summary>
    ///     Runs <c>/mcp &lt;arguments&gt;</c>: splits <paramref name="arguments" /> into words as a POSIX shell would (<see cref="TrySplitWords" />) and parses <c>mcp</c> followed by them with the command of <see cref="Create" />.
    ///     System.CommandLine's own errors and help are captured and forwarded line by line; a usage error also prints <see cref="_ReplUsage" />.
    ///     It runs inside a session, so System.CommandLine's process-termination handler stays off and a Ctrl+C keeps the session's meaning.
    /// </summary>
    /// <param name="editor">Returns the settings editor of the session's project.</param>
    /// <returns>The exit code the CLI would return.</returns>
    internal static async Task<int> RunInReplAsync(string arguments, Func<CancellationToken, Task<SettingsEditor>> editor, Action<string> stdout, Action<string> stderr, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (!TrySplitWords(arguments, out var words, out var problem))
        {
            stderr(problem);
            stdout(_ReplUsage);

            return _UsageError;
        }

        var root = new Command("codeninja") { new HelpOption(), Build(run => run(new Io(editor, stdout, stderr, null))) };
        var parseResult = root.Parse(["mcp", .. words]);
        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                stderr(DisplayText.Safe(error.Message));
            }

            stdout(_ReplUsage);

            return _UsageError;
        }

        await using var output = new StringWriter();
        await using var errors = new StringWriter();
        var code = await parseResult.InvokeAsync(new InvocationConfiguration { Output = output, Error = errors, ProcessTerminationTimeout = null }, cancellationToken);
        Forward(output, stdout);
        Forward(errors, stderr);
        if (code == _UsageError)
        {
            stdout(_ReplUsage);
        }

        return code;
    }

    private static void Forward(StringWriter captured, Action<string> sink)
    {
        var text = captured.ToString().ReplaceLineEndings("\n");

        if (text.Length == 0)
        {
            return;
        }

        foreach (var line in text.TrimEnd('\n').Split('\n'))
        {
            sink(DisplayText.Safe(line));
        }
    }

    /// <param name="withIo">Runs one action with the <see cref="Io" /> of its run.</param>
    private static Command Build(Func<Func<Io, Task<int>>, Task<int>> withIo)
    {
        var mcp = new Command("mcp", "List, add and remove the MCP servers in the CodeNinja settings files");
        mcp.SetAction((_, cancellationToken) => withIo(io =>
            RunAsync(io.Prepare, io.Stderr, async () => List(await io.Editor(cancellationToken), io.Stdout, io.Stderr))));

        var list = new Command("list", "List the MCP servers the next start configures, and the file of each");
        list.SetAction((_, cancellationToken) => withIo(io =>
            RunAsync(io.Prepare, io.Stderr, async () => List(await io.Editor(cancellationToken), io.Stdout, io.Stderr))));
        mcp.Add(list);

        var addName = new Argument<string>("name") { Description = "The server name: letters, digits, '_' and '-'" };
        var command = new Argument<string[]>("command")
        {
            Arity = ArgumentArity.ZeroOrMore,
            Description = "A stdio server's command and its arguments, after --"
        };

        var url = new Option<string?>("--url") { Description = "An HTTP server's absolute http or https URL" };
        var header = new Option<string[]>("--header")
        {
            Description = "An HTTP header of the server; repeat it for more",
            HelpName = "\"<Name>: <value>\""
        };

        var env = new Option<string[]>("--env")
        {
            Description = "An environment variable of the stdio server; repeat it for more",
            HelpName = "<NAME>=<value>"
        };

        var (addProject, addLocal) = TargetOptions.Create();
        var add = new Command("add", "Add an MCP server to the user settings file, or the project's with --project or --local")
        {
            addName, command, url, header, env, addProject, addLocal
        };

        add.SetAction((parseResult, cancellationToken) => withIo(io =>
        {
            var (editor, stdout, stderr, prepare) = io;
            if (!TryReadAdd(parseResult, addName, command, url, header, env, addProject, addLocal, out var request,
                    out var problem))
            {
                stderr(DisplayText.Safe(problem));

                return Task.FromResult(_UsageError);
            }

            return RunAsync(prepare, stderr, async () =>
            {
                var change = (await editor(cancellationToken)).AddMcpServer(request.Target, request.Name, request.Definition);
                Report($"Added MCP server {change.Name} to {change.Path}.", change, stdout, stderr);

                return 0;
            });
        }));

        mcp.Add(add);

        var removeName = new Argument<string>("name") { Description = "The server name, matched ignoring case" };
        var (removeProject, removeLocal) = TargetOptions.Create();
        var remove = new Command("remove", "Remove an MCP server from the user settings file, or the project's with --project or --local")
        {
            removeName, removeProject, removeLocal
        };

        remove.SetAction((parseResult, cancellationToken) => withIo(io =>
        {
            var (editor, stdout, stderr, prepare) = io;
            if (!TryReadTarget(parseResult, removeProject, removeLocal, out var target, out var problem))
            {
                stderr(DisplayText.Safe(problem));

                return Task.FromResult(_UsageError);
            }

            var name = parseResult.GetValue(removeName) ?? string.Empty;

            return RunAsync(prepare, stderr, async () =>
            {
                var change = (await editor(cancellationToken)).RemoveMcpServer(target, name);
                Report($"Removed MCP server {change.Name} from {change.Path}.", change, stdout, stderr);

                return 0;
            });
        }));

        mcp.Add(remove);

        return mcp;
    }

    /// <summary>Where one run of the command reads and writes.</summary>
    /// <param name="Editor">Returns the settings editor of the project.</param>
    /// <param name="Prepare">Runs once the arguments are checked and before the files are read: the CLI's seeding.</param>
    private sealed record Io(
        Func<CancellationToken, Task<SettingsEditor>> Editor,
        Action<string> Stdout,
        Action<string> Stderr,
        Action? Prepare);

    /// <summary>The <c>--project</c> and <c>--local</c> options that choose the settings file a command changes.</summary>
    private sealed record TargetOptions(Option<bool> Project, Option<bool> Local)
    {
        public static TargetOptions Create()
        {
            return new TargetOptions(
                new Option<bool>("--project") { Description = "Change the project's .codeninja/settings.json" },
                new Option<bool>("--local") { Description = "Change the project's .codeninja/settings.local.json" });
        }
    }

    private static Task<int> RunAsync(Action? prepare, Action<string> stderr, Func<Task<int>> action)
    {
        prepare?.Invoke();
        return CommandFailures.RunAsync(action, ex => ex is SettingsEditException ? new ExitFailure(_Failed, DisplayText.Safe(ex.Message)) : null, stderr);
    }

    private static void Report(string line, McpServerChange change, Action<string> stdout, Action<string> stderr)
    {
        stdout(DisplayText.Safe($"{line} {_NextStart}"));
        if (change.SkippedBy is { } skippedBy)
        {
            stderr(DisplayText.Safe(
                $"note: {skippedBy} skips its own {change.Name} for an unknown key, so no {change.Name} is configured."));
        }
        else if (change.OverriddenBy is { } path)
        {
            stderr(DisplayText.Safe($"note: {path} also defines {change.Name}, and its definition applies."));
        }
    }

    /// <summary>
    ///     One row per server: name, type, URL or command line, and <c>(source)</c>; names and types aligned. The
    ///     loader's warnings for <c>.mcp.json</c> servers it skips go to <paramref name="stderr" /> first.
    /// </summary>
    private static int List(SettingsEditor editor, Action<string> stdout, Action<string> stderr)
    {
        using var warnings = new StringWriter();
        var servers = editor.McpServers(warnings);
        Forward(warnings, stderr);
        if (servers.Count == 0)
        {
            stdout(_NoServers);

            return 0;
        }

        var rows = servers
            .Select(server => (Name: DisplayText.Safe(server.Name), Type: DisplayText.Safe(TypeOf(server.Definition)),
                Target: DisplayText.Safe(TargetOf(server.Definition)), Source: DisplayText.Safe(server.Source)))
            .ToArray();

        var nameWidth = rows.Max(row => row.Name.Length);
        var typeWidth = rows.Max(row => row.Type.Length);
        foreach (var row in rows)
        {
            stdout($"{row.Name.PadRight(nameWidth)}  {row.Type.PadRight(typeWidth)}  {row.Target}  ({row.Source})");
        }

        return 0;
    }

    // The rule McpConnections uses to pick transport.
    private static string TypeOf(McpServerSettings server)
    {
        return server.Type ?? (server.Url is null ? "stdio" : "http");
    }

    private static string TargetOf(McpServerSettings server)
    {
        return TypeOf(server) switch
        {
            "http" => server.Url ?? string.Empty,
            "stdio" => CommandLine(server),
            _ => server.Url ?? CommandLine(server)
        };
    }

    private static string CommandLine(McpServerSettings server)
    {
        return string.Join(' ', new[] { server.Command ?? string.Empty }.Concat(server.Args ?? []).Select(Quote));
    }

    /// <summary>
    ///     A word as typed for <c>/mcp</c>: in single quotes when it is empty or holds whitespace, a quote or a
    ///     backslash.
    /// </summary>
    private static string Quote(string word)
    {
        return word.Length > 0 && !word.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"' or '\\')
            ? word
            : "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static bool TryReadTarget(ParseResult parseResult, Option<bool> project, Option<bool> local, out SettingsLayer target, [NotNullWhen(false)] out string? problem)
    {
        var toProject = parseResult.GetValue(project);
        var toLocal = parseResult.GetValue(local);
        target = toProject ? SettingsLayer.Project : toLocal ? SettingsLayer.Local : SettingsLayer.User;
        problem = toProject && toLocal ? "use --project or --local, not both" : null;

        return problem is null;
    }

    /// <summary>Checks the arguments of <c>mcp add</c> and builds the definition; false with one line naming the problem.</summary>
    private static bool TryReadAdd(
        ParseResult parseResult,
        Argument<string> nameArgument,
        Argument<string[]> commandArgument,
        Option<string?> urlOption,
        Option<string[]> headerOption,
        Option<string[]> envOption,
        Option<bool> project,
        Option<bool> local,
        [NotNullWhen(true)]
        out AddRequest? request,
        [NotNullWhen(false)]
        out string? problem)
    {
        request = null;

        if (!TryReadTarget(parseResult, project, local, out var target, out problem))
        {
            return false;
        }

        var name = parseResult.GetValue(nameArgument) ?? string.Empty;
        var url = parseResult.GetValue(urlOption);
        var headers = parseResult.GetValue(headerOption) ?? [];
        var envs = parseResult.GetValue(envOption) ?? [];
        var command = parseResult.GetValue(commandArgument) ?? [];

        // Everything after -- belongs to the command: a word before it that no option took is a mistake (not echoed,
        // since it may be part of an unquoted header value), and so is a name taken from after it.
        var dash = parseResult.Tokens.ToList().FindIndex(token => token.Type == TokenType.DoubleDash);
        var afterDash = dash < 0 ? 0 : parseResult.Tokens.Count - dash - 1;
        problem =
            dash >= 0 && command.Length < afterDash
                ? "give the server name before --"
                : !NamePattern().IsMatch(name)
                    ? $"invalid server name '{name}': use letters, digits, '_' and '-'"
                    : command.Length > afterDash
                        ? "unexpected argument before --; put the command and its arguments after --"
                        : url is not null && command.Length > 0
                            ? "give --url or a command after --, not both"
                            : url is null && command.Length == 0
                                ? "give --url <url> for an HTTP server, or -- <command> [<arg>...] for a stdio server"
                                : headers.Length > 0 && url is null
                                    ? "--header needs --url"
                                    : envs.Length > 0 && command.Length == 0
                                        ? "--env needs a command after --"
                                        : url is not null && !IsUrl(url)
                                            ? $"invalid URL '{url}': use an absolute http or https URL"
                                            : command.Length > 0 && string.IsNullOrWhiteSpace(command[0])
                                                ? "the command after -- is blank"
                                                : null;

        if (problem is not null)
        {
            return false;
        }

        if (!TryReadPairs(headers, ':', StringComparer.OrdinalIgnoreCase, out var headerMap, out var repeated))
        {
            problem = repeated is null ? "invalid --header: use \"<Name>: <value>\"" : $"repeated header '{repeated}'";
            return false;
        }

        if (!TryReadPairs(envs, '=', StringComparer.Ordinal, out var envMap, out repeated))
        {
            problem = repeated is null ? "invalid --env: use <NAME>=<value>" : $"repeated --env name '{repeated}'";
            return false;
        }

        var definition = url is not null
            ? new McpServerSettings(Type: "http", Url: url, Headers: headerMap.Count > 0 ? headerMap : null)
            : new McpServerSettings(Type: "stdio", Command: command[0], Args: command.Length > 1 ? [.. command[1..]] : null,
                Env: envMap.Count > 0 ? envMap : null);

        request = new AddRequest(target, name, definition);

        return true;
    }

    /// <summary>
    ///     A URL with a <c>${VAR}</c> reference is checked when the server starts; any other must be absolute
    ///     <c>http</c> or <c>https</c>.
    /// </summary>
    private static bool IsUrl(string url)
    {
        return url.Contains("${", StringComparison.Ordinal)
               || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");
    }

    /// <summary>
    ///     Reads <c>&lt;name&gt;&lt;separator&gt;&lt;value&gt;</c> pairs. A header name and value are trimmed, as curl
    ///     does; an env name and value are kept as typed. The values never appear in <paramref name="repeated" />.
    /// </summary>
    /// <returns>
    ///     False for a pair without the separator or with a blank name or one holding whitespace
    ///     (<paramref name="repeated" /> null), or for a name given twice (<paramref name="repeated" /> names it).
    /// </returns>
    private static bool TryReadPairs(string[] pairs, char separator, StringComparer comparer,
        out Dictionary<string, string> map, out string? repeated)
    {
        map = new Dictionary<string, string>(comparer);
        repeated = null;
        var trim = separator == ':';
        foreach (var pair in pairs)
        {
            var at = pair.IndexOf(separator, StringComparison.Ordinal);
            var key = at < 0 ? string.Empty : trim ? pair[..at].Trim() : pair[..at];

            if (key.Length == 0 || key.Any(char.IsWhiteSpace))
            {
                return false;
            }

            var value = trim ? pair[(at + 1)..].Trim() : pair[(at + 1)..];
            if (!map.TryAdd(key, value))
            {
                repeated = key;

                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Splits <paramref name="text" /> into words as a POSIX shell does, without expansions: whitespace separates words,
    ///     <c>'…'</c> is literal, <c>"…"</c> is literal except that <c>\"</c>, <c>\\</c>, <c>\$</c> and <c>\`</c>
    ///     stand for the character after the backslash, an unquoted <c>\</c> takes the next character literally, and
    ///     adjacent parts join into one word (<c>''</c> is an empty word).
    /// </summary>
    /// <returns>False, with the problem, for an unterminated quote or a <c>\</c> at the end.</returns>
    private static bool TrySplitWords(string text, out List<string> words, [NotNullWhen(false)] out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        words = [];
        problem = null;
        var word = new StringBuilder();
        var inWord = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (inWord)
                {
                    words.Add(word.ToString());
                }

                word.Clear();
                inWord = false;

                continue;
            }

            inWord = true;
            switch (c)
            {
                case '\'':
                    var close = text.IndexOf('\'', i + 1);
                    if (close < 0)
                    {
                        problem = "unterminated ' quote";

                        return false;
                    }

                    word.Append(text, i + 1, close - i - 1);
                    i = close;

                    break;
                case '"':
                    for (i++;; i++)
                    {
                        if (i >= text.Length)
                        {
                            problem = "unterminated \" quote";

                            return false;
                        }

                        if (text[i] == '"')
                        {
                            break;
                        }

                        if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$' or '`')
                        {
                            i++;
                        }

                        word.Append(text[i]);
                    }

                    break;
                case '\\':
                    if (i + 1 >= text.Length)
                    {
                        problem = "a \\ at the end escapes nothing";

                        return false;
                    }

                    word.Append(text[++i]);

                    break;
                default:
                    word.Append(c);

                    break;
            }
        }

        if (inWord)
        {
            words.Add(word.ToString());
        }

        return true;
    }

    private sealed record AddRequest(SettingsLayer Target, string Name, McpServerSettings Definition);
}
