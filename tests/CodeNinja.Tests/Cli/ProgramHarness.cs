using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Virtual-terminal harness for <see cref="Program.Main"/> (DW-7, DW-20). It runs Main with stdin treated as a TTY and
/// captured stdout/stderr. With <c>typedLines</c>, it attaches a stream-backed <see cref="ConsoleTerminal"/> through
/// <see cref="Program.TerminalFactoryOverride"/>, so the REPL runs on those lines and then sees EOF. No real PTY is used.
/// Each run also points <c>HOME</c> and <c>XDG_CONFIG_HOME</c> at empty directories under its own temp root through
/// <see cref="HermeticUserConfig"/>, so Main never reads the developer's user settings or <c>~/.claude</c> (DW-154).
/// This shadows a caller's own isolation during Run, so user files seeded at a fixture's
/// <see cref="HermeticUserConfig.UserSettingsPath"/> or <see cref="HermeticUserConfig.Home"/> are read by direct Main
/// calls only. When <c>XDG_STATE_HOME</c> is unset, sessions land under the run's temp HOME (<c>~/.local/state</c>) and
/// are deleted with it, so callers that need sessions to outlive a run set <c>XDG_STATE_HOME</c>.
/// A caller that needs user files to outlive a run (the prompt folder, for example) passes <c>userRoot</c>: the run then
/// isolates to that root's <c>home</c> and <c>config</c> directories and leaves the root in place.
/// The raw bytes <c>prompt show</c> writes (through <see cref="Program.StandardOutputOverride"/>) are captured in
/// <see cref="Result.RawStdout"/>, apart from the text in <see cref="Result.Stdout"/>.
/// Every static and both variables are restored afterwards, also when Main throws, and the temp root is then deleted.
/// Callers belong to the <c>SequentialCli</c> collection.
/// </summary>
internal static class ProgramHarness
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr)
    {
        /// <summary>The bytes written to the raw standard output stream.</summary>
        public byte[] RawStdout { get; init; } = [];
    }

    public static Result Run(
        string[] args,
        IReadOnlyList<string>? typedLines = null,
        Func<Profile, IChatClient>? clientFactory = null,
        CancellationToken cancellationToken = default,
        string? userRoot = null)
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalRedirect = Program.IsInputRedirectedOverride;
        var originalTerminalFactory = Program.TerminalFactoryOverride;
        var originalClientFactory = Program.ClientFactoryOverride;
        var originalCancellationTokenOverride = Program.CancellationTokenOverride;
        var originalStandardOutputOverride = Program.StandardOutputOverride;

        using var stdin = new StringReader(string.Empty);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var rawStdout = new MemoryStream();
        bool ownsUserRoot = userRoot == null;
        userRoot ??= Directory.CreateTempSubdirectory("cn-harness-user-").FullName;
        var userConfig = new HermeticUserConfig(userRoot);

        try
        {
            Console.SetIn(stdin);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Program.IsInputRedirectedOverride = () => false;
            Program.StandardOutputOverride = () => rawStdout;
            if (clientFactory != null)
            {
                Program.ClientFactoryOverride = clientFactory;
            }

            if (typedLines == null)
            {
                Program.TerminalFactoryOverride = null;
            }
            else
            {
                string script = string.Concat(typedLines.Select(l => l + "\n"));
                Program.TerminalFactoryOverride = () => new ConsoleTerminal(
                    new StringReader(script),
                    stdout,
                    stderr,
                    onExit: code => throw new InvalidOperationException($"terminal requested process exit {code}"));
            }

            int exitCode = Program.Main(args, cancellationToken);
            return new Result(exitCode, stdout.ToString(), stderr.ToString()) { RawStdout = rawStdout.ToArray() };
        }
        finally
        {
            Program.StandardOutputOverride = originalStandardOutputOverride;
            Program.CancellationTokenOverride = originalCancellationTokenOverride;
            Program.ClientFactoryOverride = originalClientFactory;
            Program.TerminalFactoryOverride = originalTerminalFactory;
            Program.IsInputRedirectedOverride = originalRedirect;
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            userConfig.Dispose();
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
}
