using System.Text;
using System.Text.Json;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public sealed class JsonLinesOutput
{
    // The stdout contract (docs/jsonl-output.md) is versioned independently of sessions and diagnostics.
    private const int _SchemaVersion = 1;

    private readonly Lock _lock = new();
    private readonly StringBuilder _responseReasoning = new();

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

    public void ToolCallStarted(ToolCallStarted call, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        Write(agentId == null, ToolCallEvent(call.Context, call.Function, call.Arguments, agentId));
    }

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
            // Blocked or invalid calls skip ToolCallStarted, but every result needs a matching call.
            Write(agentId == null, ToolCallEvent(call.Context, call.Function, call.Arguments, agentId), result);
        }
    }

    // These committed calls never reached the tool invoker, so only the model's original arguments are available.
    public void CallNotExecuted(FunctionCallContent call, string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        var toolCall = new JsonLineToolCallEvent(call.CallId, call.Name, MeaiJson.ArgumentsToRecordedElement(call.Arguments), agentId);
        var result = new JsonLineToolResultEvent(call.CallId, "notExecuted", TurnLoop.NotExecutedResult, agentId);
        Write(agentId == null, toolCall, result);
    }

    public void ResponseText(string delta)
    {
        lock (_lock)
        {
            _responseText.Append(delta);
        }
    }

    public void ResponseReasoning(string delta)
    {
        lock (_lock)
        {
            _responseReasoning.Append(delta);
        }
    }

    // Rejected repair attempts must not leak into the next assistant event.
    public void ResponseDiscarded()
    {
        lock (_lock)
        {
            _responseText.Clear();
            _responseReasoning.Clear();
        }
    }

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

    // A chat message can wake a child without a parent tool call.
    public void SubagentStart(string agentId, string? parentCallId, string description, string profile, long? wokenBy = null)
    {
        Write(new JsonLineSubagentStartEvent(agentId, parentCallId, description, profile, wokenBy));
    }

    public void SubagentFinish(string agentId, string outcome, int toolCalls)
    {
        Write(new JsonLineSubagentFinishEvent(agentId, outcome, toolCalls));
    }

    public void Usage(ProviderCallRecord record, string? agentId = null) => Usage(record, agentId, null);

    internal void Usage(ProviderCallRecord record, string? agentId, UsageRecord? usage)
    {
        ArgumentNullException.ThrowIfNull(record);
        Write(new JsonLineUsageEvent(
            usage?.Model ?? record.Model,
            record.Outcome,
            record.FinishReason,
            UsageRecord.Count(record.InputTokens),
            UsageRecord.Count(record.CachedInputTokens),
            UsageRecord.Count(record.OutputTokens),
            UsageRecord.Count(record.ReasoningTokens),
            UsageRecord.Count(record.CacheWriteTokens),
            usage?.CostUsd,
            usage?.RateVersion,
            usage?.RequestId,
            usage?.SessionId,
            usage?.Profile,
            usage?.Provider,
            usage?.Purpose,
            agentId));
    }

    public void Handoff(string file, string from, string to)
    {
        Write(new JsonLineHandoffEvent(file, from, to));
    }

    public void Goal(string verdict, string reason, int turns)
    {
        Write(new JsonLineGoalEvent(verdict, reason, turns));
    }

    public void QuestionAsked(string agentId, string? callId, string question)
    {
        Write(new JsonLineQuestionAskedEvent(agentId, callId, question));
    }

    public void QuestionResolved(string agentId, string? callId, string source, string? answer)
    {
        Write(new JsonLineQuestionResolvedEvent(agentId, callId, source, answer));
    }

    public void Result(string text)
    {
        Close(new JsonLineResultEvent(text), isResult: true);
    }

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

            // A new outcome must not throw inside the tool observer.
            _ => JsonNamingPolicy.CamelCase.ConvertName(outcome.ToString())
        };
    }

    private void Write(params ReadOnlySpan<JsonLineEvent> events)
    {
        Write(rootToolEvent: false, events);
    }

    // A tool can run before the response commits, but the assistant event must precede its first root tool event.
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

    // Callers must hold _lock through the state check and the write.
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
