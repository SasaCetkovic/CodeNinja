using CodeNinja.Agents;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     Sub-agent questions (<c>RequestInput</c>): every session's tools carry the tool, the gate blocks it for the root, and
///     each CodeNinja child gets an instance bound to it. A child's question is put to an ephemeral fork of main: one
///     request on main's current provider with main's stable prefix and committed history as its next request sends them
///     (as its last one did, unless <c>/profile</c> switched since) and main's tools with <c>tool_choice: none</c>, then
///     one user message with the asker, its <c>Agent</c> call, the session chat's resolved question records and the
///     question. Nothing of it runs a hook or a tool, is committed to main's transcript or session file, or moves main's
///     prompt-token meter. Fork requests run one at a time, a pane's follow-ups (<c>ReplQuestionPane</c>) included. A
///     question the fork wants the user to answer goes to a question pane when one is possible, the chat window's budget
///     allows and <c>input.escalate</c> does not keep the recommended default; otherwise it gets the fork's recommended
///     default, or "decide yourself". Each question is a record in the child's session chat, stored when asked; a question
///     that gets no pane is resolved before the next fork request may start, so that request lists it, and one in a pane
///     when it settles. A record that cannot be stored never changes the call's result.
/// </summary>
public partial class Repl
{
    // One fork request at a time (A3), whichever child asks.
    private readonly SemaphoreSlim _questionForks = new(1, 1);

    /// <summary>
    ///     The root's <c>RequestInput</c>, so every session's tools hold the same schema; the gate blocks the root's calls
    ///     before this handler, which returns the blocked line anyway.
    /// </summary>
    private static ToolFunction RootRequestInputTool()
    {
        return RequestInputTool.Create((_, _) => Task.FromResult(RequestInputTool.RootBlockedResult));
    }

    /// <summary>
    ///     A child's <c>RequestInput</c>, bound to its chat id <paramref name="agent" /> (<c>agent-&lt;n&gt;</c>), its session
    ///     id, its <c>Agent</c> call's <paramref name="description" /> and <paramref name="prompt" />, the
    ///     <paramref name="gate" /> whose mode it runs in, and the <paramref name="room" /> of the session chat its questions
    ///     are recorded in.
    /// </summary>
    private ToolFunction ChildRequestInputTool(string agent, string childSessionId, string description, string prompt, ModeGate gate, ChatRoom room)
    {
        var asker = new QuestionAsker(agent, childSessionId, description, prompt, gate, room);

        return RequestInputTool.Create((question, cancellationToken) => AskForkAsync(asker, question, cancellationToken));
    }

