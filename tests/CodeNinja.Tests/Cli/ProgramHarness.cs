using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Virtual-terminal harness for <see cref="Program.Main(string[])"/> (DW-7, DW-20). It runs Main (through
/// <see cref="Program.RunAsync"/>, which takes the service overrides) with stdin treated as a TTY and captured stdout/stderr;
/// with <c>pipedStdin</c>, stdin is redirected and holds that text instead. A cancellable <c>cancellationToken</c> is linked
/// to Main's shutdown token. With <c>typedLines</c>, it registers an <see cref="ITerminalFactory"/> that attaches a
/// stream-backed <see cref="ConsoleTerminal"/>, so the REPL runs on those lines and then sees EOF. No real PTY is used.
/// With <c>terminalInput</c> instead (passing both throws), the terminal reads from the reader that function returns;
/// the function receives the captured stdout writer, so a scripted reader can inspect the output at the moment the
/// REPL asks for a line.
/// With <c>readKey</c>, the terminal reads with its line editor, taking its keys from that function (as a real console
/// would), so a test can press keys such as Ctrl+G; <c>typedLines</c> and <c>terminalInput</c> are then ignored.
/// With <c>repoMapFactory</c>, the session builds the repository map through it (an <see cref="IRepoMapSource"/>), so a
/// test can hold the startup load open. With <c>clientFactory</c>, every provider client comes from it.
/// No external runner (<c>claude</c>, <c>agy</c>) is ever found: the harness registers an <see cref="IExecutableResolver"/>
/// that finds none. <c>configureServices</c> runs last, so a registration it adds wins over the harness's.
/// With <c>terminalCreated</c>, the test receives each terminal the harness attaches, for example to press Ctrl+C through
/// <see cref="ConsoleTerminal.HandleCancelKey"/> while a turn runs.
/// Each run also points <c>HOME</c> and <c>XDG_CONFIG_HOME</c> at empty directories under its own temp root and unsets
/// <c>CODEX_HOME</c> through <see cref="HermeticUserConfig"/>, so Main never reads the developer's user settings,
/// <c>~/.claude</c> (DW-154) or Codex CLI sign-in (<c>codeninja login</c> then reads <c>home/.codex</c> under the root).
/// This shadows a caller's own isolation during Run, so user files seeded at a fixture's
/// <see cref="HermeticUserConfig.UserSettingsPath"/> or <see cref="HermeticUserConfig.Home"/> are read by direct Main
/// calls only. Each run also points <c>XDG_STATE_HOME</c> at its root's <c>state</c> directory, so sessions never land in
/// a state folder the developer exported (DW-163). The harness cannot tell a fixture's <c>XDG_STATE_HOME</c> from the
/// developer's, so it overrides both: a caller that needs sessions to outlive a run passes its state folder as
/// <c>stateHome</c>, and the run uses that instead (read it back through <see cref="SessionPaths.GetSessionFolder"/>).
/// A caller that needs user files to outlive a run (the prompt folder, for example) passes <c>userRoot</c>: the run then
/// isolates to that root's <c>home</c>, <c>config</c> and <c>state</c> directories and leaves the root in place.
/// The harness leaves <c>CODENINJA_PROJECT_ROOT</c> to the caller, who sets it to a temp project: otherwise Main resolves
/// this checkout through git and loads its project tier and <c>.claude</c> hooks (DW-161).
/// The raw bytes <c>prompt show</c> writes (to the harness's <see cref="IStandardStreams.OpenStandardOutput"/>) are captured
/// in <see cref="Result.RawStdout"/>, apart from the text in <see cref="Result.Stdout"/>.
/// The console streams and all three variables are restored afterwards (an unset one is unset again), also when Main throws,
/// and the temp root is then deleted.
/// Callers belong to the <c>SequentialCli</c> collection.
/// </summary>
internal static class ProgramHarness
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr)
    {
        /// <summary>The bytes written to the raw standard output stream.</summary>
        public byte[] RawStdout { get; init; } = [];
    }

    public static async Task<Result> RunAsync(
        string[] args,
        IReadOnlyList<string>? typedLines = null,
        Func<Profile, IChatClient>? clientFactory = null,
        CancellationToken cancellationToken = default,
        string? userRoot = null,
        string? stateHome = null,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? repoMapFactory = null,
        Func<TextWriter, TextReader>? terminalInput = null,
        Func<ConsoleKeyInfo>? readKey = null,
        Action<ConsoleTerminal>? terminalCreated = null,
        string? pipedStdin = null,
        Action<IServiceCollection>? configureServices = null,
        bool trustProject = true,
        string? trustAnswer = null)
    {
        if (typedLines != null && terminalInput != null)
        {
            throw new ArgumentException($"Pass either {nameof(typedLines)} or {nameof(terminalInput)}, not both.", nameof(terminalInput));
        }

        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");

        using var stdin = new StringReader(pipedStdin ?? trustAnswer ?? string.Empty);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var rawStdout = new MemoryStream();
        bool ownsUserRoot = userRoot == null;
        userRoot ??= Directory.CreateTempSubdirectory("cn-harness-user-").FullName;
        var userConfig = new HermeticUserConfig(userRoot);

        try
        {
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", stateHome ?? Path.Combine(userRoot, "state"));
            Console.SetIn(stdin);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Func<ITerminal>? terminalFactory = null;
            if (typedLines != null || terminalInput != null || readKey != null)
            {
                string script = string.Concat((typedLines ?? []).Select(l => l + "\n"));
                terminalFactory = () =>
                {
                    var terminal = new ConsoleTerminal(
                        terminalInput != null ? terminalInput(stdout) : new StringReader(script),
                        stdout,
                        stderr,
                        onExit: code => throw new InvalidOperationException($"terminal requested process exit {code}"),
                        width: readKey != null ? 80 : null,
                        readKey: readKey);
                    terminalCreated?.Invoke(terminal);
                    return terminal;
                };
            }

            // These fixtures exercise explicitly trusted workflows. Security tests pass trustProject: false
            // to exercise the real unknown-project path with no arguments or saved decisions added here.
            if (trustProject && Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT") is { Length: > 0 } project &&
                !args.Contains("--restricted") && !args.Contains("--trust-project"))
            {
                if (args.FirstOrDefault() is "profiles" or "prompt" or "mcp")
                {
                    ProjectTrust.Set(project, true);
                }
                else if (args.Length == 0 || args[0].StartsWith('-') && args[0] is not ("--help" or "--version" or "--isolation-worker"))
                {
                    args = ["--trust-project", .. args];
                }
            }

            int exitCode = await Program.RunAsync(args, services =>
            {
                services.AddTransient<IStandardStreams>(_ => new HarnessStreams(pipedStdin != null, trustAnswer != null, rawStdout));
                services.AddTransient<IExecutableResolver, NoExecutables>();
                if (terminalFactory != null) services.AddTransient<ITerminalFactory>(_ => new HarnessTerminals(terminalFactory));
                if (clientFactory != null) services.AddTransient<IChatClientFactory>(_ => new HarnessClients(clientFactory));
                if (repoMapFactory != null) services.AddTransient<IRepoMapSource>(_ => new HarnessRepoMaps(repoMapFactory));
                configureServices?.Invoke(services);
            }, cancellationToken);
            return new Result(exitCode, stdout.ToString(), stderr.ToString()) { RawStdout = rawStdout.ToArray() };
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            userConfig.Dispose();
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", originalStateHome);
            try
            {
                if (ownsUserRoot) Directory.Delete(userRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: every run uses a fresh root, so a leftover one does not affect later runs.
            }
        }
    }

    /// <summary>The console streams, with stdin a TTY unless the run pipes it, and the raw stdout captured.</summary>
    private sealed class HarnessStreams(bool inputRedirected, bool interactiveTrust, Stream rawStdout) : IStandardStreams
    {
        public TextReader In => Console.In;
        public TextWriter Out => Console.Out;
        public TextWriter Error => Console.Error;
        public bool IsInputRedirected => inputRedirected;
        public bool IsOutputRedirected => !interactiveTrust && Console.IsOutputRedirected;
        public bool IsErrorRedirected => !interactiveTrust && Console.IsErrorRedirected;
        public Stream OpenStandardInput() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Console.In.ReadToEnd()));
        public Stream OpenStandardOutput() => rawStdout;
    }

    /// <summary>An attached terminal: interactive sessions run on it even though stdout is redirected.</summary>
    private sealed class HarnessTerminals(Func<ITerminal> create) : ITerminalFactory
    {
        public bool CanRunInteractive => true;
        public ITerminal CreateInteractive() => create();
        public OneShotTerminal CreateOneShot(JsonLinesOutput? jsonLines) => new(jsonLines: jsonLines);
    }

    private sealed class HarnessClients(Func<Profile, IChatClient> create) : IChatClientFactory
    {
        public IChatClient Create(Profile profile, ISet<string> sessionCallIds, ChatGptSignIn? chatGptSignIn) => create(profile);
    }

    private sealed class HarnessRepoMaps(Func<string, int, CancellationToken, Task<RepoMapSnapshot>> build) : IRepoMapSource
    {
        public Task<RepoMapSnapshot> BuildAsync(string projectRoot, int tokenBudget, CancellationToken cancellationToken) =>
            build(projectRoot, tokenBudget, cancellationToken);
    }

    private sealed class NoExecutables : IExecutableResolver
    {
        public string? Resolve(string name) => null;
    }
}
