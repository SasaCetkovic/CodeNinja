using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Agents;

/// <summary>
///     One run of an external agent CLI in print mode.
/// </summary>
/// <param name="Runner"><see cref="ExternalRunner.Claude" /> or <see cref="ExternalRunner.Agy" />.</param>
/// <param name="Executable">The resolved path of the runner's binary.</param>
/// <param name="Prompt">The task, or a <c>SubagentStop</c> reason when <paramref name="ResumeId" /> is set.</param>
/// <param name="FullAutonomy">
///     True in edit mode: the CLI skips its permission prompts; otherwise it runs in its plan
///     (read-only) mode.
/// </param>
/// <param name="Model">Passed verbatim as <c>--model</c>.</param>
/// <param name="Effort">Passed verbatim as <c>--effort</c>.</param>
/// <param name="SystemPrompt">The agent type's body.</param>
/// <param name="ResumeId">The session (<c>claude</c>) or conversation (<c>agy</c>) to continue.</param>
public sealed record ExternalRunRequest(
    string Runner,
    string Executable,
    string Prompt,
    bool FullAutonomy,
    string WorkingDirectory,
    string? Model = null,
    string? Effort = null,
    string? SystemPrompt = null,
    string? ResumeId = null);

/// <summary>
///     How an external run ended. <see cref="Text" /> is the final answer when <see cref="Succeeded" />, otherwise the
///     failure's first line.
/// </summary>
public sealed record ExternalRunResult(bool Succeeded, string Text, string? SessionId);

/// <summary>
///     Runs <c>claude -p</c> or <c>agy -p</c> with stream-json output and reads its tool calls and final result.
/// </summary>
public static class ExternalRunner
{
    public const string Claude = "claude";
    public const string Agy = "agy";

    private const int StderrTailLines = 20;

    /// <summary>
    ///     Finds a runner's binary when no resolver is passed explicitly: <see cref="FindOnPath(string)" />. The test suite
    ///     replaces it so that no test discovers, or starts, a real <c>claude</c> or <c>agy</c>.
    /// </summary>
    public static Func<string, string?> DefaultResolver { get; set; } = FindOnPath;

    public static bool IsKnown(string? runner)
    {
        return runner is Claude or Agy;
    }

    /// <summary>
    ///     The full path of an executable file named <paramref name="name" /> in a folder of <paramref name="path" /> (default
    ///     <c>PATH</c>); null when none.
    /// </summary>
    public static string? FindOnPath(string name)
    {
        return FindOnPath(name, Environment.GetEnvironmentVariable("PATH"));
    }

    public static string? FindOnPath(string name, string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // A relative entry such as '.' would find a binary in whatever folder the CLI later starts in.
            if (!Path.IsPathFullyQualified(folder)) continue;
            try
            {
                var candidate = Path.Combine(folder, name);

                if (!File.Exists(candidate)) continue;

                if (OperatingSystem.IsWindows()) return candidate;
                const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

                if ((File.GetUnixFileMode(candidate) & anyExecute) != 0) return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unreadable or malformed PATH entry is skipped.
            }
        }

