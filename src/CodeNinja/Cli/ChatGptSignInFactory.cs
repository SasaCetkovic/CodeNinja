using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Cli;

internal sealed class ChatGptSignInFactory([FromKeyedServices(CodeNinjaServices.ChatGptHttpClient)] HttpClient httpClient, TimeProvider time)
{
    public ChatGptSignIn Create(Action<string>? warn)
    {
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile()), AuthPaths.CodexHome(), new ChatGptOAuth(httpClient), time, warn);
    }
}
