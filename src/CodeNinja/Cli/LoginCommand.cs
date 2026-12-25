using System.CommandLine;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Cli;

internal sealed record LoginCommands(Command Login, Command Logout);

// Never print tokens, authorization codes or PKCE verifiers, even on failure.
internal sealed class LoginCommand(ChatGptLoginEnvironment environment, IStandardStreams streams)
{
    private const string _UnofficialWarning =
        "warning: Signing in with ChatGPT isn't officially supported for third-party tools like CodeNinja, and OpenAI may remove it at any time.";

    internal const string LoginName = "login";

    internal const string LogoutName = "logout";

    private const string _DeviceFallback = "signing in with a device code instead";

    // InvocationConfigurationFor keeps System.CommandLine's Ctrl+C handler enabled for login and logout,
    // so the invocation token is enough.
    public static LoginCommands Create(CommandScopes scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        var login = new Command(LoginName, "Sign in to use a subscription instead of an API key");

        var deviceOption = new Option<bool>("--device")
        {
            Description = "Sign in with a device code instead of opening a browser"
        };

        var chatgpt = new Command("chatgpt", "Sign in with ChatGPT, or reuse a Codex CLI sign-in") { deviceOption };
        chatgpt.SetAction((parseResult, cancellationToken) => scopes.RunAsync<LoginCommand>(command =>
            command.LoginChatGptAsync(parseResult.GetValue(deviceOption), cancellationToken)));

        login.Add(chatgpt);

        var status = new Command("status", "Show which ChatGPT sign-in CodeNinja uses, without contacting the network");
        status.SetAction((_, _) => scopes.RunAsync<LoginCommand>(command => Task.FromResult(command.Status())));

        login.Add(status);

        var logout = new Command(LogoutName, "Remove a sign-in CodeNinja stored");
        var logoutChatgpt = new Command("chatgpt", "Remove CodeNinja's ChatGPT credentials; a Codex CLI sign-in is left as is");
        logoutChatgpt.SetAction((_, cancellationToken) => scopes.RunAsync<LoginCommand>(command =>
            command.LogoutChatGptAsync(cancellationToken)));

        logout.Add(logoutChatgpt);

        return new LoginCommands(login, logout);
    }

    private Task<int> LoginChatGptAsync(bool device, CancellationToken cancellationToken)
    {
        return LoginChatGptAsync(device, environment, streams.Error, cancellationToken);
    }

    private int Status()
    {
        return Status(environment, streams.Out, streams.Error);
    }

    private Task<int> LogoutChatGptAsync(CancellationToken cancellationToken)
    {
        return LogoutChatGptAsync(environment, streams.Error, cancellationToken);
    }

    private static async Task<int> LoginChatGptAsync(bool device, ChatGptLoginEnvironment environment, TextWriter stderr, CancellationToken cancellationToken)
    {
        await stderr.WriteLineAsync(_UnofficialWarning, cancellationToken);
        var store = new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile());
        var codexHome = AuthPaths.CodexHome();
        using var http = CreateHttpClient(environment);
        var oauth = new ChatGptOAuth(http, environment.Issuer);
        var signIn = new ChatGptSignIn(store, codexHome, oauth, environment.Time, line => Write(stderr, line));

