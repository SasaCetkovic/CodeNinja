using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

internal interface IChatClientFactory
{
    // The caller owns the client. Tool-call IDs must stay unique across clients in the same session.
    IChatClient Create(Profile profile, ISet<string> sessionCallIds, ChatGptSignIn? chatGptSignIn);
}
