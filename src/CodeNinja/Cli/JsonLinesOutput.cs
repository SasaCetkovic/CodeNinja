using System.Text;
using System.Text.Json;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     The stdout event stream of a one-shot run with <c>--output-format jsonl</c> (docs/jsonl-output.md): one compact
///     camelCase JSON object per line, each with a <c>type</c>, written whole under one lock so parallel children never
///     interleave. It is its own versioned schema (<see cref="_SchemaVersion" />), apart from the session file and the
///     diagnostics log. Nothing is written before <see cref="Start" />; after <see cref="Result" /> or <see cref="Error" />
///     the stream is closed and every later write is dropped. Display-only: nothing here reaches the model.
///     A root model response's <c>assistant</c> event comes before its first root tool event: the response's streamed text
///     and reasoning are held until a root call starts or completes, or the response commits, whichever is first.
///     A call the turn loop commits as not executed gets its <c>toolCall</c> and a <c>notExecuted</c> <c>toolResult</c>
///     (<see cref="CallNotExecuted" />), so every committed call is on the stream.
/// </summary>
public sealed class JsonLinesOutput
{
    private const int _SchemaVersion = 1;

    private readonly Lock _lock = new();
    private readonly StringBuilder _responseReasoning = new();

    // The open root model response: what it has streamed so far, and whether its assistant event is written.
    private readonly StringBuilder _responseText = new();

    private readonly TextWriter _stdout;
    private bool _closed;
    private bool _closedByResult;
    private bool _responseWritten;
    private bool _started;

    public JsonLinesOutput(TextWriter stdout)
    {
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
    }

    /// <summary>
    ///     True once the stream was closed by <see cref="Result" />: the run's successful outcome is on stdout.
    ///     False while it is open, before <see cref="Start" />, and after <see cref="Error" />.
    /// </summary>
    public bool ClosedByResult
    {
        get
        {
            lock (_lock)
            {
                return _closedByResult;
            }
        }
    }

    /// <summary>The first event; it opens the stream. A second call is dropped.</summary>
    public void Start(string sessionId, string profile, AgentMode mode)
    {
        lock (_lock)
        {
            if (_started || _closed)
            {
                return;
            }

            _started = true;
            WriteLine(new JsonLineStartEvent(_SchemaVersion, sessionId, profile, mode.ToWire()));
        }
    }

    /// <summary>A call about to run, with the arguments it runs with; <paramref name="agentId" /> names a child.</summary>
    public void ToolCallStarted(ToolCallStarted call, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        Write(agentId == null, ToolCallEvent(call.Context, call.Function, call.Arguments, agentId));
    }

    /// <summary>
    ///     A finished call. A call that never started (gate or <c>PreToolUse</c> block, invalid arguments) gets its
    ///     <c>toolCall</c> line here, right before its <c>toolResult</c>.
    /// </summary>
    public void ToolCallCompleted(ToolCallCompleted call, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        var result = new JsonLineToolResultEvent(call.Context.CallContent?.CallId, OutcomeName(call.Outcome), call.Result, agentId);
        if (call.Started)
        {
            Write(agentId == null, result);
        }
        else
        {
            Write(agentId == null, ToolCallEvent(call.Context, call.Function, call.Arguments, agentId), result);
        }
    }

    /// <summary>
    ///     A call committed as <c>error: not executed</c> (<see cref="TurnLoop.NotExecutedResult" />): it never reached the
    ///     tool path, so its <c>toolCall</c> line, with the arguments the model sent, comes here right before its
    ///     <c>toolResult</c> with the <c>notExecuted</c> outcome.
    /// </summary>
    public void CallNotExecuted(FunctionCallContent call, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        var toolCall = new JsonLineToolCallEvent(call.CallId, call.Name, MeaiJson.ArgumentsToRecordedElement(call.Arguments), agentId);
        var result = new JsonLineToolResultEvent(call.CallId, "notExecuted", TurnLoop.NotExecutedResult, agentId);
        Write(agentId == null, toolCall, result);
    }

    /// <summary>A text delta of the open root model response.</summary>
    public void ResponseText(string delta)
    {
        lock (_lock)
        {
            _responseText.Append(delta);
        }
    }

    /// <summary>A reasoning delta of the open root model response.</summary>
    public void ResponseReasoning(string delta)
    {
        lock (_lock)
        {
            _responseReasoning.Append(delta);
        }
    }

    /// <summary>A rejected repair attempt: what it streamed is dropped and gets no <c>assistant</c> event.</summary>
    public void ResponseDiscarded()
    {
        lock (_lock)
        {
            _responseText.Clear();
            _responseReasoning.Clear();
        }
    }

    /// <summary>
    ///     One committed root model response: its text (possibly empty) and its reasoning text, or null. Writes its
    ///     <c>assistant</c> event unless a root tool event already wrote it, then opens the next response.
    /// </summary>
    public void Assistant(string text, string? reasoning)
    {
        lock (_lock)
        {
            if (!_responseWritten)
            {
                WriteOpen(new JsonLineAssistantEvent(text, reasoning));
            }

            _responseWritten = false;
            _responseText.Clear();
            _responseReasoning.Clear();
        }
    }

