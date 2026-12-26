using CodeNinja.Agents;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _ForkToolRejected = "A side fork requested a tool instead of a text-only reply.";
    private readonly SemaphoreSlim _questionForks = new(1, 1);

    // Keep the same tool schema in every session even though the gate blocks root calls.
    private static ToolFunction RootRequestInputTool()
    {
        return RequestInputTool.Create((_, _) => Task.FromResult(RequestInputTool.RootBlockedResult));
    }

    private ToolFunction ChildRequestInputTool(string agent, string childSessionId, string description, string prompt, ModeGate gate, ChatRoom room)
    {
        var asker = new QuestionAsker(agent, childSessionId, description, prompt, gate, room);

        return RequestInputTool.Create((question, cancellationToken) => AskForkAsync(asker, question, cancellationToken));
    }

    private async Task<string> AskForkAsync(QuestionAsker asker, string question, CancellationToken cancellationToken)
    {
        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
        var jsonLines = JsonLines;
        jsonLines?.QuestionAsked(asker.ChildSessionId, callId, question);
        var recordId = StoreQuestion(asker, question);
        try
        {
            await _questionForks.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ResolveQuestion(asker, recordId, "canceled", null);
            SettleQuestion(jsonLines, asker, callId, recordId, null, null, "canceled", null, null, null);
            throw;
        }

        string? verdictName = null;
        string? detail = null;
        string? escalate = null;
        var canceled = false;
        OpenQuestion? asking = null;
        string source;
        string? answer;
        string result;
        try
        {
            QuestionVerdict? verdict = null;
            ForkTurn? fork = null;
            try
            {
                // On Ctrl+C the previous request can release the semaphore before our wait sees cancellation.
                cancellationToken.ThrowIfCancellationRequested();
                fork = await RequestForkAsync(asker, question, jsonLines, cancellationToken);
                verdict = QuestionFork.Parse(fork.Reply);
                verdictName = verdict?.Wire ?? "unparsable";
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                verdictName = "failed";
                detail = DisplayText.OneLine($"{ex.GetType().Name}: {ContextOverflow.FailureMessage(ex)}");
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                canceled = true;
            }

            if (verdict is { Kind: QuestionVerdictKind.AskUser } && fork is not null && !canceled)
            {
                (asking, detail, escalate) = await AskUserAsync(asker, recordId, verdict, fork, cancellationToken);
                canceled = asking is null && cancellationToken.IsCancellationRequested;
            }

            (source, answer, result) = verdict switch
            {
                _ when canceled => ("canceled", null, string.Empty),
                { Kind: QuestionVerdictKind.Answer } => ("fork", verdict.Text, QuestionFork.ForkResult(verdict.Text)),
                { Default: { } option } when escalate == InputEscalatePoint.KeepDefault => ("default", option, QuestionPane.KeptDefaultResult(option)),
                { Default: { } option } => ("default", option, QuestionFork.DefaultResult(option)),
                _ => ("none", (string?)null, QuestionFork.DecideYourselfResult)
            };

            // Resolve before releasing the semaphore so the next fork sees this answer.
            if (asking is null)
            {
                ResolveQuestion(asker, recordId, source, answer);
            }
        }
        finally
        {
            _questionForks.Release();
        }

        // The user may take minutes: other questions' fork requests run meanwhile.
        if (asking is not null)
        {
            return await AnswerInPaneAsync(asking, asker, jsonLines, callId, recordId, escalate, cancellationToken);
        }

        if (canceled)
        {
            SettleQuestion(jsonLines, asker, callId, recordId, verdictName, escalate, "canceled", null, null, null);
            cancellationToken.ThrowIfCancellationRequested();
        }

        SettleQuestion(jsonLines, asker, callId, recordId, verdictName, escalate, source, null, answer, detail);

        return result;
    }

    // A full or unwritable chat must not prevent the child from getting an answer.
    private long? StoreQuestion(QuestionAsker asker, string question)
    {
        var stored = asker.Room.Chat.AddQuestion(asker.Agent, question);
        if (stored.WriteFailed)
        {
            LogChat("writeFailed", asker.Agent, null, stored.Error);
        }

        return stored.Message?.Id;
    }

    private void ResolveQuestion(QuestionAsker asker, long? recordId, string source, string? answer)
    {
        if (recordId is not { } id)
        {
            return;
        }

        var resolved = asker.Room.Chat.Resolve(id, source, answer);
        if (resolved.WriteFailed)
        {
            LogChat("writeFailed", asker.Agent, id, resolved.Error);
        }
    }

    private async Task<ForkTurn> RequestForkAsync(QuestionAsker asker, string question, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        var prompt = QuestionFork.Prompt(asker.Agent, asker.Description, asker.Prompt, asker.Room.Chat.ResolvedQuestions(), question);
        var messages = ForkHistory();
        messages.Add(new ChatMessage(ChatRole.User, prompt));

        return new ForkTurn(prompt, await SendForkAsync(asker.ChildSessionId, messages, jsonLines, cancellationToken));
    }

    private List<ChatMessage> ForkHistory()
    {
        var messages = new List<ChatMessage> { _currentPrefix };
        messages.AddRange(ReasoningStripper.Strip(Session.ForkSnapshot(), ProtocolClientSupport.OriginFor(CurrentProfile)));

        return messages;
    }

    private async Task<string> SendForkAsync(string? childSessionId, List<ChatMessage> messages, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        // Match main's tools and tool choice for prompt caching. Bypass the function-invoking pipeline entirely.
        var options = new ChatOptions { Tools = Tools.ToList() };
        // Disposing this wrapper would also dispose main's provider.
        var ledger = Session.Usage;
        var profile = CurrentProfile;
        var purpose = childSessionId == null ? "chatFork" : "questionFork";
        var client = WithRootHistory(_providerPipelines.Diagnostics(_provider, record => RecordUsage(ledger, profile, record, purpose, childSessionId, jsonLines)));
        var response = await client.GetResponseAsync(messages, options, cancellationToken);
        if (response.FinishReason == ChatFinishReason.ToolCalls || response.Messages.Any(m => m.Contents.Any(c => c is FunctionCallContent)))
        {
            throw new InvalidOperationException(_ForkToolRejected);
        }

        return response.Text;
    }

    private void SettleQuestion(JsonLinesOutput? jsonLines, QuestionAsker asker, string? callId, long? recordId, string? verdict, string? escalate,
        string source, int? followUps, string? answer, string? detail)
    {
        jsonLines?.QuestionResolved(asker.ChildSessionId, callId, source, answer);
        using var scope = _logger.BeginScope(_logContext);
        _logger.QuestionSettled(recordId, asker.Agent, callId, verdict, escalate, source, followUps, detail);
    }

    private sealed record QuestionAsker(string Agent, string ChildSessionId, string Description, string Prompt, ModeGate Gate, ChatRoom Room)
    {
        // A wake run may have changed the child's mode since the tool was bound.
        public string Mode => Gate.Mode.ToWire();
    }

    private sealed record ForkTurn(string Prompt, string Reply);
}
