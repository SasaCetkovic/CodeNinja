using CodeNinja.Config;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>
///     No ChatGPT sign-in can sign a request. The message is <see cref="Detail" /> followed by what to do next
///     (<c>codeninja login chatgpt</c>, or for an expired Codex sign-in also the Codex CLI); it never contains token text.
/// </summary>
public sealed class ChatGptSignInException(string detail, string nextStep, Exception? inner = null)
    : Exception($"{detail}; {nextStep}", inner)
{
    /// <summary>What is wrong, without the next step.</summary>
    public string Detail { get; } = detail;
}

/// <summary>
///     A network-free snapshot of the sign-in for <c>codeninja login status</c>. <see cref="Source" /> is null when there is
///     no usable sign-in; <see cref="Codex" /> then says why a Codex file could not be used (keyring or unusable).
/// </summary>
public sealed record ChatGptSignInStatus(
    ChatGptSource? Source,
    string? Path,
    string? Email,
    DateTimeOffset? ExpiresAt,
    bool Expired,
    CodexAuthStatus Codex);

/// <summary>
///     The one source of ChatGPT credentials (FR32, NFR23). <see cref="GetAccessAsync" /> returns CodeNinja's own sign-in
///     when there is one, refreshing it shortly before it expires, and otherwise a usable Codex CLI sign-in, which it only
///     ever reads: on expiry it reads the Codex file again in case Codex refreshed it. <see cref="ResponsesClient" /> signs
///     every request of a <c>provider.auth: "chatgpt"</c> profile with it.
/// </summary>
public sealed class ChatGptSignIn
{
    internal const string LoginHint = "run codeninja login chatgpt";
    internal const string CodexHint = "run codeninja login chatgpt or refresh the sign-in through the Codex CLI";

    /// <summary>A token that expires within this window is refreshed (own) or re-read (Codex).</summary>
    public static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(5);

    /// <summary>An own sign-in without a known expiry is refreshed once its last refresh is older than this.</summary>
    public static readonly TimeSpan UnknownExpiryRefreshAge = TimeSpan.FromDays(8);