    /// <summary>
    ///     Settles <paramref name="asker" />'s <paramref name="question" />: writes <c>questionAsked</c>, stores the question
    ///     record, waits for its turn, sends the fork request (listing the chat's resolved records) and maps its verdict to
    ///     the call's result: the fork's answer; for a verdict that wants the user, the user's answer in a question pane
    ///     when one opens (<see cref="AskUserAsync" />), its wait running after the turn has passed on
    ///     (<see cref="AnswerInPaneAsync" />); otherwise the recommended default (kept by <c>input.escalate</c>, or because
    ///     the user cannot be asked), or "decide yourself" when there is none, the reply has no verdict or the request failed. A question that gets no pane has its record resolved before the turn
    ///     passes on (as <c>canceled</c> on a cancellation). Every path writes <c>questionResolved</c> and the
    ///     <c>question</c> diagnostic; a cancellation of the child's token rethrows, so the call returns <c>error: canceled</c>.
    /// </summary>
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
            // Canceled while waiting for its turn.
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
                // A Ctrl+C that canceled the request ahead of this one can release the turn to it before its own wait
                // sees the cancellation: send nothing then.
                cancellationToken.ThrowIfCancellationRequested();
                fork = await RequestForkAsync(asker, question, jsonLines, cancellationToken);
                verdict = QuestionFork.Parse(fork.Reply);
                verdictName = verdict?.Wire ?? "unparsable";
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                verdictName = "failed";
                detail = DisplayText.OneLine($"{ex.GetType().Name}: {ex.Message}");
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Canceled during the request, before the fork gave a verdict.
                canceled = true;
            }

            // A question for the user: a pane when one is possible, the window's budget allows and input.escalate does not
            // keep the default, decided and opened in this section.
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

            // Stored before the turn passes on, so a queued question's fork request lists it (A3); a pane's question
            // resolves when it settles.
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

    /// <summary>
    ///     Stores <paramref name="question" /> as an open record in the asker's session chat and returns its id; null when it
    ///     was not stored (a closed or full chat, or a write failure, which logs a <c>chat</c> <c>writeFailed</c>).
    /// </summary>
    private long? StoreQuestion(QuestionAsker asker, string question)
    {
        var stored = asker.Room.Chat.AddQuestion(asker.Agent, question);
        if (stored.WriteFailed)
        {
            LogChat("writeFailed", asker.Agent, null, stored.Error);
        }

        return stored.Message?.Id;
    }

    /// <summary>
    ///     Resolves the asker's record <paramref name="recordId" /> (when one was stored) with <paramref name="source" />
    ///     and <paramref name="answer" />; a resolution that cannot be written leaves it open and logs a <c>chat</c>
    ///     <c>writeFailed</c>.
    /// </summary>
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

    /// <summary>
    ///     The fork request (<see cref="SendForkAsync" />): main's prefix and committed history (<see cref="ForkHistory" />)
    ///     and the question message (listing the asker's chat's resolved records as they are now, inside the one-at-a-time
    ///     section). Returns that message and the reply text, which a follow-up repeats.
    /// </summary>
    private async Task<ForkTurn> RequestForkAsync(QuestionAsker asker, string question, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        var prompt = QuestionFork.Prompt(asker.Agent, asker.Description, asker.Prompt, asker.Room.Chat.ResolvedQuestions(), question);
        var messages = ForkHistory();
        messages.Add(new ChatMessage(ChatRole.User, prompt));

        return new ForkTurn(prompt, await SendForkAsync(asker, messages, jsonLines, cancellationToken));
    }

    /// <summary>
    ///     A fork request's first messages: main's stable prefix and committed history as its next request sends them,
    ///     reasoning stripped for main's own origin. Read inside the one-at-a-time section.
    /// </summary>
    private List<ChatMessage> ForkHistory()
    {
        var messages = new List<ChatMessage> { _currentPrefix };
        messages.AddRange(ReasoningStripper.Strip(Session.ForkSnapshot(), ProtocolClientSupport.OriginFor(CurrentProfile)));

        return messages;
    }

    /// <summary>
    ///     Sends a fork request's <paramref name="messages" /> with main's tools and <c>tool_choice: none</c>, through the
    ///     provider-diagnostics decorator over main's raw provider, whose <c>provider</c> record is logged in the asking
    ///     child's scope and whose jsonl <c>usage</c> carries the child's id; returns the reply text. Not disposed:
    ///     disposing it would dispose main's provider.
    /// </summary>
    private async Task<string> SendForkAsync(QuestionAsker asker, List<ChatMessage> messages, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        var options = new ChatOptions { Tools = Tools.ToList(), ToolMode = ChatToolMode.None };
        var client = _providerPipelines.Diagnostics(_provider, jsonLines == null ? null : record => jsonLines.Usage(record, asker.ChildSessionId));
        var response = await client.GetResponseAsync(messages, options, cancellationToken);

        return response.Text;
    }

    /// <summary>
    ///     The jsonl <c>questionResolved</c> event and the <c>question</c> record in the session's own log, with what
    ///     <c>input.escalate</c> decided (<paramref name="escalate" />, null when not consulted or canceled during it) and the pane's follow-ups
    ///     (<paramref name="followUps" />, null when no pane opened).
    /// </summary>
    private void SettleQuestion(JsonLinesOutput? jsonLines, QuestionAsker asker, string? callId, long? recordId, string? verdict, string? escalate,
        string source, int? followUps, string? answer, string? detail)
    {
        jsonLines?.QuestionResolved(asker.ChildSessionId, callId, source, answer);
        using var scope = _logger.BeginScope(_logContext);
        _logger.QuestionSettled(recordId, asker.Agent, callId, verdict, escalate, source, followUps, detail);
    }

    /// <summary>
    ///     The child a <c>RequestInput</c> instance is bound to: its chat id, its session id (the jsonl <c>agentId</c>), its
    ///     <c>Agent</c> call's description and prompt, the gate whose mode it runs in, and the room of the session chat its
    ///     questions are recorded in.
    /// </summary>
    private sealed record QuestionAsker(string Agent, string ChildSessionId, string Description, string Prompt, ModeGate Gate, ChatRoom Room)
    {
        /// <summary>The child's mode as it asks (<c>ask</c>, <c>plan</c> or <c>edit</c>); a wake run may have changed it.</summary>
        public string Mode => Gate.Mode.ToWire();
    }

    /// <summary>A question's first fork request: its user message and the fork's reply text, verbatim.</summary>
    private sealed record ForkTurn(string Prompt, string Reply);
}
