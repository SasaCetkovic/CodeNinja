using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Agents;

public sealed record ExternalRunRequest(
    string Runner,
    string Executable,
    string Prompt,
    bool FullAutonomy,
    string WorkingDirectory,
    string? Model = null,
    string? Effort = null,
    string? SystemPrompt = null,
    string? ResumeId = null,
    IReadOnlyList<string>? Tools = null,
    string? SessionName = null,
    IReadOnlyList<string>? AdditionalDirectories = null)
{
    internal Action? Started { get; init; }
}

public sealed record ExternalRunResult(bool Succeeded, string Text, string? SessionId);

public static class ExternalRunner
{
    public const string Claude = HarnessProviders.Claude;
    public const string Agy = HarnessProviders.Agy;
    public const string Codex = HarnessProviders.Codex;
    public const string Opencode = HarnessProviders.Opencode;

    private const int _StderrTailLines = 20;

    // Scheduled tasks can outlive the child, and worktrees move changes outside the root the parent tracks.
    private const string _ClaudeDisallowedTools = "CronCreate,CronDelete,CronList,ScheduleWakeup,RemoteTrigger,EnterWorktree,ExitWorktree";

    private const string _McpToolPrefix = "mcp__";

    private const string _BashTool = "Bash";

    private const string _ExitPlanModeTool = "ExitPlanMode";

    public static bool IsKnown(string? runner)
    {
        return runner is Claude or Agy or Codex or Opencode;
    }

    private static IReadOnlyList<string> Arguments(ExternalRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        switch (request.Runner)
        {
            case Codex:
                return CodexArguments(request);
            case Opencode:
                return OpencodeArguments(request);
        }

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

        AddModelAndEffort(request, args);

        return args;
    }

    public static IReadOnlyList<string> InteractiveClaudeArguments(ExternalRunRequest request, string claudeSessionId, bool resume, string settingsJson)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(claudeSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsJson);
        if (request.Runner != Claude)
        {
            throw new ArgumentException($"Only {Claude} runs interactively, not '{request.Runner}'", nameof(request));
        }

        var args = new List<string> { resume ? "--resume" : "--session-id", claudeSessionId };
        AddClaudeFlags(request, args, interactive: true);
        AddModelAndEffort(request, args);
        args.AddRange(["--settings", settingsJson]);

