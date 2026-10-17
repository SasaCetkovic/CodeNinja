namespace CodeNinja.Exceptions;

/// <summary>
///     No ChatGPT sign-in can sign a request. The message is <see cref="Detail" /> followed by what to do next
///     (<c>codeninja login chatgpt</c>, or for an expired Codex sign-in also the Codex CLI); it never contains token text.
/// </summary>
public sealed class ChatGptSignInException(string detail, string nextStep, Exception? inner = null)
    : Exception($"{detail}; {nextStep}", inner)
{
    /// <summary>What is wrong, without the next step.</summary>
    public string Detail { get; } = detail;
}
