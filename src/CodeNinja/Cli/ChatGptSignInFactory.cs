using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Cli;

/// <summary>
///     Makes the sign-in sessions use: CodeNinja's own credentials file (<see cref="AuthPaths.CodeNinjaAuthFile" />), the
///     Codex CLI folder (<see cref="AuthPaths.CodexHome" />) and an OAuth client over the process's one ChatGPT
///     <see cref="HttpClient" />, which only a token refresh uses.
/// </summary>
internal sealed class ChatGptSignInFactory(
    [FromKeyedServices(CodeNinjaServices.ChatGptHttpClient)] HttpClient httpClient,
    TimeProvider time)
{
    /// <param name="warn">Receives each one-line <c>warning:</c> once.</param>
    public ChatGptSignIn Create(Action<string>? warn)
    {
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile()), AuthPaths.CodexHome(),
            new ChatGptOAuth(httpClient), time, warn);
    }
}