        return null;
    }

    /// <summary>
    ///     The arguments after the executable.
    /// </summary>
    public static IReadOnlyList<string> Arguments(ExternalRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var prompt = request.Runner == Agy && request.ResumeId is null && !string.IsNullOrWhiteSpace(request.SystemPrompt)
            ? request.SystemPrompt.Trim() + "\n\n" + request.Prompt
            : request.Prompt;

        // A leading space keeps a prompt that starts with '-' from being read as an option.
        if (prompt.StartsWith('-')) prompt = " " + prompt;

        var args = new List<string> { "-p", prompt, "--output-format", "stream-json" };
        switch (request.Runner)
        {
            case Claude:
                args.Add("--verbose");
                if (request.FullAutonomy) args.Add("--dangerously-skip-permissions");
                else args.AddRange(["--permission-mode", "plan"]);

                if (!string.IsNullOrWhiteSpace(request.SystemPrompt)) args.AddRange(["--append-system-prompt", request.SystemPrompt]);
                if (request.ResumeId is not null) args.AddRange(["--resume", request.ResumeId]);

                break;
            case Agy:
                if (request.FullAutonomy) args.Add("--dangerously-skip-permissions");
                else args.AddRange(["--mode", "plan"]);

                if (request.ResumeId is not null) args.AddRange(["--conversation", request.ResumeId]);

                break;
            default:
                throw new ArgumentException($"Unknown runner '{request.Runner}'", nameof(request));
        }

        if (request.Model is not null) args.AddRange(["--model", request.Model]);
        if (request.Effort is not null) args.AddRange(["--effort", request.Effort]);

        return args;
    }

    /// <summary>
    ///     Runs the CLI to completion. <paramref name="toolCall" /> is called once per tool call the stream reports.
    ///     Cancellation kills the process tree and throws <see cref="OperationCanceledException" />.
    /// </summary>
    public static async Task<ExternalRunResult> RunAsync(ExternalRunRequest request, Action toolCall,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(toolCall);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(request.Executable)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in Arguments(request)) startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // For example a binary removed since discovery, or an argument over the system's size limit.
            return new ExternalRunResult(false, $"{request.Runner} could not start: {ex.Message}", null);
        }

        // The prompt is an argument; an empty stdin keeps the CLI from waiting for more input.
        process.StandardInput.Close();
        using var kill = cancellationToken.Register(() => KillTree(process));

        var stderr = new Queue<string>();
        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                lock (stderr)
                {
                    stderr.Enqueue(line);
                    if (stderr.Count > StderrTailLines) stderr.Dequeue();
                }
            }
        }, CancellationToken.None);

        var parser = new StreamParser(request.Runner);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                var calls = parser.Read(line);
                for (var i = 0; i < calls; i++) toolCall();
            }
        }
        catch
        {
            // Never leave the CLI running unattended.
            KillTree(process);

            throw;
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await stderrTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (parser.Result is { } result) return result;
        string? lastError;
        lock (stderr)
        {
            lastError = stderr.LastOrDefault();
        }

        return new ExternalRunResult(false,
            $"{request.Runner} exited with code {process.ExitCode}" + (lastError is null ? "" : ": " + lastError.Trim()),
            parser.SessionId);
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(true);
        }
        catch (Exception)
        {
            // Already exited, or a descendant could not be killed; this runs from a cancellation callback, so it never throws.
        }
    }

    /// <summary>
    ///     Reads one runner's stream-json lines: tool calls as they happen, then the final result.
    /// </summary>
    internal sealed class StreamParser(string runner)
    {
        public ExternalRunResult? Result { get; private set; }
        public string? SessionId { get; private set; }

        /// <summary>
        ///     Reads one line; returns how many tool calls it reports. A line that is not a JSON object is ignored.
        /// </summary>
        public int Read(string line)
        {
            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(line);
                root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return 0;
            }

            if (root.ValueKind != JsonValueKind.Object) return 0;

            return runner == Claude ? ReadClaude(root) : ReadAgy(root);
        }

        private int ReadClaude(JsonElement root)
        {
            if (String(root, "session_id") is { } session) SessionId = session;
            switch (String(root, "type"))
            {
                case "assistant":
                    return root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                           message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                        ? content.EnumerateArray().Count(block => String(block, "type") == "tool_use")
                        : 0;
                case "result":
                    var isError = root.TryGetProperty("is_error", out var flag) && flag.ValueKind == JsonValueKind.True;
                    var text = String(root, "result") ?? string.Empty;
                    var subtype = String(root, "subtype");
                    Result = isError || subtype is not (null or "success")
                        ? Failed(text, isError && subtype is null or "success" ? "error" : subtype)
                        : new ExternalRunResult(true, text, SessionId);

                    return 0;
                default:
                    return 0;
            }
        }

        private int ReadAgy(JsonElement root)
        {
            if (String(root, "conversation_id") is { } conversation) SessionId = conversation;
            switch (String(root, "event"))
            {
                case "step_update":
                    if (!root.TryGetProperty("step_update", out var step) || step.ValueKind != JsonValueKind.Object) return 0;
                    if (String(step, "conversation_id") is { } stepConversation) SessionId = stepConversation;

                    return String(step, "state") == "DONE" &&
                           String(step, "step_type") is { } type && type is not ("user_input" or "agent_response")
                        ? 1
                        : 0;
                case "result":
                    if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object) return 0;
                    if (String(result, "conversation_id") is { } resultConversation) SessionId = resultConversation;
                    var text = String(result, "response") ?? string.Empty;
                    var status = String(result, "status");
                    Result = status == "SUCCESS" ? new ExternalRunResult(true, text, SessionId) : Failed(text, status);

                    return 0;
                default:
                    return 0;
            }
        }

        private ExternalRunResult Failed(string text, string? status)
        {
            var first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? string.Empty;

            return new ExternalRunResult(false,
                first.Length > 0 ? first : $"{runner} reported {(status is null or "error" ? "an error" : "status " + status)}", SessionId);
        }

        private static string? String(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
    }
}