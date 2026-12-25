using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Cli;

// Share one sign-in per invocation so profile selection, startup checks and the REPL don't repeat warnings.
internal sealed class SessionSignIn(ChatGptSignInFactory signIns, IStandardStreams streams)
{
    private ChatGptSignIn? _signIn;

    public Action<string> Write { get; set; } = line => streams.Error.WriteLine(line);

    public ChatGptSignIn Get()
    {
        return _signIn ??= signIns.Create(line => Write(DisplayText.Safe(line)));
    }
}
