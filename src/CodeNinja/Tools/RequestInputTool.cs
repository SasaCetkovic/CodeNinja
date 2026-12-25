using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     Bind the asker to the instance so the tool definition stays byte-identical across sessions.
///     The global tool timeout must not interrupt the wait for an answer.
/// </summary>
public static class RequestInputTool
{
    public const string Name = "RequestInput";

    public const string RootBlockedResult = "tool call blocked: only sub-agents can call RequestInput; ask the user in your final answer instead";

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
