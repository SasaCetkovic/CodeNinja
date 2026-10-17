using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Utilities;

namespace CodeNinja.Cli;

/// <summary>
///     The ChatGPT sign-in of a new session, made when a profile first needs it, so the start-profile choice, the start
///     check and the REPL share one object and its warnings show once. They go to stderr until the terminal exists, then to
///     its error output. One per command invocation (scoped).
/// </summary>
internal sealed class SessionSignIn(ChatGptSignInFactory signIns, IStandardStreams streams)
{
    private ChatGptSignIn? _signIn;

    public Action<string> Write { get; set; } = line => streams.Error.WriteLine(line);

    public ChatGptSignIn Get()
    {
        return _signIn ??= signIns.Create(line => Write(DisplayText.Safe(line)));
    }
}