        return args;
    }

    public static IReadOnlyList<string> InteractiveAgyArguments(ExternalRunRequest request, string hookFolder)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(hookFolder);
        if (request.Runner != Agy)
        {
            throw new ArgumentException($"Expected an agy runner, not '{request.Runner}'", nameof(request));
        }

        // The hooks belong to this pane, not to a shared server or to the user's workspace.
        List<string> args = ["--no-server", "--add-dir", hookFolder];
        foreach (var directory in request.AdditionalDirectories ?? [])
        {
            args.AddRange(["--add-dir", directory]);
        }

        AddAgyArguments(request, args);
        AddModelAndEffort(request, args);
        // Never interpret agent input as a slash command or shell escape.
        var prefix = request.ResumeId is null ? "CodeNinja task:\n" : "CodeNinja chat wake:\n";
        args.AddRange(["-i", prefix + request.Prompt]);

        return args;
    }

    public static bool LeavesOutBash(IReadOnlyList<string>? tools)
    {
        return tools is not null && !tools.Contains(_BashTool, StringComparer.Ordinal);
    }

    private static void AddModelAndEffort(ExternalRunRequest request, List<string> args)
    {
        if (request.Model is not null)
        {
            args.AddRange(["--model", request.Model]);
        }

        if (request.Effort is not null)
        {
            args.AddRange(["--effort", request.Effort]);
        }
    }

    private static List<string> CodexArguments(ExternalRunRequest request)
    {
        var args = new List<string> { "exec" };
        if (request.ResumeId is not null)
        {
            args.AddRange(["resume", request.ResumeId]);
        }

        args.AddRange(["--json", "--skip-git-repo-check"]);
        if (request.Model is not null)
        {
            args.AddRange(["-m", request.Model]);
        }

        if (request.Effort is not null)
        {
            args.AddRange(["-c", "model_reasoning_effort=" + request.Effort]);
        }

        // codex exec resume doesn't accept --add-dir.
        if (request.ResumeId is null && request.AdditionalDirectories is { Count: > 0 } dirs)
        {
            foreach (var dir in dirs)
            {
                args.AddRange(["--add-dir", dir]);
            }
        }

        // codex exec resume has no --sandbox option, so the sandbox is a config override in both forms.
        args.AddRange(request.FullAutonomy ? ["--dangerously-bypass-approvals-and-sandbox"] : ["-c", "sandbox_mode=\"read-only\""]);
        args.Add(Prompt(request));

        return args;
    }

    private static List<string> OpencodeArguments(ExternalRunRequest request)
    {
        var args = new List<string> { "run", "--format", "json" };
        if (request.ResumeId is not null)
        {
            args.AddRange(["--session", request.ResumeId]);
        }

        // The effort is a variant of the model, so it needs one. One --model=<value> argument, so a value that starts
        // with '-' is still the model and never an option.
        if (request.Model is not null)
        {
            args.Add("--model=" + (request.Effort is null ? request.Model : request.Model + "#" + request.Effort));
        }

        args.AddRange(request.FullAutonomy ? ["--auto"] : ["--agent", "plan"]);
        args.Add(Prompt(request));

        return args;
    }

    private static string Prompt(ExternalRunRequest request)
    {
        var prompt = request.Runner is Agy or Codex or Opencode && request.ResumeId is null && !string.IsNullOrWhiteSpace(request.SystemPrompt)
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
        AddClaudeFlags(request, args, interactive: false);
        if (request.ResumeId is not null)
        {
            args.AddRange(["--resume", request.ResumeId]);
        }
    }

    private static void AddClaudeFlags(ExternalRunRequest request, List<string> args, bool interactive)
    {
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

        if (!string.IsNullOrWhiteSpace(request.SessionName))
        {
            args.AddRange(["--name", request.SessionName]);
        }

        var disallowed = _ClaudeDisallowedTools;
        if (interactive && !request.FullAutonomy)
        {
            // ExitPlanMode waits for approval without firing Stop. Approval would let the child edit.
            disallowed += "," + _ExitPlanModeTool;
        }

        if (request.Tools is { } tools)
        {
            var passed = tools.Where(IsPassableClaudeTool).ToList();
            if (interactive && LeavesOutBash(tools))
            {
                // Session chat needs Bash. A hook limits it to codeninja-chat.
                passed.Add(_BashTool);
            }

            args.AddRange(["--tools", string.Join(',', passed)]);
            // --tools only limits built-ins. The deny list takes precedence, so MCP tools are all or nothing.
            if (!tools.Any(IsMcpTool))
            {
                disallowed += "," + _McpToolPrefix + "*";
            }
        }

        if (request.AdditionalDirectories is { Count: > 0 } dirs)
        {
            foreach (var dir in dirs)
            {
                args.AddRange(["--add-dir", dir]);
            }
        }

        args.AddRange(["--disallowed-tools", disallowed]);
    }

    // Claude splits --tools on commas and whitespace, so a single name could grant multiple tools.
    private static bool IsPassableClaudeTool(string name)
    {
        return !IsMcpTool(name) && !name.Contains(',') && !name.Any(char.IsWhiteSpace);
    }

    private static bool IsMcpTool(string name)
    {
        return name.StartsWith(_McpToolPrefix, StringComparison.Ordinal);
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

        // Inside Herdr the pane's variables would make the CLI's own Herdr integration report into CodeNinja's pane.
        foreach (var variable in HerdrSettings.PaneVariables)
        {
            startInfo.Environment.Remove(variable);
        }

        // The prompt is an argument; an empty stdin keeps the CLI from waiting for more input.
        var output = new RunOutput(new StreamParser(request.Runner), toolCall);
        ProcessRunResult run;
        try
        {
            run = await ProcessRunner.RunAsync(
                startInfo,
                new ProcessRunOptions(MaxCapturedChars: 0, OnStdoutLine: output.OnStdoutLine, OnStderrLine: output.OnStderrLine) { OnStarted = request.Started },
                cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException && !output.CallbackFailed)
        {
            // For example a binary removed since discovery, or an argument over the system's size limit.
            return new ExternalRunResult(Succeeded: false, $"{request.Runner} could not start: {ex.Message}", null);
        }

        if (output.Parser.Finish(run.ExitCode) is { } result)
        {
            return result;
        }

        var lastError = output.LastError();

        return new ExternalRunResult(
            Succeeded: false,
            $"{request.Runner} exited with code {run.ExitCode}" + (lastError is null ? "" : ": " + lastError.Trim()),
            output.Parser.SessionId);
    }

    private sealed class RunOutput(StreamParser parser, Action toolCall)
    {
        private readonly Queue<string> _stderr = new();

        public StreamParser Parser { get; } = parser;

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
                // ProcessRunner rethrows callback errors, which RunAsync must not mistake for startup failures.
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

        public string? LastError()
        {
            lock (_stderr)
            {
                return _stderr.LastOrDefault();
            }
        }
    }

    internal sealed class StreamParser(string runner)
    {
        private string? _lastMessage;

        // Codex can still complete the turn after an error event.
        private string? _pendingError;

        // OpenCode has no result event, so we need the last message's parts at exit.
        private readonly Dictionary<string, List<KeyValuePair<string, string>>> _messageTexts = new(StringComparer.Ordinal);

        private string? _lastTextMessage;

        public ExternalRunResult? Result { get; private set; }
        public string? SessionId { get; private set; }

        public ExternalRunResult? Finish(int? exitCode)
        {
            if (Result is not null)
            {
                return Result;
            }

            if (runner == Codex && _pendingError is not null)
            {
                return Failed(_pendingError, null);
            }

            if (runner != Opencode || exitCode != 0)
            {
                return null;
            }

            return Answer(_lastTextMessage is null ? null : string.Concat(_messageTexts[_lastTextMessage].Select(part => part.Value)));
        }

        public int Read(string line)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                return 0;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return 0;
                }

                return runner switch
                {
                    Claude => ReadClaude(root),
                    Codex => ReadCodex(root),
                    Opencode => ReadOpencode(root),
                    _ => ReadAgy(root)
                };
            }
        }

        private int ReadCodex(JsonElement root)
        {
            switch (StringProperty(root, "type"))
            {
                case "thread.started":
                    SessionId = StringProperty(root, "thread_id") ?? SessionId;

                    return 0;
                case "item.completed":
                    return ReadCodexItem(root);
                case "turn.completed":
                    Result = Answer(_lastMessage);

                    return 0;
                case "turn.failed":
                    Result = Failed(root.TryGetProperty("error", out var error) ? StringProperty(error, "message") ?? string.Empty : string.Empty, null);

                    return 0;
                case "error":
                    _pendingError ??= StringProperty(root, "message") ?? string.Empty;

                    return 0;
                default:
                    return 0;
            }
        }

        private int ReadCodexItem(JsonElement root)
        {
            if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            switch (StringProperty(item, "type"))
            {
                case "agent_message":
                    _lastMessage = StringProperty(item, "text") ?? string.Empty;

                    return 0;
                case "reasoning" or "todo_list" or "error" or null:
                    return 0;
                default:
                    return 1;
            }
        }

        private int ReadOpencode(JsonElement root)
        {
            if (StringProperty(root, "sessionID") is { } session)
            {
                SessionId = session;
            }

            root.TryGetProperty("part", out var part);
            switch (StringProperty(root, "type"))
            {
                case "tool_use":
                    return part.ValueKind == JsonValueKind.Object && part.TryGetProperty("state", out var state) &&
                           StringProperty(state, "status") is "completed" or "error"
                        ? 1
                        : 0;
                case "text":
                    ReadOpencodeText(part);

                    return 0;
                case "error":
                    Result ??= Failed(OpencodeError(root), null);

                    return 0;
                default:
                    return 0;
            }
        }

        private void ReadOpencodeText(JsonElement part)
        {
            if (StringProperty(part, "messageID") is not { } message || StringProperty(part, "text") is not { } text)
            {
                return;
            }

            if (!_messageTexts.TryGetValue(message, out var parts))
            {
                _messageTexts[message] = parts = [];
            }

            // OpenCode can repeat a part ID with updated text. Appending it would duplicate the answer.
            var id = StringProperty(part, "id") ?? parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var index = parts.FindIndex(p => p.Key == id);
            if (index >= 0)
            {
                parts[index] = new KeyValuePair<string, string>(id, text);
            }
            else
            {
                parts.Add(new KeyValuePair<string, string>(id, text));
            }

            // An empty final message must not promote an earlier progress report to the answer.
            _lastTextMessage = message;
        }

        private static string OpencodeError(JsonElement root)
        {
            if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            if (StringProperty(error, "message") is { } message)
            {
                return message;
            }

            return error.TryGetProperty("data", out var data) && StringProperty(data, "message") is { } dataMessage
                ? dataMessage
                : StringProperty(error, "name") ?? StringProperty(error, "type") ?? string.Empty;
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
                : Answer(text);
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
            Result = status == "SUCCESS" ? Answer(text) : Failed(text, status);
        }

        private ExternalRunResult Answer(string? text)
        {
            return string.IsNullOrWhiteSpace(text)
                ? new ExternalRunResult(Succeeded: false, $"{runner} reported no answer", SessionId)
                : new ExternalRunResult(Succeeded: true, text, SessionId);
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

        private static string? StringProperty(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
    }
}
