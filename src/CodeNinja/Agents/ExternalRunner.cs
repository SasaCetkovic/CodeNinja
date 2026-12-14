using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Agents;

/// <summary>
///     One run of an external agent CLI in print mode.
/// </summary>
/// <param name="Runner">
///     <see cref="ExternalRunner.Claude" />, <see cref="ExternalRunner.Agy" />, <see cref="ExternalRunner.Codex" /> or
///     <see cref="ExternalRunner.Opencode" />.
/// </param>
/// <param name="Executable">The resolved path of the runner's binary.</param>
/// <param name="Prompt">The task, or a <c>SubagentStop</c> reason when <paramref name="ResumeId" /> is set.</param>
/// <param name="FullAutonomy">
///     True in edit mode: the CLI skips its permission prompts; otherwise it runs in its plan
///     (read-only) mode.
/// </param>
/// <param name="Model">
///     Passed verbatim as <c>--model</c> (<c>-m</c> for codex, and <c>--model=&lt;model&gt;</c> for opencode, where it is
///     <c>provider/model</c>).
/// </param>
/// <param name="Effort">
///     Passed verbatim as <c>--effort</c>; for codex as <c>-c model_reasoning_effort=&lt;effort&gt;</c>, and for opencode
///     as the model's <c>#&lt;effort&gt;</c> variant, so only with a model.
/// </param>
/// <param name="SystemPrompt">The agent type's body.</param>
/// <param name="ResumeId">The session (<c>claude</c>, <c>opencode</c>), conversation (<c>agy</c>) or thread (<c>codex</c>) to continue.</param>
/// <param name="Tools">
///     The agent type's <c>tools</c> allow-list, null for unrestricted; <c>claude</c> passes it as <c>--tools</c>, and the
///     other runners ignore it.
/// </param>
/// <param name="SessionName">
///     The name the CLI's session gets; <c>claude</c> passes it as <c>--name</c>, and the other runners ignore it.
/// </param>
/// <param name="AdditionalDirectories">
///     Additional directories added to the parent session (<c>--add-dir</c>/<c>/add-dir</c>). <c>claude</c> passes each
///     as <c>--add-dir</c> (in print and interactive modes), <c>codex</c> passes each as <c>--add-dir</c> on a new run
///     (<c>codex exec resume</c> does not accept it), and <c>agy</c> and <c>opencode</c> ignore it.
/// </param>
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
    IReadOnlyList<string>? AdditionalDirectories = null);

/// <summary>
///     How an external run ended. <see cref="Text" /> is the final answer when <see cref="Succeeded" />, otherwise the
///     failure's first line.
/// </summary>
public sealed record ExternalRunResult(bool Succeeded, string Text, string? SessionId);

/// <summary>
///     Runs an agent CLI non-interactively and reads its tool calls and final answer: <c>claude -p</c> or <c>agy -p</c> with
///     stream-json output, <c>codex exec --json</c>, or <c>opencode run --format json</c>.
/// </summary>
public static class ExternalRunner
{
    public const string Claude = HarnessProviders.Claude;
    public const string Agy = HarnessProviders.Agy;
    public const string Codex = HarnessProviders.Codex;
    public const string Opencode = HarnessProviders.Opencode;

    private const int _StderrTailLines = 20;

    /// <summary>
    ///     The Claude Code tools every <c>claude</c> run denies: they leave work behind after the one-shot run (cron jobs,
    ///     wakeups, remote routines) or move it out of the project root that the parent tracks (worktrees).
    /// </summary>
    private const string _ClaudeDisallowedTools = "CronCreate,CronDelete,CronList,ScheduleWakeup,RemoteTrigger,EnterWorktree,ExitWorktree";

    private const string _McpToolPrefix = "mcp__";

    private const string _BashTool = "Bash";

    private const string _ExitPlanModeTool = "ExitPlanMode";

    public static bool IsKnown(string? runner)
    {
        return runner is Claude or Agy or Codex or Opencode;
    }

    /// <summary>
    ///     The arguments after the executable.
    /// </summary>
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

    /// <summary>
    ///     The arguments after the executable of an interactive <c>claude</c> (a child in a tmux pane), the print-mode ones
    ///     without <c>-p</c>, <c>--output-format</c>, <c>--verbose</c> or the prompt: <c>--session-id &lt;id&gt;</c>, or
    ///     <c>--resume &lt;id&gt;</c> when <paramref name="resume" />, then the mode flags, <c>--append-system-prompt</c>,
    ///     <c>--name</c>, <c>--tools</c>, <c>--disallowed-tools</c>, <c>--model</c> and <c>--effort</c> as in print mode, and
    ///     <c>--settings &lt;settingsJson&gt;</c> (the hooks). A type's <c>tools</c> list that leaves out <c>Bash</c> gets it
    ///     added, for the session chat's <c>codeninja-chat</c> command, which a hook then allows alone. In plan mode (no
    ///     <see cref="ExternalRunRequest.FullAutonomy" />) the deny list adds <c>ExitPlanMode</c>: its approval question
    ///     would hold the turn with no <c>Stop</c>, and approving it would let the child edit.
    /// </summary>
    /// <param name="request">The run; its <see cref="ExternalRunRequest.Prompt" /> and <see cref="ExternalRunRequest.ResumeId" /> are not used.</param>
    /// <param name="claudeSessionId">The Claude Code session the child runs in, a UUID.</param>
    /// <param name="resume">Whether the session exists already, so it is resumed rather than created.</param>
    /// <param name="settingsJson">The <c>--settings</c> value: a JSON object, which the caller builds.</param>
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

