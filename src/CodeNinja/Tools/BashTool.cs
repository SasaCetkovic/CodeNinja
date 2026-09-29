using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// <c>Bash</c>: runs <c>bash -c &lt;command&gt;</c> in the project root (Claude Code shape) and returns the combined
/// stdout+stderr followed by <c>exit code: &lt;n&gt;</c>. Owns its timeout (capped by <c>tools.bash.timeout</c>) and kills
/// the whole process tree on timeout or cancellation.
/// </summary>
public sealed class BashTool
{
    public const string Name = "Bash";

    /// <summary>
    /// How long to keep reading output after bash exits; a backgrounded grandchild may hold the pipe open forever.
    /// </summary>
    private static readonly TimeSpan ReaderGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// In-memory capture limit; further output is still drained (so the process never blocks) but discarded.
    /// </summary>
    private const int MaxCapturedChars = 1_000_000;

    private const string CappedMarker = "[output capped: further output discarded]";

    /// <summary>
    /// <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> rejects delays above uint.MaxValue - 1 ms.
    /// </summary>
    private const double MaxTimeoutMs = uint.MaxValue - 1.0;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "The command to execute" },
            "timeout": { "type": "number", "exclusiveMinimum": 0, "description": "Optional timeout in milliseconds" }
          },
          "required": ["command"],
          "additionalProperties": false
        }
        """;

    private readonly string _projectRoot;
    private readonly int _capSeconds;

    public BashTool(string projectRoot, int? capSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = projectRoot;
        _capSeconds = capSeconds is > 0 ? capSeconds.Value : BashToolSettings.DefaultTimeoutSeconds;
    }

    private string Description =>
        "Executes a given bash command with `bash -c` and returns its combined stdout and stderr, followed by a final line `exit code: <n>`. " +
        "The working directory is the project root; each call runs in a fresh shell, so state such as `cd` or exported variables does not persist. " +
        "Stdin is closed, so interactive commands will not wait for input. " +
        string.Create(CultureInfo.InvariantCulture,
            $"You can specify an optional timeout in milliseconds (up to {_capSeconds * 1000L} ms / {_capSeconds / 60.0:0.##} minutes). ") +
        string.Create(CultureInfo.InvariantCulture,
            $"If not specified, commands time out after {Math.Min(BashToolSettings.DefaultCallTimeoutMs, _capSeconds * 1000L)} ms. ") +
        "On timeout the whole process tree is killed and the partial output is returned. " +
        "Prefer the Read, Grep, Glob, Write and Edit tools over cat, grep, find, sed or echo redirection for reading and changing files.";

    public ToolFunction Create() =>
        new(Name, Description, Schema, "exec", ExecuteAsync, managesOwnTimeout: true);

    public async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        string command = ToolArgs.GetString(args, "command") ?? string.Empty;
        double requestedMs = GetDouble(args, "timeout") ?? BashToolSettings.DefaultCallTimeoutMs;
        double effectiveMs = Math.Min(Math.Min(requestedMs, _capSeconds * 1000.0), MaxTimeoutMs);
        if (effectiveMs <= 0)
        {
            return "error: timeout must be greater than 0";
        }

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = _projectRoot,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();

        var output = new Capture();
        Task readers = Task.WhenAll(
            PumpAsync(process.StandardOutput, output),
            PumpAsync(process.StandardError, output));

        // Kill synchronously inside Cancel() so the tree is gone before the invoker reports "error: cancelled".
        using var cancelRegistration = cancellationToken.Register(() => KillTree(process));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(effectiveMs));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            await DrainAsync(readers).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            string partial = Snapshot(output);
            string seconds = (effectiveMs / 1000.0).ToString(CultureInfo.InvariantCulture);
            return partial.Length == 0
                ? $"error: timed out after {seconds}s"
                : $"error: timed out after {seconds}s\n{partial}";
        }

        await DrainAsync(readers).ConfigureAwait(false);

        string text = Snapshot(output);
        string exit = $"exit code: {process.ExitCode.ToString(CultureInfo.InvariantCulture)}";
        if (text.Length == 0)
        {
            return exit;
        }

        return text.EndsWith('\n') ? text + exit : text + "\n" + exit;
    }

    private static async Task PumpAsync(StreamReader reader, Capture output)
    {
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            lock (output)
            {
                int room = MaxCapturedChars - output.Text.Length;
                output.Text.Append(buffer, 0, Math.Min(read, Math.Max(room, 0)));
                if (read > room)
                {
                    output.Capped = true;
                }
            }
        }
    }

    private sealed class Capture
    {
        public StringBuilder Text { get; } = new();

        public bool Capped { get; set; }
    }

    /// <summary>
    /// Waits for the output readers at most <see cref="ReaderGrace"/>; readers still running are abandoned.
    /// </summary>
    private static async Task DrainAsync(Task readers)
    {
        try
        {
            await readers.WaitAsync(ReaderGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = readers.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
        catch (Exception)
        {
            // A reader failing (e.g. the stream closed under it) only loses output it could not read.
        }
    }

    /// <summary>
    /// The captured text, followed by <see cref="CappedMarker"/> on its own line when output was discarded.
    /// </summary>
    private static string Snapshot(Capture output)
    {
        lock (output)
        {
            string text = output.Text.ToString();
            if (!output.Capped)
            {
                return text;
            }

            return text.Length == 0 || text.EndsWith('\n') ? text + CappedMarker : text + "\n" + CappedMarker;
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already exited (or exiting): nothing left to kill.
        }
    }

    private static double? GetDouble(AIFunctionArguments args, string name)
    {
        if (!args.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            JsonElement { ValueKind: JsonValueKind.Number } je => je.GetDouble(),
            JsonElement { ValueKind: JsonValueKind.String } js when double.TryParse(js.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p) => p,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double ps) => ps,
            _ => null
        };
    }
}
