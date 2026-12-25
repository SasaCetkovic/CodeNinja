using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

internal sealed class ProtocolChatClientFactory : IChatClientFactory
{
    public IChatClient Create(Profile profile, ISet<string> sessionCallIds, ChatGptSignIn? chatGptSignIn)
    {
        return Repl.CreateDefaultClient(profile, sessionCallIds, chatGptSignIn: chatGptSignIn);
    }
}