    /// <summary>
    ///     A child's run starts: its <c>Agent</c> run, with the spawning call's id, or a wake run, with
    ///     <paramref name="parentCallId" /> null and <paramref name="wokenBy" />, the id of the chat message that woke it.
    /// </summary>
    public void SubagentStart(string agentId, string? parentCallId, string description, string profile, long? wokenBy = null)
    {
        Write(new JsonLineSubagentStartEvent(agentId, parentCallId, description, profile, wokenBy));
    }

    /// <param name="outcome"><c>completed</c>, <c>canceled</c> or <c>failed</c>.</param>
    public void SubagentFinish(string agentId, string outcome, int toolCalls)
    {
        Write(new JsonLineSubagentFinishEvent(agentId, outcome, toolCalls));
    }

    /// <summary>One provider request, including a failed one and each repair attempt.</summary>
    public void Usage(ProviderCallRecord record, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        Write(new JsonLineUsageEvent(
            record.Model,
            record.Outcome,
            record.FinishReason,
            record.InputTokens,
            record.CachedInputTokens,
            record.OutputTokens,
            record.ReasoningTokens,
            agentId));
    }

    /// <summary>
    ///     An automatic handoff: the project-relative handoff <paramref name="file" />, and the session the run left
    ///     and the one it continues in.
    /// </summary>
    public void Handoff(string file, string from, string to)
    {
        Write(new JsonLineHandoffEvent(file, from, to));
    }

    /// <summary>
    ///     One goal check (<c>/goal</c>): its <paramref name="verdict" /> (<c>met</c>, <c>notMet</c> or <c>impossible</c>),
    ///     the check's reason and the goal's checked turns so far, this one included.
    /// </summary>
    public void Goal(string verdict, string reason, int turns)
    {
        Write(new JsonLineGoalEvent(verdict, reason, turns));
    }

    /// <summary>
    ///     A child's <c>RequestInput</c> call put its <paramref name="question" /> to a fork of main:
    ///     <paramref name="agentId" /> is the child's full id and <paramref name="callId" /> the call's id.
    /// </summary>
    public void QuestionAsked(string agentId, string? callId, string question)
    {
        Write(new JsonLineQuestionAskedEvent(agentId, callId, question));
    }

    /// <summary>
    ///     A child's question was settled: its <paramref name="source" /> (<c>fork</c>, <c>default</c>, <c>none</c> or
    ///     <c>canceled</c>) and the <paramref name="answer" /> the child got, null for <c>none</c> and <c>canceled</c>.
    /// </summary>
    public void QuestionResolved(string agentId, string? callId, string source, string? answer)
    {
        Write(new JsonLineQuestionResolvedEvent(agentId, callId, source, answer));
    }

    /// <summary>The final answer text mode prints; it closes the stream.</summary>
    public void Result(string text)
    {
        Close(new JsonLineResultEvent(text), isResult: true);
    }

    /// <summary>A failed or canceled run's last line; it closes the stream.</summary>
    public void Error(string message, bool canceled)
    {
        Close(new JsonLineErrorEvent(message, canceled), isResult: false);
    }

    private static JsonLineToolCallEvent ToolCallEvent(FunctionInvocationContext context, AIFunction function, AIFunctionArguments arguments, string? agentId)
    {
        return new JsonLineToolCallEvent(context.CallContent?.CallId, function.Name, MeaiJson.ArgumentsToRecordedElement(arguments), agentId);
    }

    private static string OutcomeName(ToolCallOutcome outcome)
    {
        return outcome switch
        {
            ToolCallOutcome.Succeeded => "succeeded",
            ToolCallOutcome.Failed => "failed",
            ToolCallOutcome.BlockedByGate => "blockedByGate",
            ToolCallOutcome.BlockedByHook => "blockedByHook",
            ToolCallOutcome.StoppedRepeated => "stoppedRepeated",

            // A member added without a case here: its own name, not an exception inside the tool path's observer.
            _ => JsonNamingPolicy.CamelCase.ConvertName(outcome.ToString())
        };
    }

    private void Write(params ReadOnlySpan<JsonLineEvent> events)
    {
        Write(rootToolEvent: false, events);
    }

    /// <param name="rootToolEvent">
    ///     True for a root call's event, which first writes the open response's
    ///     <c>assistant</c> event when it is not written yet.
    /// </param>
    private void Write(bool rootToolEvent, params ReadOnlySpan<JsonLineEvent> events)
    {
        lock (_lock)
        {
            if (rootToolEvent && !_responseWritten)
            {
                _responseWritten = true;
                WriteOpen(new JsonLineAssistantEvent(_responseText.ToString(), _responseReasoning.Length > 0 ? _responseReasoning.ToString() : null));
            }

            foreach (var item in events)
            {
                WriteOpen(item);
            }
        }
    }

    // Callers hold _lock. Drops the line before Start and after the stream is closed.
    private void WriteOpen(JsonLineEvent item)
    {
        if (_started && !_closed)
        {
            WriteLine(item);
        }
    }

    private void Close(JsonLineEvent last, bool isResult)
    {
        lock (_lock)
        {
            if (!_started || _closed)
            {
                return;
            }

            WriteLine(last);
            _closed = true;
            _closedByResult = isResult;
        }
    }

    // Callers hold _lock, so the event and its line break are one line on stdout.
    private void WriteLine(JsonLineEvent item)
    {
        _stdout.Write(JsonSerializer.Serialize(item, CliJsonContext.Relaxed.JsonLineEvent));
        _stdout.Write('\n');
        _stdout.Flush();
    }
}
