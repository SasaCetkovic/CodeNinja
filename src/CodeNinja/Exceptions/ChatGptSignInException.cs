namespace CodeNinja.Exceptions;

// Keep token text out of detail and nextStep because the CLI prints them.
public sealed class ChatGptSignInException(string detail, string nextStep, Exception? inner = null)
    : Exception($"{detail}; {nextStep}", inner)
{
    public string Detail { get; } = detail;
}
