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
///     one user message with the asker, its <c>Agent</c> call and the question.
///     Nothing of it runs a hook or a tool, is committed to main's transcript or session file, or moves main's prompt-token
///     meter. Fork requests run one at a time. Nobody can be asked yet, so a question the fork wants the user to answer
///     gets the fork's recommended default, or "decide yourself".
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
    ///     id and its <c>Agent</c> call's <paramref name="description" /> and <paramref name="prompt" />.
    /// </summary>
    private ToolFunction ChildRequestInputTool(string agent, string childSessionId, string description, string prompt)
    {
        var asker = new QuestionAsker(agent, childSessionId, description, prompt);

        return RequestInputTool.Create((question, cancellationToken) => AskForkAsync(asker, question, cancellationToken));
    }

    /// <summary>
    ///     Settles <paramref name="asker" />'s <paramref name="question" />: writes <c>questionAsked</c>, waits for its turn,
    ///     sends the fork request and maps its verdict to the call's result: the fork's answer, the recommended default, or
    ///     "decide yourself" when there is none, the reply has no verdict or the request failed. Every path writes
    ///     <c>questionResolved</c> and the <c>question</c> diagnostic; a cancellation of the child's token rethrows, so the
    ///     call returns <c>error: canceled</c>.
    /// </summary>
    private async Task<string> AskForkAsync(QuestionAsker asker, string question, CancellationToken cancellationToken)
    {
        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
        var jsonLines = JsonLines;
        jsonLines?.QuestionAsked(asker.ChildSessionId, callId, question);

        string? verdictName = null;
        QuestionVerdict? verdict = null;
        string? detail = null;
        try
        {
            await _questionForks.WaitAsync(cancellationToken);
            try
            {
                // A Ctrl+C that canceled the request ahead of this one can release the turn to it before its own wait
                // sees the cancellation: send nothing then.
                cancellationToken.ThrowIfCancellationRequested();
                var reply = await RequestForkAsync(asker, question, jsonLines, cancellationToken);
                verdict = QuestionFork.Parse(reply);
                verdictName = verdict?.Wire ?? "unparsable";
            }
            finally
            {
                _questionForks.Release();
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            verdictName = "failed";
            detail = DisplayText.OneLine($"{ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Canceled while waiting for its turn or during the request, before the fork gave a verdict.
            SettleQuestion(jsonLines, asker, callId, null, "canceled", null, null);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        var (source, answer, result) = verdict switch
        {
            { Kind: QuestionVerdictKind.Answer } => ("fork", verdict.Text, QuestionFork.ForkResult(verdict.Text)),
            { Default: { } option } => ("default", option, QuestionFork.DefaultResult(option)),
            _ => ("none", (string?)null, QuestionFork.DecideYourselfResult)
        };

        SettleQuestion(jsonLines, asker, callId, verdictName, source, answer, detail);

        return result;
    }

    /// <summary>
    ///     The fork request's reply text: main's prefix, committed history (reasoning stripped for main's own origin) and the
    ///     question message, with main's tools and <c>tool_choice: none</c>, through the provider-diagnostics decorator over
    ///     main's raw provider, whose <c>provider</c> record is logged in the asking child's scope and whose jsonl
    ///     <c>usage</c> carries the child's id. Not disposed: disposing it would dispose main's provider.
    /// </summary>
    private async Task<string> RequestForkAsync(QuestionAsker asker, string question, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        var profile = CurrentProfile;
        var messages = new List<ChatMessage> { _currentPrefix };
        messages.AddRange(ReasoningStripper.Strip(Session.ForkSnapshot(), ProtocolClientSupport.OriginFor(profile)));
        messages.Add(new ChatMessage(ChatRole.User, QuestionFork.Prompt(asker.Agent, asker.Description, asker.Prompt, question)));

        var options = new ChatOptions { Tools = Tools.ToList(), ToolMode = ChatToolMode.None };
        var client = _providerPipelines.Diagnostics(_provider, jsonLines == null ? null : record => jsonLines.Usage(record, asker.ChildSessionId));
        var response = await client.GetResponseAsync(messages, options, cancellationToken);

        return response.Text;
    }

    /// <summary>The jsonl <c>questionResolved</c> event and the <c>question</c> record in the session's own log.</summary>
    private void SettleQuestion(JsonLinesOutput? jsonLines, QuestionAsker asker, string? callId, string? verdict, string source, string? answer, string? detail)
    {
        jsonLines?.QuestionResolved(asker.ChildSessionId, callId, source, answer);
        using var scope = _logger.BeginScope(_logContext);
        _logger.QuestionSettled(asker.Agent, callId, verdict, source, detail);
    }

    /// <summary>
    ///     The child a <c>RequestInput</c> instance is bound to: its chat id, its session id (the jsonl <c>agentId</c>) and its
    ///     <c>Agent</c> call's description and prompt.
    /// </summary>
    private sealed record QuestionAsker(string Agent, string ChildSessionId, string Description, string Prompt);
}