    /// <summary>Whether the type's <c>tools</c> list (null for none) leaves out <c>Bash</c>, so an interactive child gets it for the chat alone.</summary>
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

    /// <summary>
    ///     <c>exec [resume &lt;thread&gt;] --json --skip-git-repo-check [-m M] [-c model_reasoning_effort=E]</c>, the sandbox
    ///     (read-only, or none in edit mode), then the prompt.
    /// </summary>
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

        // codex exec resume accepts neither --sandbox nor --add-dir, so --add-dir is passed on fresh runs only.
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

    /// <summary>
    ///     <c>run --format json [--session S] [--model=M[#E]]</c>, the agent (<c>plan</c>, or <c>--auto</c> in edit mode), then the
    ///     prompt.
    /// </summary>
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

    /// <summary>
    ///     The prompt argument: for a new <c>agy</c> conversation or a new <c>codex</c> or <c>opencode</c> run, the agent
    ///     type's body comes first.
    /// </summary>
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

    /// <summary>
    ///     The <c>claude</c> flags print mode and an interactive child share: the mode, the agent type's body, the session
    ///     name, the tools allow-list (for an <paramref name="interactive" /> child with <c>Bash</c> added when the list
    ///     leaves it out) and the deny list (for an interactive child in plan mode with <c>ExitPlanMode</c> added).
    /// </summary>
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

        // --tools limits only Claude Code's built-in tools, and its deny list beats it, so the CLI cannot keep one MCP
        // tool alone: a list that names an MCP tool keeps all of the CLI's own MCP tools, and a list that names none
        // denies all of them.
        var disallowed = _ClaudeDisallowedTools;
        if (interactive && !request.FullAutonomy)
        {
            disallowed += "," + _ExitPlanModeTool;
        }

        if (request.Tools is { } tools)
        {
            var passed = tools.Where(IsPassableClaudeTool).ToList();
            if (interactive && LeavesOutBash(tools))
            {
                passed.Add(_BashTool);
            }

            args.AddRange(["--tools", string.Join(',', passed)]);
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

    /// <summary>
    ///     Whether <c>--tools</c> can carry <paramref name="name" />: not an MCP tool, and nothing that would split it, a
    ///     <c>,</c> or whitespace.
    /// </summary>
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

        // Inside Herdr the pane's variables would make the CLI's own Herdr integration report into CodeNinja's pane.
        foreach (var variable in HerdrSettings.PaneVariables)
        {
            startInfo.Environment.Remove(variable);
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
    ///     Reads one runner's JSON lines: tool calls as they happen, then the final result. <c>claude</c>, <c>agy</c> and
    ///     <c>codex</c> report the result in the stream; <c>opencode</c> has no result event, so its answer is taken at exit.
    /// </summary>
    internal sealed class StreamParser(string runner)
    {
        /// <summary>codex: the last <c>agent_message</c>'s text, the answer once the turn completes.</summary>
        private string? _lastMessage;

        /// <summary>codex: the message of an <c>error</c> event, the failure unless the turn still completes.</summary>
        private string? _pendingError;

        /// <summary>opencode: the text parts of each message, by part id in arrival order; and the last message with text.</summary>
        private readonly Dictionary<string, List<KeyValuePair<string, string>>> _messageTexts = new(StringComparer.Ordinal);

        private string? _lastTextMessage;

        public ExternalRunResult? Result { get; private set; }
        public string? SessionId { get; private set; }

        /// <summary>
        ///     The run's result once the CLI has exited with <paramref name="exitCode" /> (null when it was killed): what the
        ///     stream reported, else, for codex, an <c>error</c> event's message, and for opencode, the answer at exit code 0.
        ///     Null when the stream tells nothing, so the exit code and the last stderr line describe the failure.
        /// </summary>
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

            if (_lastTextMessage is null)
            {
                return Failed($"{runner} reported no answer", null);
            }

            return new ExternalRunResult(Succeeded: true, string.Concat(_messageTexts[_lastTextMessage].Select(part => part.Value)), SessionId);
        }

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

            return runner switch
            {
                Claude => ReadClaude(root),
                Codex => ReadCodex(root),
                Opencode => ReadOpencode(root),
                _ => ReadAgy(root)
            };
        }

        /// <summary>
        ///     A codex line: <c>thread.started</c> names the thread, each finished item other than a message, reasoning, a
        ///     to-do list or a warning (<c>error</c>) is one tool call, <c>turn.completed</c> ends with the last message, and
        ///     <c>turn.failed</c> or an <c>error</c> event is a failure.
        /// </summary>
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
                    Result = _lastMessage is null
                        ? Failed($"{runner} reported no answer", null)
                        : new ExternalRunResult(Succeeded: true, _lastMessage, SessionId);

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

        /// <summary>
        ///     An opencode line: every event names the session, a finished <c>tool_use</c> (completed or failed) is one tool
        ///     call, each <c>text</c> part is kept by its message, and an <c>error</c> event is a failure.
        /// </summary>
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

            // A part reported again replaces its earlier text in place.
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

            if (text.Length > 0)
            {
                _lastTextMessage = message;
            }
        }

        /// <summary>An opencode <c>error</c> event's message: <c>error.message</c>, else <c>error.data.message</c>, else its name.</summary>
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
