namespace CodeNinja.Providers.ChatGpt;

public sealed record ChatGptSignInStatus(
    ChatGptSource? Source,
    string? Path,
    string? Email,
    DateTimeOffset? ExpiresAt,
    bool Expired,
    CodexAuthStatus Codex);

public sealed class ChatGptSignIn
{
    internal const string LoginHint = "run codeninja login chatgpt";
    internal const string CodexHint = "run codeninja login chatgpt or refresh the sign-in through the Codex CLI";

    private static readonly TimeSpan _refreshWindow = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan _unknownExpiryRefreshAge = TimeSpan.FromDays(8);

    public static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ChatGptOAuth _oauth;

    private readonly TimeProvider _time;
    private readonly Action<string>? _warn;
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private CodexAuthStatus? _codex;

    private ChatGptCredentials? _own;

    public ChatGptSignIn(
        ChatGptCredentialStore store,
        string codexHome,
        ChatGptOAuth oauth,
        TimeProvider? time = null,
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

    public async Task<ChatGptAccess> GetAccessAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Recheck both sources near expiry so a new CodeNinja sign-in takes precedence.
            if (_own is null && _codex is { State: CodexAuthState.Usable, ExpiresAt: { } codexExpiry, AccessToken: { } codexToken }
                             && codexExpiry - _time.GetUtcNow() > _refreshWindow)
            {
                return new ChatGptAccess(codexToken, _codex.AccountId, ChatGptSource.Codex);
            }

            if (await GetOwnCoreAsync(cancellationToken) is { } own)
            {
                return new ChatGptAccess(own.AccessToken, own.AccountId, ChatGptSource.CodeNinja);
            }

            return GetCodexCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ChatGptCredentials?> GetOwnAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await GetOwnCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    // `login status` must work offline without refreshing credentials.
    public ChatGptSignInStatus Describe()
    {
        var now = _time.GetUtcNow();
        var codex = CodexAuthReader.Read(CodexHome);

        if (LoadOwn() is { } own)
        {
            return new ChatGptSignInStatus(
                ChatGptSource.CodeNinja,
                Store.FilePath,
                own.Identity.Email,
                own.ExpiresAt,
                own.ExpiresAt is { } ownExpiry && ownExpiry <= now,
                codex);
        }

        if (codex.State == CodexAuthState.Usable)
        {
            return new ChatGptSignInStatus(
                ChatGptSource.Codex,
                codex.AuthPath,
                codex.Email,
                codex.ExpiresAt,
                codex.ExpiresAt <= now,
                codex);
        }

        return new ChatGptSignInStatus(Source: null, Path: null, Email: null, ExpiresAt: null, Expired: false, Codex: codex);
    }

    /// <summary>
    ///     Profile selection must work offline. Expired CodeNinja credentials are still candidates because the first
    ///     request can refresh them. Only Codex can refresh its own sign-in.
    /// </summary>
    public ChatGptSignInException? FindProblem()
    {
        if (LoadOwn() is not null)
        {
            return null;
        }

        return CodexProblem(CodexAuthReader.Read(CodexHome), _time.GetUtcNow());
    }

    private static bool NeedsRefresh(ChatGptCredentials credentials, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        if (credentials.ExpiresAt is { } expiresAt)
        {
            return expiresAt - now <= _refreshWindow;
        }

        return credentials.LastRefresh is not { } lastRefresh || now - lastRefresh > _unknownExpiryRefreshAge;
    }

    private async Task<ChatGptCredentials?> GetOwnCoreAsync(CancellationToken cancellationToken)
    {
        _own ??= LoadOwn();

        if (_own is null)
        {
            return null;
        }

        if (!NeedsRefresh(_own, _time.GetUtcNow()))
        {
            return _own;
        }

        _own = await RefreshAsync(_own, cancellationToken);

        return _own;
    }

    // Re-read under the lock: another process may have refreshed the token or signed out while we waited.
    private async Task<ChatGptCredentials?> RefreshAsync(ChatGptCredentials held, CancellationToken cancellationToken)
    {
        IDisposable fileLock;
        try
        {
            fileLock = await Store.AcquireLockAsync(LockTimeout, cancellationToken);
        }
        catch (ChatGptStoreException ex)
        {
            return KeepOrThrow(held, ex.Message, ex);
        }

        using (fileLock)
        {
            var current = LoadOwn();

            if (current is null)
            {
                return null;
            }

            var now = _time.GetUtcNow();

            if (!NeedsRefresh(current, now))
            {
                return current;
            }

            ChatGptTokenResponse tokens;
            try
            {
                tokens = await _oauth.RefreshAsync(current.RefreshToken, cancellationToken);
            }
            catch (ChatGptOAuthException ex) when (ex.IsPermanent)
            {
                throw new ChatGptSignInException(
                    $"the ChatGPT sign-in in {Store.FilePath} can no longer be refreshed ({ex.Message})",
                    LoginHint,
                    ex);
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

    private ChatGptCredentials KeepOrThrow(ChatGptCredentials held, string reason, Exception inner)
    {
        if (held.ExpiresAt is not { } expiresAt || expiresAt > _time.GetUtcNow())
        {
            return held;
        }

        throw new ChatGptSignInException(
            $"the ChatGPT sign-in in {Store.FilePath} has expired and could not be refreshed ({reason})",
            LoginHint,
            inner);
    }

    private ChatGptAccess GetCodexCore()
    {
        var now = _time.GetUtcNow();

        // Refreshing here would rotate Codex's token and sign the CLI out. Codex may have refreshed it meanwhile.
        var codex = _codex is { State: CodexAuthState.Usable } held && held.ExpiresAt!.Value - now > _refreshWindow
            ? held
            : CodexAuthReader.Read(CodexHome);

        _codex = codex;

        if (CodexProblem(codex, now) is { } problem)
        {
            throw problem;
        }

        return new ChatGptAccess(codex.AccessToken!, codex.AccountId, ChatGptSource.Codex);
    }

    // Profile selection and actual requests must agree on which Codex credentials are usable.
    private static ChatGptSignInException? CodexProblem(CodexAuthStatus codex, DateTimeOffset now)
    {
        return codex.State switch
        {
            CodexAuthState.Usable when codex.ExpiresAt!.Value > now => null,
            CodexAuthState.Usable => new ChatGptSignInException(
                $"the Codex CLI sign-in in {codex.AuthPath} expired {ChatGptCredentials.Format(codex.ExpiresAt)}",
                CodexHint),
            CodexAuthState.Keyring => new ChatGptSignInException(
                "not signed in to ChatGPT: Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read",
                LoginHint),
            CodexAuthState.Unusable => new ChatGptSignInException(
                $"not signed in to ChatGPT: the Codex CLI sign-in in {codex.AuthPath} is unusable ({codex.Reason})",
                LoginHint),
            _ => new ChatGptSignInException("not signed in to ChatGPT", LoginHint)
        };
    }

    private ChatGptCredentials? LoadOwn()
    {
        var load = Store.Load();
        if (load.Warning is { } warning)
        {
            Warn(warning);
        }

        return load.Credentials;
    }

    /// <summary>Safe without <see cref="_gate" />: <see cref="Describe" /> and <see cref="FindProblem" /> call it ungated.</summary>
    private void Warn(string message)
    {
        if (_warn is null)
        {
            return;
        }

        lock (_warned)
        {
            if (!_warned.Add(message))
            {
                return;
            }
        }

        _warn(message);
    }
}
