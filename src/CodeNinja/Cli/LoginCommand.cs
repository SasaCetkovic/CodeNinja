using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Cli;

/// <summary>Opens a URL in the user's browser.</summary>
public interface IBrowserLauncher
{
    /// <summary>Opens <paramref name="url" />; returns null once the launcher succeeded, or a one-line reason.</summary>
    Task<string?> LaunchAsync(string url, CancellationToken cancellationToken);
}

/// <summary>
///     Runs <c>open</c> (macOS) or <c>xdg-open</c> with the URL, its standard streams on <c>/dev/null</c> so a browser that
///     inherits them can never block CodeNinja, and waits at most <see cref="ExitTimeout" /> for it to exit. A launcher that
///     cannot start or exits non-zero is a failure; one still running after the wait counts as launched.
/// </summary>
public sealed class SystemBrowserLauncher(TimeSpan? exitTimeout = null) : IBrowserLauncher
{
    private static readonly TimeSpan _defaultExitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait for the launcher to exit: <see cref="_defaultExitTimeout" /> unless given.</summary>
    public TimeSpan ExitTimeout { get; } = exitTimeout ?? _defaultExitTimeout;

    public async Task<string?> LaunchAsync(string url, CancellationToken cancellationToken)
    {
        var launcher = OperatingSystem.IsMacOS() ? "open" : "xdg-open";

        // exec keeps the launcher's own exit code, and a missing launcher exits 127.
        var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exec \"$0\" \"$1\" </dev/null >/dev/null 2>&1");
        startInfo.ArgumentList.Add(launcher);
        startInfo.ArgumentList.Add(url);

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return $"{launcher} could not start: {ex.Message}";
        }

        if (process is null)
        {
            return $"{launcher} could not start";
        }

        using (process)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(ExitTimeout);
            try
            {
                await process.WaitForExitAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            return process.ExitCode == 0
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"{launcher} exited with code {process.ExitCode}");
        }
    }
}

/// <summary>
///     Everything <c>codeninja login</c> and <c>logout</c> reach outside the process, so tests can replace its registration
///     (<see cref="CodeNinjaServices.AddCodeNinja" />): the HTTP handler and issuer, the callback ports, the browser launcher and
///     availability check, the clock, the device-code poll delay and the timeouts. The defaults are the real ones.
/// </summary>
public sealed record ChatGptLoginEnvironment
{
    /// <summary>The transport for every OAuth request; null uses a new <see cref="SocketsHttpHandler" />.</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    public Uri Issuer { get; init; } = new(ChatGptOAuth.DefaultIssuer);

    public IReadOnlyList<int> CallbackPorts { get; init; } = ChatGptOAuth.CallbackPorts;

    public IBrowserLauncher BrowserLauncher { get; init; } = new SystemBrowserLauncher();

    public Func<bool> IsBrowserAvailable { get; init; } = () =>
        BrowserAvailable(Environment.GetEnvironmentVariable, OperatingSystem.IsMacOS(), OperatingSystem.IsLinux());

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Waits between device-code polls; null waits on <see cref="Time" />.</summary>
    public Func<TimeSpan, CancellationToken, Task>? PollDelay { get; init; }

    /// <summary>How long the browser sign-in waits for its callback.</summary>
    public TimeSpan BrowserTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long the device flow polls before it gives up.</summary>
    public TimeSpan DeviceTimeout { get; init; } = ChatGptOAuth.DeviceCodeTimeout;

    /// <summary>The timeout of each OAuth request.</summary>
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long <c>logout</c> waits for a refresh in progress to release the lock.</summary>
    public TimeSpan LogoutLockTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Whether a browser can be opened: on macOS unless <c>SSH_CONNECTION</c> or <c>SSH_TTY</c> is set, on Linux when
    ///     <c>DISPLAY</c> or <c>WAYLAND_DISPLAY</c> is non-blank, and never elsewhere.
    /// </summary>
    private static bool BrowserAvailable(Func<string, string?> getVariable, bool isMacOs, bool isLinux)
    {
        ArgumentNullException.ThrowIfNull(getVariable);

        if (isMacOs)
        {
            return string.IsNullOrEmpty(getVariable("SSH_CONNECTION")) && string.IsNullOrEmpty(getVariable("SSH_TTY"));
        }

        return isLinux && (!string.IsNullOrWhiteSpace(getVariable("DISPLAY")) || !string.IsNullOrWhiteSpace(getVariable("WAYLAND_DISPLAY")));
    }
}

