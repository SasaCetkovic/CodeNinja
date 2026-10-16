using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>Makes a profile's provider client, which the caller owns and disposes.</summary>
internal interface IChatClientFactory
{
    /// <param name="sessionCallIds">The session's tool-call ids, which the client keeps unique.</param>
    /// <param name="chatGptSignIn">The sign-in a <c>provider.auth: "chatgpt"</c> profile signs its requests with; null for others.</param>
    IChatClient Create(Profile profile, ISet<string> sessionCallIds, ChatGptSignIn? chatGptSignIn);
}
