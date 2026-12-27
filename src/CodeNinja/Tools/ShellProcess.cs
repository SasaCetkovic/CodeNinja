using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

internal static class ShellProcess
{
    private const string _CappedMarker = "[output capped: further output discarded]";

    /// <summary>
    ///     <see cref="CancellationTokenSource.CancelAfter(TimeSpan)" /> rejects delays above uint.MaxValue - 1 ms.
    /// </summary>
    private const long _MaxTimeoutMs = uint.MaxValue - 1L;

    public const string Schema = """
                                 {
                                   "type": "object",
                                   "properties": {
                                     "command": { "type": "string", "description": "The command to execute" },
                                     "timeout": { "type": "number", "exclusiveMinimum": 0, "description": "Optional timeout in milliseconds, rounded up to a whole millisecond" }
                                   },
                                   "required": ["command"],
                                   "additionalProperties": false
                                 }
                                 """;

    private static long TimeoutCapMs(int capSeconds) => Math.Min(capSeconds * 1000L, _MaxTimeoutMs);

    public static string TimeoutDescription(int capSeconds, int defaultCallTimeoutMs)
    {
        var capMs = TimeoutCapMs(capSeconds);
        return string.Create(
                   CultureInfo.InvariantCulture,
                   $"You can specify an optional timeout in milliseconds (up to {capMs} ms / {capMs / 60_000.0:0.##} minutes). ") +
               string.Create(
                   CultureInfo.InvariantCulture,
                   $"If not specified, commands time out after {Math.Min(defaultCallTimeoutMs, capMs)} ms. ") +
               "On timeout CodeNinja tries to stop the process tree and returns partial output. ";
    }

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

    public static async Task<string> RunAsync(
        ProcessStartInfo startInfo,
        AIFunctionArguments args,
        int capSeconds,
        int defaultCallTimeoutMs,
        CancellationToken cancellationToken)
    {
        var effectiveMs = EffectiveTimeoutMs(args, capSeconds, defaultCallTimeoutMs);
        if (effectiveMs <= 0)
        {
            return "error: timeout must be greater than 0";
        }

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

    private static string WithCappedMarker(string output)
    {
        return output.Length == 0 || output.EndsWith('\n') ? output + _CappedMarker : output + "\n" + _CappedMarker;
    }

    internal static double EffectiveTimeoutMs(AIFunctionArguments args, int capSeconds, int defaultCallTimeoutMs)
    {
        // Direct tool calls bypass schema validation. Only omission selects the default.
        double requestedMs = defaultCallTimeoutMs;
        if (args.TryGetValue("timeout", out var value))
        {
            requestedMs = value switch
            {
                JsonElement { ValueKind: JsonValueKind.Number } number => number.GetDouble(),
                double d when double.IsFinite(d) => d,
                float f when float.IsFinite(f) => f,
                byte or sbyte or short or ushort or int or uint or long or ulong or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                _ => 0
            };
        }

        // CancelAfter uses whole milliseconds. Never arm a zero timer for a positive override.
        return Math.Ceiling(Math.Min(requestedMs, TimeoutCapMs(capSeconds)));
    }
}
