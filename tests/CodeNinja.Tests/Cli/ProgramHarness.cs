using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Virtual-terminal harness for <see cref="Program.Main"/> (DW-7, DW-20). It runs Main with stdin treated as a TTY and
/// captured stdout/stderr. With <c>typedLines</c>, it attaches a stream-backed <see cref="ConsoleTerminal"/> through
/// <see cref="Program.TerminalFactoryOverride"/>, so the REPL runs on those lines and then sees EOF. No real PTY is used.
/// Every static it touches is restored afterwards, also when Main throws. Callers belong to the <c>SequentialCli</c> collection.
/// </summary>
internal static class ProgramHarness
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    public static Result Run(
        string[] args,
        IReadOnlyList<string>? typedLines = null,
        Func<Profile, IChatClient>? clientFactory = null,
        CancellationToken cancellationToken = default)
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalRedirect = Program.IsInputRedirectedOverride;
        var originalTerminalFactory = Program.TerminalFactoryOverride;
        var originalClientFactory = Program.ClientFactoryOverride;
        var originalCancellationTokenOverride = Program.CancellationTokenOverride;

        using var stdin = new StringReader(string.Empty);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        try
        {
            Console.SetIn(stdin);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Program.IsInputRedirectedOverride = () => false;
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
            return new Result(exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Program.CancellationTokenOverride = originalCancellationTokenOverride;
            Program.ClientFactoryOverride = originalClientFactory;
            Program.TerminalFactoryOverride = originalTerminalFactory;
            Program.IsInputRedirectedOverride = originalRedirect;
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }
}
