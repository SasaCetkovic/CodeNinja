using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;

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

    private const int _StderrTailLines = 20;

    public static bool IsKnown(string? runner)
    {
        return runner is Claude or Agy;
    }

    /// <summary>
    ///     The arguments after the executable.
    /// </summary>
    private static IReadOnlyList<string> Arguments(ExternalRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var args = new List<string> { "-p", Prompt(request), "--output-format", "stream-json" };
        switch (request.Runner)
        {
            case Claude:
                AddClaudeArguments(request, args);

                break;
            case Agy:
                AddAgyArguments(request, args);

                break;
            default:
                throw new ArgumentException($"Unknown runner '{request.Runner}'", nameof(request));
        }

        if (request.Model is not null)
        {
            args.AddRange(["--model", request.Model]);
        }

        if (request.Effort is not null)
        {
            args.AddRange(["--effort", request.Effort]);
        }

        return args;
    }

    /// <summary>The prompt argument: for a new <c>agy</c> conversation, the agent type's body comes first.</summary>
    private static string Prompt(ExternalRunRequest request)
    {
        var prompt = request.Runner == Agy && request.ResumeId is null && !string.IsNullOrWhiteSpace(request.SystemPrompt)
            ? request.SystemPrompt.Trim() + "\n\n" + request.Prompt
            : request.Prompt;

        // A leading space keeps a prompt that starts with '-' from being read as an option.
        if (prompt.StartsWith('-'))
        {
            prompt = " " + prompt;
        }

        return prompt;
    }

    private static void AddClaudeArguments(ExternalRunRequest request, List<string> args)
    {
        args.Add("--verbose");
        if (request.FullAutonomy)
        {
            args.Add("--dangerously-skip-permissions");
        }
        else
        {
            args.AddRange(["--permission-mode", "plan"]);
        }

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            args.AddRange(["--append-system-prompt", request.SystemPrompt]);
        }

        if (request.ResumeId is not null)
        {
            args.AddRange(["--resume", request.ResumeId]);
        }
    }

    private static void AddAgyArguments(ExternalRunRequest request, List<string> args)
    {
        if (request.FullAutonomy)
        {
            args.Add("--dangerously-skip-permissions");
        }
        else
        {
            args.AddRange(["--mode", "plan"]);
        }

        if (request.ResumeId is not null)
        {
            args.AddRange(["--conversation", request.ResumeId]);
        }
    }

    /// <summary>
    ///     Runs the CLI to completion. <paramref name="toolCall" /> is called once per tool call the stream reports.
    ///     Cancellation kills the process tree and throws <see cref="OperationCanceledException" />.
    /// </summary>
    public static async Task<ExternalRunResult> RunAsync(ExternalRunRequest request, Action toolCall, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(toolCall);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(request.Executable)
        {
            WorkingDirectory = request.WorkingDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in Arguments(request))
        {
            startInfo.ArgumentList.Add(arg);
        }

        // The prompt is an argument; an empty stdin keeps the CLI from waiting for more input. Stdout is parsed line by
        // line as it arrives; only the last stderr lines are kept, for a failure without a result.
        var output = new RunOutput(new StreamParser(request.Runner), toolCall);
        ProcessRunResult run;
        try
        {
            run = await ProcessRunner.RunAsync(
                startInfo,
                new ProcessRunOptions(MaxCapturedChars: 0, OnStdoutLine: output.OnStdoutLine, OnStderrLine: output.OnStderrLine),
                cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException && !output.CallbackFailed)
        {
            // For example a binary removed since discovery, or an argument over the system's size limit.
            return new ExternalRunResult(Succeeded: false, $"{request.Runner} could not start: {ex.Message}", null);
        }

        if (output.Parser.Result is { } result)
        {
            return result;
        }

        var lastError = output.LastError();

        return new ExternalRunResult(
            Succeeded: false,
            $"{request.Runner} exited with code {run.ExitCode}" + (lastError is null ? "" : ": " + lastError.Trim()),
            output.Parser.SessionId);
    }

    /// <summary>
    ///     One run's output callbacks: each stdout line goes to the parser, and every tool call it reports to the caller's
    ///     callback; the last stderr lines are kept.
    /// </summary>
    private sealed class RunOutput(StreamParser parser, Action toolCall)
    {
        private readonly Queue<string> _stderr = new();

        public StreamParser Parser { get; } = parser;

        /// <summary>Whether a stdout callback threw, so the failure the runner reports is no start failure.</summary>
        public bool CallbackFailed { get; private set; }

        public ValueTask OnStdoutLine(string line)
        {
            try
            {
                var calls = Parser.Read(line);
                for (var i = 0; i < calls; i++)
                {
                    toolCall();
                }
            }
            catch
            {
                // The runner kills the CLI and rethrows this once it is gone; it is no start failure.
                CallbackFailed = true;

                throw;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnStderrLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return ValueTask.CompletedTask;
            }

            lock (_stderr)
            {
                _stderr.Enqueue(line);
                if (_stderr.Count > _StderrTailLines)
                {
                    _stderr.Dequeue();
                }
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>The last nonblank stderr line; null when there was none.</summary>
        public string? LastError()
        {
            lock (_stderr)
            {
                return _stderr.LastOrDefault();
            }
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

            if (root.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            return runner == Claude ? ReadClaude(root) : ReadAgy(root);
        }

        private int ReadClaude(JsonElement root)
        {
            if (StringProperty(root, "session_id") is { } session)
            {
                SessionId = session;
            }

            switch (StringProperty(root, "type"))
            {
                case "assistant":
                    return ToolUseCount(root);
                case "result":
                    ReadClaudeResult(root);

                    return 0;
                default:
                    return 0;
            }
        }

        /// <summary>The <c>tool_use</c> blocks in an <c>assistant</c> line's message content.</summary>
        private static int ToolUseCount(JsonElement root)
        {
            return root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object &&
                   message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                ? content.EnumerateArray().Count(block => StringProperty(block, "type") == "tool_use")
                : 0;
        }

        private void ReadClaudeResult(JsonElement root)
        {
            var isError = root.TryGetProperty("is_error", out var flag) && flag.ValueKind == JsonValueKind.True;
            var text = StringProperty(root, "result") ?? string.Empty;
            var subtype = StringProperty(root, "subtype");
            Result = isError || subtype is not (null or "success")
                ? Failed(text, isError && subtype is null or "success" ? "error" : subtype)
                : new ExternalRunResult(Succeeded: true, text, SessionId);
        }

        private int ReadAgy(JsonElement root)
        {
            if (StringProperty(root, "conversation_id") is { } conversation)
            {
                SessionId = conversation;
            }

            switch (StringProperty(root, "event"))
            {
                case "step_update":
                    return ReadAgyStep(root);
                case "result":
                    ReadAgyResult(root);

                    return 0;
                default:
                    return 0;
            }
        }

        /// <summary>Reads a <c>step_update</c> event; a finished step other than user input or the agent's answer is a tool call.</summary>
        private int ReadAgyStep(JsonElement root)
        {
            if (!root.TryGetProperty("step_update", out var step) || step.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            if (StringProperty(step, "conversation_id") is { } stepConversation)
            {
                SessionId = stepConversation;
            }

            return StringProperty(step, "state") == "DONE" &&
                   StringProperty(step, "step_type") is { } type && type is not ("user_input" or "agent_response")
                ? 1
                : 0;
        }

        private void ReadAgyResult(JsonElement root)
        {
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (StringProperty(result, "conversation_id") is { } resultConversation)
            {
                SessionId = resultConversation;
            }

            var text = StringProperty(result, "response") ?? string.Empty;
            var status = StringProperty(result, "status");
            Result = status == "SUCCESS" ? new ExternalRunResult(Succeeded: true, text, SessionId) : Failed(text, status);
        }

        private ExternalRunResult Failed(string text, string? status)
        {
            var message = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? string.Empty;

            if (message.Length == 0)
            {
                message = $"{runner} reported {(status is null or "error" ? "an error" : "status " + status)}";
            }

            return new ExternalRunResult(Succeeded: false, message, SessionId);
        }

        /// <summary>The string value of <paramref name="element" />'s property <paramref name="name" />; null when it has none.</summary>
        private static string? StringProperty(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
    }
}
