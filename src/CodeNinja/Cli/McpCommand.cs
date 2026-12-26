using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

// Share the command definition so the CLI and /mcp accept the same syntax.
// Header and environment values may contain secrets; never print them.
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

    // Match the tool alias alphabet so server names survive in mcp__<server>__<tool> up to the 64-character limit.
    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    public static Command Create(CommandScopes scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        return Build(run => scopes.RunAsync<McpCommand>(command => run(command.CliIo())));
    }

    private Io CliIo()
    {
        return new Io(
            async cancellationToken =>
            {
                var root = await projectRoots.ResolveProjectRootAsync(null, cancellationToken);
                var restricted = !ProjectTrust.IsGranted(root);
                if (restricted)
                {
                    ProjectTrust.CheckRestrictedStorage(root);
                }

                UserSettingsFile.Seed(streams.Error);
                return new SettingsEditor(root) { Restricted = restricted };
            },
            line => streams.Out.WriteLine(line),
            line => streams.Error.WriteLine(line));
    }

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

        var root = new Command("codeninja") { new HelpOption(), Build(run => run(new Io(editor, stdout, stderr))) };
        var parseResult = root.Parse(["mcp", .. words], new ParserConfiguration { ResponseFileTokenReplacer = null });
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
        // Leave Ctrl+C to the session rather than System.CommandLine's process-termination handler.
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
            var (editor, stdout, stderr) = io;
            if (!TryReadTarget(parseResult, target, out var layer, out var problem))
            {
                stderr(DisplayText.Safe(problem));

                return Task.FromResult(_UsageError);
            }

            var name = parseResult.GetValue(removeName) ?? string.Empty;

            return RunAsync(stderr, async () =>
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
        return RunAsync(io.Stderr, async () => List(await io.Editor(cancellationToken), io.Stdout, io.Stderr));
    }

    private static Task<int> AddAsync(ParseResult parseResult, AddOptions options, Io io, CancellationToken cancellationToken)
    {
        var (editor, stdout, stderr) = io;
        if (!TryReadAdd(parseResult, options, out var request, out var problem))
        {
            stderr(DisplayText.Safe(problem));

            return Task.FromResult(_UsageError);
        }

        return RunAsync(stderr, async () =>
        {
            var change = (await editor(cancellationToken)).AddMcpServer(request.Target, request.Name, request.Definition);
            Report($"Added MCP server {change.Name} to {change.Path}.", change, stdout, stderr);

            return 0;
        });
    }

    // Defer CLI settings seeding until validation succeeds so usage errors don't create files.
    private sealed record Io(Func<CancellationToken, Task<SettingsEditor>> Editor, Action<string> Stdout, Action<string> Stderr);

    private sealed record TargetOptions(Option<bool> Project, Option<bool> Local)
    {
        public static TargetOptions Create()
        {
            return new TargetOptions(
                new Option<bool>("--project") { Description = "Change .codeninja/settings.jsonc if present, otherwise .codeninja/settings.json" },
                new Option<bool>("--local") { Description = "Change .codeninja/settings.local.jsonc if present, otherwise .codeninja/settings.local.json" });
        }
    }

    private static Task<int> RunAsync(Action<string> stderr, Func<Task<int>> action)
    {
        return CommandFailures.RunAsync(
            action,
            ex => ex switch
            {
                SettingsEditException => new ExitFailure(_Failed, DisplayText.Safe(ex.Message)),
                SettingsValidationException => new ExitFailure(_UsageError, ex.Message),
                _ => null
            },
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

    // Keep the listed transport consistent with McpConnections.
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

    private static string Quote(string word)
    {
        return ShellQuote.Quote(word);
    }

    private static bool TryReadTarget(ParseResult parseResult, TargetOptions options, out SettingsLayer target, [NotNullWhen(false)] out string? problem)
    {
        var toProject = parseResult.GetValue(options.Project);
        var toLocal = parseResult.GetValue(options.Local);
        target = toProject ? SettingsLayer.Project : toLocal ? SettingsLayer.Local : SettingsLayer.User;
        problem = toProject && toLocal ? "use --project or --local, not both" : null;

        return problem is null;
    }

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

    // A URL containing ${VAR} can only be validated after expansion at server startup.
    private static bool IsUrl(string url)
    {
        return url.Contains("${", StringComparison.Ordinal)
               || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");
    }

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

    // Match curl's header trimming. Whitespace can be significant in environment values.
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

    // The REPL has no shell to split arguments. Keep POSIX quoting without expanding ${VAR} references.
    private static bool TrySplitWords(string text, out List<string> words, [NotNullWhen(false)] out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        var splitter = new WordSplitter(text);
        words = splitter.Words;

        return splitter.TrySplit(out problem);
    }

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

    private sealed record AddValues(
        string Name,
        string? Url,
        string[] Headers,
        string[] Envs,
        string[] Command,
        int Dash,
        int AfterDash)
    {
        // Never echo unexpected words before --. They may be part of an unquoted header value.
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

    private sealed class WordSplitter(string text)
    {
        private readonly StringBuilder _word = new();
        private int _index;
        private bool _inWord;

        public List<string> Words { get; } = [];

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

        // An empty quoted argument still counts as a word.
        private void EndWord()
        {
            if (_inWord)
            {
                Words.Add(_word.ToString());
            }

            _word.Clear();
            _inWord = false;
        }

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
