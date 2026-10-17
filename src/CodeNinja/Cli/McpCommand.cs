using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;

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
    internal static async Task<int> RunInReplAsync(
        string arguments,
        Func<CancellationToken, Task<SettingsEditor>> editor,
        Action<string> stdout,
        Action<string> stderr,
        CancellationToken cancellationToken)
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
        mcp.SetAction((_, cancellationToken) => withIo(io => ListAsync(io, cancellationToken)));

        var list = new Command("list", "List the MCP servers the next start configures, and the file of each");
        list.SetAction((_, cancellationToken) => withIo(io => ListAsync(io, cancellationToken)));
        mcp.Add(list);

        mcp.Add(BuildAdd(withIo));
        mcp.Add(BuildRemove(withIo));

        return mcp;
    }

    /// <summary><c>mcp add &lt;name&gt;</c>, with <c>--url</c> and <c>--header</c>, or <c>--env</c> and a command after <c>--</c>.</summary>
    private static Command BuildAdd(Func<Func<Io, Task<int>>, Task<int>> withIo)
    {
        var options = AddOptions.Create();
        var add = new Command("add", "Add an MCP server to the user settings file, or the project's with --project or --local")
        {
            options.Name, options.Command, options.Url, options.Header, options.Env, options.Target.Project, options.Target.Local
        };

        add.SetAction((parseResult, cancellationToken) => withIo(io => AddAsync(parseResult, options, io, cancellationToken)));

        return add;
    }

    /// <summary><c>mcp remove &lt;name&gt;</c>.</summary>
    private static Command BuildRemove(Func<Func<Io, Task<int>>, Task<int>> withIo)
    {
        var removeName = new Argument<string>("name") { Description = "The server name, matched ignoring case" };
        var target = TargetOptions.Create();
        var remove = new Command("remove", "Remove an MCP server from the user settings file, or the project's with --project or --local")
        {
            removeName, target.Project, target.Local
        };

        remove.SetAction((parseResult, cancellationToken) => withIo(io =>
        {
            var (editor, stdout, stderr, prepare) = io;
            if (!TryReadTarget(parseResult, target, out var layer, out var problem))
            {
                stderr(DisplayText.Safe(problem));

                return Task.FromResult(_UsageError);
            }

            var name = parseResult.GetValue(removeName) ?? string.Empty;

            return RunAsync(prepare, stderr, async () =>
            {
                var change = (await editor(cancellationToken)).RemoveMcpServer(layer, name);
                Report($"Removed MCP server {change.Name} from {change.Path}.", change, stdout, stderr);

                return 0;
            });
        }));

        return remove;
    }

    private static Task<int> ListAsync(Io io, CancellationToken cancellationToken)
    {
        return RunAsync(io.Prepare, io.Stderr, async () => List(await io.Editor(cancellationToken), io.Stdout, io.Stderr));
    }

    private static Task<int> AddAsync(ParseResult parseResult, AddOptions options, Io io, CancellationToken cancellationToken)
    {
        var (editor, stdout, stderr, prepare) = io;
        if (!TryReadAdd(parseResult, options, out var request, out var problem))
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
    }

    /// <summary>Where one run of the command reads and writes.</summary>
    /// <param name="Editor">Returns the settings editor of the project.</param>
    /// <param name="Prepare">Runs once the arguments are checked and before the files are read: the CLI's seeding.</param>
    private sealed record Io(Func<CancellationToken, Task<SettingsEditor>> Editor, Action<string> Stdout, Action<string> Stderr, Action? Prepare);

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
        return CommandFailures.RunAsync(
            action,
            ex => ex is SettingsEditException ? new ExitFailure(_Failed, DisplayText.Safe(ex.Message)) : null,
            stderr);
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

    private static bool TryReadTarget(ParseResult parseResult, TargetOptions options, out SettingsLayer target, [NotNullWhen(false)] out string? problem)
    {
        var toProject = parseResult.GetValue(options.Project);
        var toLocal = parseResult.GetValue(options.Local);
        target = toProject ? SettingsLayer.Project : toLocal ? SettingsLayer.Local : SettingsLayer.User;
        problem = toProject && toLocal ? "use --project or --local, not both" : null;

        return problem is null;
    }

    /// <summary>Checks the arguments of <c>mcp add</c> and builds the definition; false with one line naming the problem.</summary>
    private static bool TryReadAdd(ParseResult parseResult, AddOptions options, [NotNullWhen(true)] out AddRequest? request, [NotNullWhen(false)] out string? problem)
    {
        request = null;

        if (!TryReadTarget(parseResult, options.Target, out var target, out problem))
        {
            return false;
        }

        var values = options.Read(parseResult);
        problem = values.Problem();
        if (problem is not null)
        {
            return false;
        }

        if (!TryReadPairs(values.Headers, ':', StringComparer.OrdinalIgnoreCase, out var headerMap, out var repeated))
        {
            problem = repeated is null ? "invalid --header: use \"<Name>: <value>\"" : $"repeated header '{repeated}'";
            return false;
        }

        if (!TryReadPairs(values.Envs, '=', StringComparer.Ordinal, out var envMap, out repeated))
        {
            problem = repeated is null ? "invalid --env: use <NAME>=<value>" : $"repeated --env name '{repeated}'";
            return false;
        }

        request = new AddRequest(target, values.Name, values.Definition(headerMap, envMap));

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
    private static bool TryReadPairs(
        string[] pairs,
        char separator,
        StringComparer comparer,
        out Dictionary<string, string> map,
        out string? repeated)
    {
        map = new Dictionary<string, string>(comparer);
        repeated = null;
        foreach (var pair in pairs)
        {
            if (!TrySplitPair(pair, separator, out var key, out var value))
            {
                return false;
            }

            if (!map.TryAdd(key, value))
            {
                repeated = key;

                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Splits one pair at its first <paramref name="separator" />, trimming the name and value of a header (a <c>:</c>
    ///     pair); false for a pair without the separator or with a blank name or one holding whitespace.
    /// </summary>
    private static bool TrySplitPair(string pair, char separator, out string key, out string value)
    {
        var trim = separator == ':';
        var at = pair.IndexOf(separator, StringComparison.Ordinal);
        key = string.Empty;
        value = string.Empty;
        if (at < 0)
        {
            return false;
        }

        key = trim ? pair[..at].Trim() : pair[..at];
        if (key.Length == 0 || key.Any(char.IsWhiteSpace))
        {
            return false;
        }

        value = trim ? pair[(at + 1)..].Trim() : pair[(at + 1)..];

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
        var splitter = new WordSplitter(text);
        words = splitter.Words;

        return splitter.TrySplit(out problem);
    }

    /// <summary>The arguments and options of <c>mcp add</c>.</summary>
    private sealed record AddOptions(
        Argument<string> Name,
        Argument<string[]> Command,
        Option<string?> Url,
        Option<string[]> Header,
        Option<string[]> Env,
        TargetOptions Target)
    {
        public static AddOptions Create()
        {
            var name = new Argument<string>("name") { Description = "The server name: letters, digits, '_' and '-'" };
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

            return new AddOptions(name, command, url, header, env, TargetOptions.Create());
        }

        /// <summary>The values given; <see cref="AddValues.AfterDash" /> counts the tokens after <c>--</c>.</summary>
        public AddValues Read(ParseResult parseResult)
        {
            var name = parseResult.GetValue(Name) ?? string.Empty;
            var url = parseResult.GetValue(Url);
            var headers = parseResult.GetValue(Header) ?? [];
            var envs = parseResult.GetValue(Env) ?? [];
            var command = parseResult.GetValue(Command) ?? [];
            var dash = parseResult.Tokens.ToList().FindIndex(token => token.Type == TokenType.DoubleDash);
            var afterDash = dash < 0 ? 0 : parseResult.Tokens.Count - dash - 1;

            return new AddValues(name, url, headers, envs, command, dash, afterDash);
        }
    }

    /// <summary>
    ///     The values of <c>mcp add</c>: <paramref name="Dash" /> is the index of the <c>--</c> token, -1 without one, and
    ///     <paramref name="AfterDash" /> the count of tokens after it.
    /// </summary>
    private sealed record AddValues(
        string Name,
        string? Url,
        string[] Headers,
        string[] Envs,
        string[] Command,
        int Dash,
        int AfterDash)
    {
        /// <summary>The first problem with the values, as one line; null when there is none.</summary>
        /// <remarks>
        ///     Everything after -- belongs to the command: a word before it that no option took is a mistake (not echoed,
        ///     since it may be part of an unquoted header value), and so is a name taken from after it.
        /// </remarks>
        public string? Problem()
        {
            return this switch
            {
                { Dash: >= 0 } when Command.Length < AfterDash => "give the server name before --",
                _ when !NamePattern().IsMatch(Name) => $"invalid server name '{Name}': use letters, digits, '_' and '-'",
                _ when Command.Length > AfterDash => "unexpected argument before --; put the command and its arguments after --",
                { Url: not null, Command.Length: > 0 } => "give --url or a command after --, not both",
                { Url: null, Command.Length: 0 } => "give --url <url> for an HTTP server, or -- <command> [<arg>...] for a stdio server",
                { Headers.Length: > 0, Url: null } => "--header needs --url",
                { Envs.Length: > 0, Command.Length: 0 } => "--env needs a command after --",
                { Url: { } url } when !IsUrl(url) => $"invalid URL '{url}': use an absolute http or https URL",
                { Command: [var program, ..] } when string.IsNullOrWhiteSpace(program) => "the command after -- is blank",
                _ => null
            };
        }

        /// <summary>The server definition: an http server with its headers, or a stdio server with its arguments and environment.</summary>
        public McpServerSettings Definition(Dictionary<string, string> headerMap, Dictionary<string, string> envMap)
        {
            if (Url is not null)
            {
                return new McpServerSettings(Type: "http", Url: Url, Headers: headerMap.Count > 0 ? headerMap : null);
            }

            return new McpServerSettings(
                Type: "stdio",
                Command: Command[0],
                Args: Command.Length > 1 ? [.. Command[1..]] : null,
                Env: envMap.Count > 0 ? envMap : null);
        }
    }

    /// <summary>
    ///     The state of <see cref="TrySplitWords" />: the text, the index of the character read, and the word it is in.
    /// </summary>
    private sealed class WordSplitter(string text)
    {
        private readonly StringBuilder _word = new();
        private int _index;
        private bool _inWord;

        /// <summary>The words split so far.</summary>
        public List<string> Words { get; } = [];

        /// <summary>Splits the whole text; false, with the problem, for an unterminated quote or a <c>\</c> at the end.</summary>
        public bool TrySplit([NotNullWhen(false)] out string? problem)
        {
            for (_index = 0; _index < text.Length; _index++)
            {
                problem = ReadCharacter();
                if (problem is not null)
                {
                    return false;
                }
            }

            EndWord();
            problem = null;

            return true;
        }

        /// <summary>Reads the character at the index, and a quoted part or escape it starts; the problem, or null.</summary>
        private string? ReadCharacter()
        {
            var c = text[_index];
            if (char.IsWhiteSpace(c))
            {
                EndWord();

                return null;
            }

            _inWord = true;
            switch (c)
            {
                case '\'':
                    return ReadSingleQuoted();
                case '"':
                    return ReadDoubleQuoted();
                case '\\':
                    return ReadEscaped();
                default:
                    _word.Append(c);

                    return null;
            }
        }

        /// <summary>Adds the word being read, if any, and starts a new one.</summary>
        private void EndWord()
        {
            if (_inWord)
            {
                Words.Add(_word.ToString());
            }

            _word.Clear();
            _inWord = false;
        }

        /// <summary><c>'…'</c>: everything up to the closing quote, literally.</summary>
        private string? ReadSingleQuoted()
        {
            var close = text.IndexOf('\'', _index + 1);
            if (close < 0)
            {
                return "unterminated ' quote";
            }

            _word.Append(text, _index + 1, close - _index - 1);
            _index = close;

            return null;
        }

        /// <summary><c>"…"</c>: literal up to the closing quote, except that a backslash escapes <c>"</c>, <c>\</c>, <c>$</c> and <c>`</c>.</summary>
        private string? ReadDoubleQuoted()
        {
            for (_index++;; _index++)
            {
                if (_index >= text.Length)
                {
                    return "unterminated \" quote";
                }

                if (text[_index] == '"')
                {
                    return null;
                }

                if (text[_index] == '\\' && _index + 1 < text.Length && text[_index + 1] is '"' or '\\' or '$' or '`')
                {
                    _index++;
                }

                _word.Append(text[_index]);
            }
        }

        /// <summary>An unquoted <c>\</c>: the next character, literally.</summary>
        private string? ReadEscaped()
        {
            if (_index + 1 >= text.Length)
            {
                return "a \\ at the end escapes nothing";
            }

            _word.Append(text[++_index]);

            return null;
        }
    }

    private sealed record AddRequest(SettingsLayer Target, string Name, McpServerSettings Definition);
}