/// <summary>The <c>login</c> and <c>logout</c> commands <see cref="LoginCommand.Create" /> builds.</summary>
internal sealed record LoginCommands(Command Login, Command Logout);

/// <summary>
///     <c>codeninja login chatgpt [--device]</c>, <c>codeninja login status</c> and <c>codeninja logout chatgpt</c> (FR32,
///     NFR23). They load no settings and run no prerequisite check. <c>login</c> and <c>logout</c> write plain lines to
///     stderr and <c>status</c> one line to stdout; every path, email, plan and server-provided error is labelled with
///     <see cref="DisplayText.Safe" />, and no token, authorization code or verifier is ever printed. Exit codes: 0 on
///     success, 1 for a denial, timeout, Ctrl+C, network or HTTP failure, or a file that cannot be written or deleted, and
///     2 for usage errors (the parser's). Each action runs on an instance resolved from its own scope
///     (<see cref="CommandScopes" />), with the login environment and the standard streams.
/// </summary>
internal sealed class LoginCommand(ChatGptLoginEnvironment environment, IStandardStreams streams)
{
    private const string _UnofficialWarning =
        "warning: Signing in with ChatGPT isn't officially supported for third-party tools like CodeNinja, and OpenAI may remove it at any time.";

    /// <summary>The <c>login</c> command's name.</summary>
    internal const string LoginName = "login";

    /// <summary>The <c>logout</c> command's name.</summary>
    internal const string LogoutName = "logout";

    private const string _DeviceFallback = "signing in with a device code instead";

    /// <summary>
    ///     Builds the <c>login</c> and <c>logout</c> commands. Their actions use the invocation's token only; a Ctrl+C
    ///     reaches it through System.CommandLine's process-termination handler, which
    ///     <see cref="CommandLineBuilder.InvocationConfigurationFor" /> keeps on for these two commands.
    /// </summary>
    /// <param name="scopes">Runs each action on a <see cref="LoginCommand" /> of its own scope.</param>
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

    private static async Task<int> LoginChatGptAsync(bool device, ChatGptLoginEnvironment environment, TextWriter stderr,
        CancellationToken cancellationToken)
    {
        await stderr.WriteLineAsync(_UnofficialWarning);
        var store = new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile());
        var codexHome = AuthPaths.CodexHome();
        using var http = CreateHttpClient(environment);
        var oauth = new ChatGptOAuth(http, environment.Issuer);
        var signIn = new ChatGptSignIn(store, codexHome, oauth, environment.Time, line => Write(stderr, line));

        try
        {
            // 1. CodeNinja's own sign-in, refreshed when it is close to expiry. One that can't be refreshed is replaced
            // by a new sign-in right away: it would still win over a Codex sign-in, so reusing that would not help.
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

            // 2. A Codex CLI sign-in, reused read-only.
            var codex = ownFailed ? null : CodexAuthReader.Read(codexHome);
            var now = environment.Time.GetUtcNow();
            switch (codex?.State)
            {
                case CodexAuthState.Usable when codex!.ExpiresAt > now:
                    Write(stderr, $"Reusing the Codex CLI sign-in at {codex.AuthPath}{As(codex.Email)}, expires " +
                                  $"{Utc(codex.ExpiresAt)}; CodeNinja only reads that file, so no new sign-in is needed");

                    return 0;
                case CodexAuthState.Usable:
                    Write(stderr, $"The Codex CLI sign-in at {codex!.AuthPath} expired {Utc(codex.ExpiresAt)}; signing in to CodeNinja instead");

                    break;
                case CodexAuthState.Keyring:
                    Write(stderr, "Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read; signing in to CodeNinja instead");

                    break;
                case CodexAuthState.Unusable:
                    Write(stderr, $"Cannot reuse the Codex CLI sign-in at {codex!.AuthPath}: {codex.Reason}; signing in to CodeNinja instead");

                    break;
            }

            // 3. A new sign-in.
            var tokens = await NewSignInAsync(device, environment, oauth, stderr, cancellationToken);

            if (tokens is null)
            {
                return 1;
            }

            var credentials = ChatGptCredentials.FromTokens(tokens.IdToken!, tokens.AccessToken!, tokens.RefreshToken!,
                environment.Time.GetUtcNow());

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

    /// <summary>
    ///     The browser flow unless <c>--device</c> was given, no browser is available, the browser cannot be launched or
    ///     both callback ports are busy; each fallback prints one line. Returns null after printing a failure line.
    /// </summary>
    private static async Task<ChatGptTokenResponse?> NewSignInAsync(bool device, ChatGptLoginEnvironment environment,
        ChatGptOAuth oauth, TextWriter stderr, CancellationToken cancellationToken)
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
        var authorization = await oauth.WaitForDeviceAuthorizationAsync(deviceCode, environment.Time, delay,
            environment.DeviceTimeout, cancellationToken);

        return await oauth.ExchangeCodeAsync(authorization.AuthorizationCode, oauth.DeviceRedirectUri,
            authorization.CodeVerifier, cancellationToken);
    }