    /// <summary>How long a refresh waits for another process that holds the refresh lock.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Never disposed: it lives as long as the process, like the sign-ins that refresh through it.</summary>
    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
        new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromSeconds(60)
        });

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ChatGptOAuth _oauth;

    private readonly TimeProvider _time;
    private readonly Action<string>? _warn;
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private CodexAuthStatus? _codex;

    private ChatGptCredentials? _own;

    /// <param name="store">CodeNinja's own credentials file.</param>
    /// <param name="codexHome">The Codex CLI folder (see <c>AuthPaths.CodexHome</c>).</param>
    /// <param name="oauth">The OAuth client refreshes go through.</param>
    /// <param name="time">The clock; <see cref="TimeProvider.System" /> by default.</param>
    /// <param name="warn">Receives each one-line <c>warning:</c> once, such as a corrupt credentials file.</param>
    public ChatGptSignIn(ChatGptCredentialStore store, string codexHome, ChatGptOAuth oauth, TimeProvider? time = null,
        Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(codexHome);
        ArgumentNullException.ThrowIfNull(oauth);
        Store = store;
        CodexHome = codexHome;
        _oauth = oauth;
        _time = time ?? TimeProvider.System;
        _warn = warn;
    }

    public ChatGptCredentialStore Store { get; }

    public string CodexHome { get; }

    /// <summary>
    ///     The sign-in sessions use: CodeNinja's own credentials file (<see cref="AuthPaths.CodeNinjaAuthFile" />), the
    ///     Codex CLI folder (<see cref="AuthPaths.CodexHome" />) and an OAuth client over one process-wide
    ///     <see cref="HttpClient" />, which only a token refresh uses.
    /// </summary>
    /// <param name="warn">Receives each one-line <c>warning:</c> once.</param>
    public static ChatGptSignIn CreateDefault(Action<string>? warn = null)
    {
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthPaths.CodeNinjaAuthFile()), AuthPaths.CodexHome(),
            new ChatGptOAuth(SharedHttpClient.Value), TimeProvider.System, warn);
    }

    /// <summary>
    ///     The token to sign a request with. CodeNinja's own sign-in wins; otherwise a usable Codex sign-in is used.
    /// </summary>
    /// <exception cref="ChatGptSignInException">
    ///     There is no usable sign-in, its refresh failed for good, or a transient
    ///     refresh failure left only an expired token.
    /// </exception>
    public async Task<ChatGptAccess> GetAccessAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A Codex token in hand that is not close to expiry is used as it is; once it is, the whole order is
            // checked again, so a sign-in made meanwhile with codeninja login chatgpt takes over.
            if (_own is null && _codex is { State: CodexAuthState.Usable, ExpiresAt: { } codexExpiry, AccessToken: { } codexToken }
                             && codexExpiry - _time.GetUtcNow() > RefreshWindow)
                return new ChatGptAccess(codexToken, _codex.AccountId, ChatGptSource.Codex);

            if (await GetOwnCoreAsync(cancellationToken).ConfigureAwait(false) is { } own) return new ChatGptAccess(own.AccessToken, own.AccountId, ChatGptSource.CodeNinja);

            return GetCodexCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     CodeNinja's own sign-in, refreshed first when it expires within five minutes (or, without a known expiry, when
    ///     its last refresh is more than eight days old); null when there is none.
    /// </summary>
    /// <exception cref="ChatGptSignInException">The refresh failed for good, or failed while the token has expired.</exception>
    public async Task<ChatGptCredentials?> GetOwnAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetOwnCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     What <c>codeninja login status</c> prints: the source, path, email and expiry of the sign-in
    ///     <see cref="GetAccessAsync" /> would use, read from the files with no network and no refresh.
    /// </summary>
    public ChatGptSignInStatus Describe()
    {
        var now = _time.GetUtcNow();
        var codex = CodexAuthReader.Read(CodexHome);

        if (LoadOwn() is { } own)
            return new ChatGptSignInStatus(ChatGptSource.CodeNinja, Store.FilePath, own.Identity.Email, own.ExpiresAt,
                own.ExpiresAt is { } ownExpiry && ownExpiry <= now, codex);

        if (codex.State == CodexAuthState.Usable)
            return new ChatGptSignInStatus(ChatGptSource.Codex, codex.AuthPath, codex.Email, codex.ExpiresAt,
                codex.ExpiresAt <= now, codex);

        return new ChatGptSignInStatus(null, null, null, null, false, codex);
    }

    /// <summary>
    ///     Whether a sign-in can be tried, read from the files with no network, no refresh and no write: null when
    ///     CodeNinja's own credentials exist (even expired, since the first request refreshes them) or a Codex CLI sign-in
    ///     is usable and unexpired, and otherwise the exception <see cref="GetAccessAsync" /> would throw now. Its message
    ///     names paths and what to run, never token text. Session start, resume, <c>/profile</c>, child resolution and the
    ///     sub-agent route candidates use it to treat a missing sign-in like an unset API-key variable.
    /// </summary>
    public ChatGptSignInException? FindProblem()
    {
        if (LoadOwn() is not null) return null;

        return CodexProblem(CodexAuthReader.Read(CodexHome), _time.GetUtcNow());
    }

    /// <summary>Whether CodeNinja's own sign-in needs a refresh at <paramref name="now" />.</summary>
    public static bool NeedsRefresh(ChatGptCredentials credentials, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        if (credentials.ExpiresAt is { } expiresAt) return expiresAt - now <= RefreshWindow;

        return credentials.LastRefresh is not { } lastRefresh || now - lastRefresh > UnknownExpiryRefreshAge;
    }

    private async Task<ChatGptCredentials?> GetOwnCoreAsync(CancellationToken cancellationToken)
    {
        _own ??= LoadOwn();

        if (_own is null) return null;

        if (!NeedsRefresh(_own, _time.GetUtcNow())) return _own;
        _own = await RefreshAsync(_own, cancellationToken).ConfigureAwait(false);

        return _own;
    }

    /// <summary>
    ///     Refreshes under the exclusive lock: re-read the file (another process may have refreshed it already), refresh,
    ///     then write. Returns null when the file is gone (signed out meanwhile).
    /// </summary>
    private async Task<ChatGptCredentials?> RefreshAsync(ChatGptCredentials held, CancellationToken cancellationToken)
    {
        IDisposable fileLock;
        try
        {
            fileLock = await Store.AcquireLockAsync(LockTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (ChatGptStoreException ex)
        {
            return KeepOrThrow(held, ex.Message, ex);
        }

        using (fileLock)
        {
            var current = LoadOwn();

            if (current is null) return null;
            var now = _time.GetUtcNow();

            if (!NeedsRefresh(current, now)) return current;

            ChatGptTokenResponse tokens;
            try
            {
                tokens = await _oauth.RefreshAsync(current.RefreshToken, cancellationToken).ConfigureAwait(false);
            }
            catch (ChatGptOAuthException ex) when (ex.IsPermanent)
            {
                throw new ChatGptSignInException(
                    $"the ChatGPT sign-in in {Store.FilePath} can no longer be refreshed ({ex.Message})", LoginHint, ex);
            }
            catch (ChatGptOAuthException ex)
            {
                return KeepOrThrow(current, ex.Message, ex);
            }

            var idToken = tokens.IdToken ?? current.IdToken;
            var accessToken = tokens.AccessToken!;
            var refreshed = new ChatGptCredentials(
                idToken,
                accessToken,
                tokens.RefreshToken ?? current.RefreshToken,
                ChatGptJwt.ReadIdentity(idToken).AccountId ?? current.AccountId,
                ChatGptJwt.ReadExpiry(accessToken),
                now);

            try
            {
                Store.Save(refreshed);
            }
            catch (ChatGptStoreException ex)
            {
                // The new tokens still work for this process; the next process signs in again.
                Warn($"warning: cannot save the refreshed ChatGPT sign-in: {ex.Message}");
            }

            return refreshed;
        }
    }

    /// <summary>A transient refresh failure keeps the old token while it is unexpired, and otherwise fails.</summary>
    private ChatGptCredentials KeepOrThrow(ChatGptCredentials held, string reason, Exception inner)
    {
        if (held.ExpiresAt is not { } expiresAt || expiresAt > _time.GetUtcNow()) return held;

        throw new ChatGptSignInException(
            $"the ChatGPT sign-in in {Store.FilePath} has expired and could not be refreshed ({reason})", LoginHint, inner);
    }

    private ChatGptAccess GetCodexCore()
    {
        var now = _time.GetUtcNow();

        // A token read earlier that now expires within the window is never refreshed (a rotated token would sign the
        // Codex CLI out): the file is read again instead, in case Codex refreshed it meanwhile. A token read just now
        // is used while it is unexpired.
        var codex = _codex is { State: CodexAuthState.Usable } held && held.ExpiresAt!.Value - now > RefreshWindow
            ? held
            : CodexAuthReader.Read(CodexHome);

        _codex = codex;

        if (CodexProblem(codex, now) is { } problem) throw problem;

        return new ChatGptAccess(codex.AccessToken!, codex.AccountId, ChatGptSource.Codex);
    }

    /// <summary>
    ///     Why the Codex CLI sign-in read as <paramref name="codex" /> cannot sign a request at <paramref name="now" />; null
    ///     when it is usable and unexpired. The one place these messages are written, so <see cref="GetAccessAsync" /> and
    ///     <see cref="FindProblem" /> cannot drift apart.
    /// </summary>
    private static ChatGptSignInException? CodexProblem(CodexAuthStatus codex, DateTimeOffset now)
    {
        return codex.State switch
        {
            CodexAuthState.Usable when codex.ExpiresAt!.Value > now => null,
            CodexAuthState.Usable => new ChatGptSignInException(
                $"the Codex CLI sign-in in {codex.AuthPath} expired {ChatGptCredentials.Format(codex.ExpiresAt)}", CodexHint),
            CodexAuthState.Keyring => new ChatGptSignInException(
                "not signed in to ChatGPT: Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read", LoginHint),
            CodexAuthState.Unusable => new ChatGptSignInException(
                $"not signed in to ChatGPT: the Codex CLI sign-in in {codex.AuthPath} is unusable ({codex.Reason})", LoginHint),
            _ => new ChatGptSignInException("not signed in to ChatGPT", LoginHint)
        };
    }

    private ChatGptCredentials? LoadOwn()
    {
        var load = Store.Load();
        if (load.Warning is { } warning) Warn(warning);

        return load.Credentials;
    }

    /// <summary>Safe without <see cref="_gate" />: <see cref="Describe" /> and <see cref="FindProblem" /> call it ungated.</summary>
    private void Warn(string message)
    {
        if (_warn is null) return;
        lock (_warned)
        {
            if (!_warned.Add(message)) return;
        }

        _warn(message);
    }
}