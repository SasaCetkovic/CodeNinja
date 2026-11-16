using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>RequestInput</c>: a sub-agent asks a question it cannot settle and waits for the answer, which comes back as the
///     call's result with its source. The name, description and schema are fixed, so every session's <c>tools</c> part
///     stays byte-stable; the asker is bound to the instance by whoever creates it, never an argument. A <c>read</c>
///     tool (allowed in every mode) that manages its own timeout, so <c>tools.timeoutSeconds</c> never cuts the wait.
///     The mode gate blocks it at delegation depth 0 (<see cref="RootBlockedResult" />) and exempts it from an agent
///     type's <c>tools</c> list.
/// </summary>
public static class RequestInputTool
{
    public const string Name = "RequestInput";

    /// <summary>The gate's result for a call by the root agent; the root's own instance returns it too.</summary>
    public const string RootBlockedResult = "tool call blocked: only sub-agents can call RequestInput; ask the user in your final answer instead";

    /// <summary>The result for a question of only whitespace (an empty one fails the schema check first); nobody is asked.</summary>
    public const string BlankQuestionResult = "error: RequestInput question must be nonempty";

    private const string _Description =
        "Ask a question you cannot settle from your task, the code or your instructions, and continue with the answer. " +
        "Only sub-agents can call it; the root agent asks the user in its final answer instead. " +
        "Make the question self-contained: what needs deciding and the options you see. " +
        "The result gives the answer and its source.";

    private const string _Schema = """
                                   {"type":"object","properties":{
                                     "question":{"type":"string","minLength":1,"description":"The question, self-contained."}
                                   },"required":["question"],"additionalProperties":false}
                                   """;

    /// <summary>
    ///     A <c>RequestInput</c> instance whose calls <paramref name="ask" /> answers with the call's result; a blank
    ///     question gets <see cref="BlankQuestionResult" /> without calling it.
    /// </summary>
    public static ToolFunction Create(Func<string, CancellationToken, Task<string>> ask)
    {
        ArgumentNullException.ThrowIfNull(ask);

        return new ToolFunction(
            Name,
            _Description,
            _Schema,
            ToolAccess.Read,
            (arguments, cancellationToken) => AskAsync(ask, arguments, cancellationToken),
            managesOwnTimeout: true);
    }

    private static Task<string> AskAsync(Func<string, CancellationToken, Task<string>> ask, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var question = ToolArgs.GetString(arguments, "question");

        return string.IsNullOrWhiteSpace(question) ? Task.FromResult(BlankQuestionResult) : ask(question, cancellationToken);
    }
}