    /// <summary>Tokens; or neither tokens nor a failure to fall back to the device flow; or a failure already printed.</summary>
    private static async Task<BrowserOutcome> BrowserSignInAsync(ChatGptLoginEnvironment environment, ChatGptOAuth oauth,
        TextWriter stderr, CancellationToken cancellationToken)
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

                    return new BrowserOutcome(null, true);
                }
            }

            if (result.Error is { } error)
            {
                var description = string.IsNullOrWhiteSpace(result.ErrorDescription) ? string.Empty : $": {Clip(result.ErrorDescription)}";
                Write(stderr, $"ChatGPT sign-in was denied ({Clip(error)}{description}); nothing was saved");

                return new BrowserOutcome(null, true);
            }

            var tokens = await oauth.ExchangeCodeAsync(result.Code!, redirectUri, pkce.Verifier, cancellationToken)
                ;

            return new BrowserOutcome(tokens, false);
        }
    }

    /// <summary>One stdout line from the files alone: no network and no refresh.</summary>
    private static int Status(ChatGptLoginEnvironment environment, TextWriter stdout, TextWriter stderr)
    {
        var store = new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile());
        using var http = CreateHttpClient(environment);
        var signIn = new ChatGptSignIn(store, AuthPaths.CodexHome(), new ChatGptOAuth(http, environment.Issuer),
            environment.Time, line => Write(stderr, line));

        var status = signIn.Describe();

        if (status.Source is { } source)
        {
            var label = source == ChatGptSource.CodeNinja ? "CodeNinja" : "Codex CLI";
            var expiry = status.ExpiresAt is null
                ? ", expiry unknown"
                : status.Expired
                    ? $", expired {Utc(status.ExpiresAt)}; " + (source == ChatGptSource.CodeNinja
                        ? $"{ChatGptSignIn.LoginHint} to refresh it"
                        : ChatGptSignIn.CodexHint)
                    : $", expires {Utc(status.ExpiresAt)}";

            Write(stdout, $"ChatGPT: signed in ({label}, {status.Path}){As(status.Email)}{expiry}");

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
            if (store.Exists)

                // Wait for a refresh in progress, so it cannot write the file back after it is deleted. When it holds
                // the lock past the wait, nothing is deleted. A lock file that can't even be created can't be held by a
                // refresh either, so the file is then deleted without it.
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

    private static HttpClient CreateHttpClient(ChatGptLoginEnvironment environment)
    {
        return new HttpClient(environment.HttpHandler ?? new SocketsHttpHandler(), environment.HttpHandler is null)
        {
            Timeout = environment.HttpTimeout
        };
    }

    /// <summary>
    ///     Writes one line labelled with <see cref="DisplayText.Safe" />. The literal parts of every line are printable ASCII,
    ///     so labelling the whole line equals labelling each path, email, plan or server-provided value in it.
    /// </summary>
    private static void Write(TextWriter writer, string line)
    {
        writer.WriteLine(DisplayText.Safe(line));
    }

    /// <summary><c> as &lt;email&gt; (&lt;plan&gt; plan)</c>, leaving out the parts that are unknown.</summary>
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