        try
        {
            ChatGptCredentials? own = null;
            var ownFailed = false;
            try
            {
                own = await signIn.GetOwnAsync(cancellationToken);
            }
            catch (ChatGptSignInException ex)
            {
                Write(stderr, $"{Capitalize(ex.Detail)}; signing in again");
                ownFailed = true;
            }

            if (own is not null)
            {
                var identity = own.Identity;
                var expiry = own.ExpiresAt is null ? "expiry unknown" : $"expires {Utc(own.ExpiresAt)}";
                Write(stderr, $"Already signed in with ChatGPT{Who(identity.Email, identity.Plan)}, {expiry}; credentials in " +
                              $"{store.FilePath}. To sign out, run codeninja logout chatgpt");

                return 0;
            }

            // A failed CodeNinja sign-in would still take precedence over Codex, so it must be replaced.
            var codex = ownFailed ? null : CodexAuthReader.Read(codexHome);
            if (ReusesCodex(codex, environment.Time.GetUtcNow(), stderr))
            {
                return 0;
            }

            var tokens = await NewSignInAsync(device, environment, oauth, stderr, cancellationToken);

            if (tokens is null)
            {
                return 1;
            }

            return SaveSignIn(tokens, store, environment.Time, stderr);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Write(stderr, "ChatGPT sign-in canceled; nothing was saved");

            return 1;
        }
        catch (ChatGptDeviceCodeTimeoutException ex)
        {
            Write(stderr, $"ChatGPT sign-in timed out: the device code was not approved within {Duration(ex.Timeout)}; nothing was saved");

            return 1;
        }
        catch (ChatGptOAuthException ex)
        {
            Write(stderr, $"ChatGPT sign-in failed: {ex.Message}");

            return 1;
        }
    }

    private static bool ReusesCodex(CodexAuthStatus? codex, DateTimeOffset now, TextWriter stderr)
    {
        switch (codex?.State)
        {
            case CodexAuthState.Usable when codex!.ExpiresAt > now:
                Write(stderr, $"Reusing the Codex CLI sign-in at {codex.AuthPath}{As(codex.Email)}, expires " +
                              $"{Utc(codex.ExpiresAt)}; CodeNinja only reads that file, so no new sign-in is needed");

                return true;
            case CodexAuthState.Usable:
                Write(stderr, $"The Codex CLI sign-in at {codex!.AuthPath} expired {Utc(codex.ExpiresAt)}; signing in to CodeNinja instead");

                return false;
            case CodexAuthState.Keyring:
                Write(stderr, "Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read; signing in to CodeNinja instead");

                return false;
            case CodexAuthState.Unusable:
                Write(stderr, $"Cannot reuse the Codex CLI sign-in at {codex!.AuthPath}: {codex.Reason}; signing in to CodeNinja instead");

                return false;
            default:
                return false;
        }
    }

    private static int SaveSignIn(ChatGptTokenResponse tokens, ChatGptCredentialStore store, TimeProvider time, TextWriter stderr)
    {
        var credentials = ChatGptCredentials.FromTokens(tokens.IdToken!, tokens.AccessToken!, tokens.RefreshToken!, time.GetUtcNow());

        try
        {
            store.Save(credentials);
        }
        catch (ChatGptStoreException ex)
        {
            Write(stderr, $"ChatGPT sign-in failed: {ex.Message}");

            return 1;
        }

        var who = credentials.Identity;
        Write(stderr, $"Signed in with ChatGPT{Who(who.Email, who.Plan)}; credentials saved to {store.FilePath}");

        return 0;
    }

    private static async Task<ChatGptTokenResponse?> NewSignInAsync(
        bool device,
        ChatGptLoginEnvironment environment,
        ChatGptOAuth oauth,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (!device)
        {
            if (!environment.IsBrowserAvailable())
            {
                Write(stderr, $"No browser is available here; {_DeviceFallback}");
            }
            else
            {
                var browser = await BrowserSignInAsync(environment, oauth, stderr, cancellationToken);

                if (browser.Tokens is not null || browser.Failed)
                {
                    return browser.Tokens;
                }
            }
        }

        var deviceCode = await oauth.RequestDeviceCodeAsync(cancellationToken);
        Write(stderr, $"To sign in, open {oauth.DeviceVerificationUrl} and enter {deviceCode.UserCode} " +
                      $"(waiting up to {Duration(environment.DeviceTimeout)})");

        var delay = environment.PollDelay ?? ((span, token) => Task.Delay(span, environment.Time, token));
        var authorization = await oauth.WaitForDeviceAuthorizationAsync(
            deviceCode,
            environment.Time,
            delay,
            environment.DeviceTimeout,
            cancellationToken);

        return await oauth.ExchangeCodeAsync(
            authorization.AuthorizationCode,
            oauth.DeviceRedirectUri,
            authorization.CodeVerifier,
            cancellationToken);
    }

    // Only browser setup failures permit device fallback. A denial or timeout ends the attempt.
    private static async Task<BrowserOutcome> BrowserSignInAsync(ChatGptLoginEnvironment environment, ChatGptOAuth oauth, TextWriter stderr, CancellationToken cancellationToken)
    {
        var pkce = ChatGptOAuth.CreatePkce();
        var state = ChatGptOAuth.CreateState();
        OAuthCallbackListener listener;
        try
        {
            listener = OAuthCallbackListener.Start(environment.CallbackPorts, state);
        }
        catch (CallbackPortsBusyException ex)
        {
            Write(stderr, $"Ports {string.Join(" and ", ex.Ports)} on 127.0.0.1 are in use, so the browser sign-in " +
                          $"can't receive its callback; {_DeviceFallback}");

            return default;
        }

        await using (listener)
        {
            var redirectUri = ChatGptOAuth.CallbackRedirectUri(listener.Port);
            var url = oauth.BuildAuthorizeUrl(redirectUri, pkce.Challenge, state);
            if (await environment.BrowserLauncher.LaunchAsync(url, cancellationToken) is { } failure)
            {
                Write(stderr, $"Cannot open a browser ({failure}); {_DeviceFallback}");

                return default;
            }

            Write(stderr, $"Finish signing in in your browser (waiting up to {Duration(environment.BrowserTimeout)}). " +
                          $"If it didn't open, open this URL: {url}");

            OAuthCallbackResult result;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(environment.BrowserTimeout);
                try
                {
                    result = await listener.WaitAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Write(stderr, $"ChatGPT sign-in timed out: no browser sign-in arrived within {Duration(environment.BrowserTimeout)}; " +
                                  "nothing was saved");

                    return new BrowserOutcome(Tokens: null, Failed: true);
                }
            }

            if (result.Error is { } error)
            {
                var description = string.IsNullOrWhiteSpace(result.ErrorDescription) ? string.Empty : $": {Clip(result.ErrorDescription)}";
                Write(stderr, $"ChatGPT sign-in was denied ({Clip(error)}{description}); nothing was saved");

                return new BrowserOutcome(Tokens: null, Failed: true);
            }

            var tokens = await oauth.ExchangeCodeAsync(result.Code!, redirectUri, pkce.Verifier, cancellationToken);

            return new BrowserOutcome(tokens, Failed: false);
        }
    }

    private static int Status(ChatGptLoginEnvironment environment, TextWriter stdout, TextWriter stderr)
    {
        var store = new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile());
        using var http = CreateHttpClient(environment);
        var signIn = new ChatGptSignIn(
            store,
            AuthPaths.CodexHome(),
            new ChatGptOAuth(http, environment.Issuer),
            environment.Time,
            line => Write(stderr, line));

        var status = signIn.Describe();

        if (status.Source is { } source)
        {
            var label = source == ChatGptSource.CodeNinja ? "CodeNinja" : "Codex CLI";
            Write(stdout, $"ChatGPT: signed in ({label}, {status.Path}){As(status.Email)}{Expiry(status, source)}");

            return 0;
        }

        var reason = status.Codex.State switch
        {
            CodexAuthState.Keyring => " (Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read)",
            CodexAuthState.Unusable => $" (the Codex CLI sign-in at {status.Codex.AuthPath} is unusable: {status.Codex.Reason})",
            _ => string.Empty
        };

        Write(stdout, $"ChatGPT: not signed in{reason}; {ChatGptSignIn.LoginHint}");

        return 0;
    }

    private static async Task<int> LogoutChatGptAsync(ChatGptLoginEnvironment environment, TextWriter stderr, CancellationToken cancellationToken)
    {
        var store = new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile());
        bool removed;
        try
        {
            IDisposable? fileLock = null;

            // A concurrent refresh could recreate the credentials after deletion. If the lock file
            // can't be created at all, a refresh can't hold it either.
            if (store.Exists)
            {
                try
                {
                    fileLock = await store.AcquireLockAsync(environment.LogoutLockTimeout, cancellationToken);
                }
                catch (ChatGptStoreException ex) when (ex.LockBusy)
                {
                    Write(stderr, "Cannot sign out of ChatGPT: another CodeNinja process is refreshing the sign-in; try again");

                    return 1;
                }
                catch (ChatGptStoreException)
                {
                }
            }

            using (fileLock)
            {
                removed = store.Delete();
            }
        }
        catch (ChatGptStoreException ex)
        {
            Write(stderr, $"Cannot sign out of ChatGPT: {ex.Message}");

            return 1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Write(stderr, "Sign-out canceled; nothing was removed");

            return 1;
        }

        Write(stderr, removed ? $"Signed out of ChatGPT: removed {store.FilePath}" : "CodeNinja has no ChatGPT sign-in to remove");

        var codex = CodexAuthReader.Read(AuthPaths.CodexHome());
        if (codex.State == CodexAuthState.Usable)
        {
            Write(stderr, $"The Codex CLI sign-in at {codex.AuthPath} was left as is, and CodeNinja will keep reusing it");
        }

        return 0;
    }

    private static string Expiry(ChatGptSignInStatus status, ChatGptSource source)
    {
        if (status.ExpiresAt is null)
        {
            return ", expiry unknown";
        }

        if (!status.Expired)
        {
            return $", expires {Utc(status.ExpiresAt)}";
        }

        return $", expired {Utc(status.ExpiresAt)}; " + (source == ChatGptSource.CodeNinja
            ? $"{ChatGptSignIn.LoginHint} to refresh it"
            : ChatGptSignIn.CodexHint);
    }

    private static HttpClient CreateHttpClient(ChatGptLoginEnvironment environment)
    {
        return new HttpClient(environment.HttpHandler ?? new SocketsHttpHandler(), environment.HttpHandler is null)
        {
            Timeout = environment.HttpTimeout
        };
    }

    // The literals are printable ASCII, so sanitizing the whole line covers every untrusted value.
    private static void Write(TextWriter writer, string line)
    {
        writer.WriteLine(DisplayText.Safe(line));
    }

    private static string Who(string? email, string? plan)
    {
        return As(email) + (string.IsNullOrWhiteSpace(plan) ? string.Empty : $" ({plan} plan)");
    }

    private static string As(string? email)
    {
        return string.IsNullOrWhiteSpace(email) ? string.Empty : $" as {email}";
    }

    private static string Utc(DateTimeOffset? value)
    {
        return ChatGptCredentials.Format(value);
    }

    private static string Duration(TimeSpan span)
    {
        return ChatGptOAuth.FormatDuration(span);
    }

    private static string Clip(string value)
    {
        var trimmed = value.Trim();

        return trimmed.Length <= 200 ? trimmed : trimmed[..200] + "...";
    }

    private static string Capitalize(string text)
    {
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private readonly record struct BrowserOutcome(ChatGptTokenResponse? Tokens, bool Failed);
}
