using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     The process run that <c>Bash</c> and <c>PowerShell</c> share: stdin closed, stdout and stderr captured together up to a
///     cap, the call's <c>timeout</c> cut to the tool's cap, and the whole process tree killed on timeout or cancellation.
///     The result is the output followed by <c>exit code: &lt;n&gt;</c>, or <c>error: timed out after &lt;n&gt;s</c> and the
///     partial output.
/// </summary>
internal static class ShellProcess
{
    private const string _CappedMarker = "[output capped: further output discarded]";

    /// <summary>
    ///     <see cref="CancellationTokenSource.CancelAfter(TimeSpan)" /> rejects delays above uint.MaxValue - 1 ms.
    /// </summary>
    private const double _MaxTimeoutMs = uint.MaxValue - 1.0;

    /// <summary>
    ///     The <c>{command, timeout}</c> schema both shell tools take.
    /// </summary>
    public const string Schema = """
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

    /// <summary>
    ///     The description's timeout sentences for a tool capped at <paramref name="capSeconds" />.
    /// </summary>
    public static string TimeoutDescription(int capSeconds, int defaultCallTimeoutMs)
    {
        return string.Create(
                   CultureInfo.InvariantCulture,
                   $"You can specify an optional timeout in milliseconds (up to {capSeconds * 1000L} ms / {capSeconds / 60.0:0.##} minutes). ") +
               string.Create(
                   CultureInfo.InvariantCulture,
                   $"If not specified, commands time out after {Math.Min(defaultCallTimeoutMs, capSeconds * 1000L)} ms. ") +
               "On timeout the whole process tree is killed and the partial output is returned. ";
    }

    /// <summary>
    ///     A start for <paramref name="fileName" /> in <paramref name="workingDirectory" /> with every stream redirected as UTF-8.
    /// </summary>
    public static ProcessStartInfo StartInfo(string fileName, string workingDirectory)
    {
        return new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ProcessRunner.Utf8NoBom,
            StandardErrorEncoding = ProcessRunner.Utf8NoBom
        };
    }

    /// <summary>
    ///     Runs <paramref name="startInfo" /> for the call's <c>timeout</c> argument (<paramref name="defaultCallTimeoutMs" /> when
    ///     omitted), cut to <paramref name="capSeconds" />.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The process cannot start.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was canceled; the tree is gone.</exception>
    public static async Task<string> RunAsync(
        ProcessStartInfo startInfo,
        AIFunctionArguments args,
        int capSeconds,
        int defaultCallTimeoutMs,
        CancellationToken cancellationToken)
    {
        var requestedMs = GetDouble(args, "timeout") ?? defaultCallTimeoutMs;
        var effectiveMs = Math.Min(Math.Min(requestedMs, capSeconds * 1000.0), _MaxTimeoutMs);

        if (effectiveMs <= 0)
        {
            return "error: timeout must be greater than 0";
        }

        // Stdout and stderr together, capped at ProcessRunner.DefaultMaxCapturedChars; the rest is drained and discarded.
        var run = await ProcessRunner.RunAsync(
            startInfo,
            new ProcessRunOptions(TimeSpan.FromMilliseconds(effectiveMs), MergeOutput: true),
            cancellationToken);

        var text = run.StdoutCapped ? WithCappedMarker(run.StandardOutput) : run.StandardOutput;

        if (run.TimedOut)
        {
            var seconds = (effectiveMs / 1000.0).ToString(CultureInfo.InvariantCulture);

            return text.Length == 0
                ? $"error: timed out after {seconds}s"
                : $"error: timed out after {seconds}s\n{text}";
        }

        var exit = $"exit code: {run.ExitCode!.Value.ToString(CultureInfo.InvariantCulture)}";

        if (text.Length == 0)
        {
            return exit;
        }

        return text.EndsWith('\n') ? text + exit : text + "\n" + exit;
    }

    /// <summary>Capped output with the capped marker on a line of its own.</summary>
    private static string WithCappedMarker(string output)
    {
        return output.Length == 0 || output.EndsWith('\n') ? output + _CappedMarker : output + "\n" + _CappedMarker;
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
            JsonElement { ValueKind: JsonValueKind.String } js when double.TryParse(js.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var ps) => ps,
            _ => null
        };
    }
}
