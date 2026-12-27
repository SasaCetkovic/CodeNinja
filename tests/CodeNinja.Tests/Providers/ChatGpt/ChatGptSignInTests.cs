using System.Text;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>
/// <see cref="ChatGptSignIn.GetAccessAsync"/>, the API Story 14.2 signs requests with (Story 14.1): precedence, the own
/// sign-in's refresh under the lock and its failures, the Codex re-read, the network-free <see cref="ChatGptSignIn.FindProblem"/>,
/// the credentials file (0600 writes, 0700 folder) and the auth paths. Nothing here reads the developer's state or Codex
/// folder: every path is under a temp root.
/// </summary>
public sealed class ChatGptSignInTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-chatgpt-signin-").FullName;
    private readonly FakeClock _clock = new();
    private readonly SeededSecrets _seeded = new();
    private readonly List<string> _warnings = [];

    private string StateHome => Path.Combine(_root, "state");
    private string AuthPath => AuthPaths.CodeNinjaAuthFile(StateHome);
    private string CodexHome => Path.Combine(_root, "codex");
    private string CodexAuthPath => Path.Combine(CodexHome, "auth.json");

    /// <summary>
    /// Every test that seeds a Codex file goes through <see cref="WriteCodex"/>, and the file the test left is checked
    /// here: nothing the sign-in did may change its bytes, last-write time or mode (AC).
    /// </summary>
    public void Dispose()
    {
        try
        {
            _codexSnapshot?.AssertUnchanged(CodexAuthPath);
            if (Directory.Exists(CodexHome))
            {
                Assert.All(Directory.EnumerateFileSystemEntries(CodexHome).Select(Path.GetFileName),
                    name => Assert.Contains(name, new[] { "auth.json", "config.toml" }));
            }
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private FileSnapshot? _codexSnapshot;

    private string WriteCodex(DateTimeOffset? accessExpiresAt, string? authMode = "chatgpt")
    {
        string access = _seeded.WriteCodex(CodexHome, accessExpiresAt, authMode);
        _codexSnapshot = FileSnapshot.Of(CodexAuthPath);
        return access;
    }

    /// <summary>
    /// Seeds the Codex folder with nothing, the keyring store, an API key, or a ChatGPT sign-in expiring at
    /// <paramref name="expiresAt"/> (whose access token it returns).
    /// </summary>
    private string? SeedCodex(string kind, DateTimeOffset expiresAt)
    {
        switch (kind)
        {
            case "none":
                return null;
            case "keyring":
                Directory.CreateDirectory(CodexHome);
                File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");
                return null;
            case "apikey":
                WriteCodex(FakeClock.Start.AddHours(2), authMode: "apikey");
                return null;
            default:
                return WriteCodex(expiresAt);
        }
    }

    private void WriteCorruptOwn()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        File.WriteAllText(AuthPath, "{ not json");
    }

    private ChatGptSignIn SignIn(HttpMessageHandler? handler = null, TimeSpan? httpTimeout = null)
    {
        var http = new HttpClient(handler ?? new UnreachableHandler());
        if (httpTimeout is { } timeout) http.Timeout = timeout;
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthPath), CodexHome, new ChatGptOAuth(http), _clock, line =>
        {
            lock (_warnings) _warnings.Add(line);
        });
    }

    /// <summary>A transport that counts the requests it passes on.</summary>
    private sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _count;

        public int Count => _count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static UnixFileMode Mode(string path) => OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(path);

    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // ---- Paths ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AuthPaths_FollowXdgStateHome_AndCodexHome()
    {
        string home = Path.Combine(_root, "home");
        string fallback = Path.Combine(home, ".local", "state", "codeninja", "auth.json");
        Assert.Equal(Path.Combine(StateHome, "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile(StateHome, home));
        Assert.Equal(fallback, AuthPaths.CodeNinjaAuthFile(" ", home));
        Assert.Equal(fallback, AuthPaths.CodeNinjaAuthFile("", home));
        // The XDG spec ignores a relative value; using it would put tokens under the current folder, often a project.
        Assert.Equal(fallback, AuthPaths.CodeNinjaAuthFile("relative/state", home));
        Assert.Equal(fallback, AuthPaths.CodeNinjaAuthFile("./state", home));
        if (OperatingSystem.IsWindows()) Assert.Equal(fallback, AuthPaths.CodeNinjaAuthFile("/s", home));
        // Codex itself resolves a relative CODEX_HOME against the current folder, so it is used as it is.
        Assert.Equal("relative/codex", AuthPaths.CodexHome("relative/codex", home));
        Assert.Equal(CodexHome, AuthPaths.CodexHome(CodexHome, home));
        Assert.Equal(Path.Combine(home, ".codex"), AuthPaths.CodexHome(" ", home));
    }

    // ---- The credentials file -----------------------------------------------------------------------------------

    [Fact]
    public void Save_Writes0600_CreatesTheFolder0700_AndRoundTrips()
    {
        var credentials = new ChatGptCredentials(TestJwt.Id(), TestJwt.Access(FakeClock.Start.AddHours(1)), "refresh-1",
            "acct-1", FakeClock.Start.AddHours(1), FakeClock.Start);
        var store = new ChatGptCredentialStore(AuthPath);

        // No token text in what a log line or an exception could show.
        foreach (string text in new[]
                 {
                     credentials.ToString(), new ChatGptAccess(credentials.AccessToken, "acct-1", ChatGptSource.CodeNinja).ToString(),
                     new ChatGptStoreLoad(credentials, null).ToString()
                 })
        {
            Assert.DoesNotContain(credentials.IdToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(credentials.AccessToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(credentials.RefreshToken, text, StringComparison.Ordinal);
        }

        store.Save(credentials);

        string folder = Path.GetDirectoryName(AuthPath)!;
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Mode0600, Mode(AuthPath));
            Assert.Equal(Mode0700, Mode(folder));
            Assert.Equal(Mode0700, Mode(StateHome));
        }
        byte[] bytes = File.ReadAllBytes(AuthPath);
        Assert.NotEqual(0xEF, bytes[0]);
        var entry = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!["chatgpt"]!.AsObject();
        Assert.Equal(["idToken", "accessToken", "refreshToken", "accountId", "expiresAt", "lastRefresh"], entry.Select(p => p.Key));
        Assert.Equal("2026-10-04T13:00:00Z", entry["expiresAt"]!.GetValue<string>());
        Assert.Equal("2026-10-04T12:00:00Z", entry["lastRefresh"]!.GetValue<string>());
        Assert.Equal(credentials, store.Load().Credentials);
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp"));

        // A looser file is replaced by a 0600 one; an existing folder keeps its mode.
        const UnixFileMode looseFolder = Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                                         UnixFileMode.OtherExecute;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(folder, looseFolder);
            File.SetUnixFileMode(AuthPath, Mode0600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        store.Save(new ChatGptCredentials("i", "a", "r", null, null, null));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(looseFolder, Mode(folder));
            Assert.Equal(Mode0600, Mode(AuthPath));
        }
        var replaced = JsonNode.Parse(File.ReadAllText(AuthPath))!["chatgpt"]!;
        Assert.Null(replaced["expiresAt"]);
        Assert.Null(replaced["accountId"]);
    }

    // ---- Precedence --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("own", "chatgpt", ChatGptSource.CodeNinja)]
    [InlineData("none", "chatgpt", ChatGptSource.Codex)]
    // A corrupt own file warns once, naming it, is left as it is, and counts as no sign-in.
    [InlineData("corrupt", "chatgpt", ChatGptSource.Codex)]
    [InlineData("none", "none", null)]
    [InlineData("none", "keyring", null)]
    [InlineData("none", "apikey", null)]
    public async Task Precedence_OwnSignInWins_ThenTheCodexOneReadOnly_WithoutNetwork(string own, string codex, ChatGptSource? source)
    {
        var ownCredentials = own == "own" ? _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1)) : null;
        if (own == "corrupt") WriteCorruptOwn();
        string? codexAccess = SeedCodex(codex, FakeClock.Start.AddHours(2));
        var handler = new UnreachableHandler();
        var signIn = SignIn(handler);

        if (source is null)
        {
            var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => signIn.GetAccessAsync());

            Assert.Contains("codeninja login chatgpt", ex.Message, StringComparison.Ordinal);
            ChatGptOAuthTests.AssertNoSecret(ex, _seeded.All);
        }
        else
        {
            var access = await signIn.GetAccessAsync();

            Assert.Equal(source == ChatGptSource.CodeNinja
                ? new ChatGptAccess(ownCredentials!.AccessToken, "acct-own", ChatGptSource.CodeNinja)
                : new ChatGptAccess(codexAccess!, "acct-codex", ChatGptSource.Codex), access);
            Assert.Equal(access, await signIn.GetAccessAsync());
        }

        Assert.Equal(0, handler.Count);
        if (own == "corrupt")
        {
            Assert.Contains(AuthPath, Assert.Single(_warnings), StringComparison.Ordinal);
            Assert.Equal("{ not json", File.ReadAllText(AuthPath));
        }
        else
        {
            Assert.Empty(_warnings);
            Assert.Equal(own == "own", File.Exists(AuthPath));
        }
    }

    // ---- Own sign-in refresh -----------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    // A response that leaves the id and refresh tokens out keeps the old ones.
    [InlineData(true)]
    public async Task OwnNearExpiry_RefreshesOnce_AndSavesTheRotatedTokens0600(bool partial)
    {
        var old = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        WriteCodex(FakeClock.Start.AddHours(2));
        string partialAccess = TestJwt.Access(FakeClock.Start.AddHours(3));
        var recorded = RecordedExchangeHandler.Load("refresh.json");
        var handler = new CountingHandler(partial
            ? new StaticHandler(200, $$"""{"access_token":"{{partialAccess}}"}""")
            : recorded);
        var signIn = SignIn(handler);

        var access = await signIn.GetAccessAsync();
        var again = await signIn.GetAccessAsync();

        Assert.Equal(1, handler.Count);
        Assert.Equal(access, again);
        Assert.Equal(ChatGptSource.CodeNinja, access.Source);
        var saved = new ChatGptCredentialStore(AuthPath).Load().Credentials!;
        if (partial)
        {
            Assert.Equal(partialAccess, access.AccessToken);
            Assert.Equal(partialAccess, saved.AccessToken);
            Assert.Equal(old.IdToken, saved.IdToken);
            Assert.Equal(old.RefreshToken, saved.RefreshToken);
            Assert.Equal(FakeClock.Start.AddHours(3), saved.ExpiresAt);
        }
        else
        {
            recorded.AssertComplete();
            Assert.Equal(new ChatGptAccess(recorded.Jwts["access"], "acct-refresh-fixture", ChatGptSource.CodeNinja), access);
            Assert.Equal(recorded.Jwts["id"], saved.IdToken);
            Assert.Equal(recorded.Jwts["access"], saved.AccessToken);
            Assert.Equal("fixture-rotated-refresh-token", saved.RefreshToken);
            Assert.Equal(FakeClock.Start.AddHours(2), saved.ExpiresAt);
            Assert.Equal(FakeClock.Start, saved.LastRefresh);
        }

        if (!OperatingSystem.IsWindows()) Assert.Equal(Mode0600, Mode(AuthPath));
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task ConcurrentRefresh_SendsOneRequest_AndBothGetTheNewToken()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var handler = RecordedExchangeHandler.Load("refresh.json");
        var first = SignIn(handler);
        var second = SignIn(handler);

        var results = await Task.WhenAll(Task.Run(() => first.GetAccessAsync()), Task.Run(() => second.GetAccessAsync()));

        handler.AssertComplete();
        Assert.Single(handler.Requests);
        Assert.All(results, access => Assert.Equal(handler.Jwts["access"], access.AccessToken));
        Assert.Equal("fixture-rotated-refresh-token", new ChatGptCredentialStore(AuthPath).Load().Credentials!.RefreshToken);
    }

    [Theory]
    [InlineData("revoked", false, false)]
    [InlineData("unavailable", false, true)]
    [InlineData("timeout", false, true)]
    [InlineData("unavailable", true, false)]
    [InlineData("unreachable", true, false)]
    public async Task RefreshFailure_KeepsTheOldTokenWhileTransientAndUnexpired_ElseSaysToRunLogin_AndLeavesTheFile(string failure,
        bool expired, bool keepsOldToken)
    {
        var own = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(expired ? -1 : 2));
        var before = FileSnapshot.Of(AuthPath);
        var recorded = failure switch
        {
            "revoked" => RecordedExchangeHandler.Load("refresh-revoked.json"),
            "unavailable" => RecordedExchangeHandler.Load("refresh-unavailable.json"),
            _ => null
        };
        HttpMessageHandler handler = recorded ?? (failure == "timeout" ? new HangingHandler() : (HttpMessageHandler)new UnreachableHandler());
        var signIn = SignIn(handler, failure == "timeout" ? TimeSpan.FromMilliseconds(100) : null);

        if (keepsOldToken)
        {
            Assert.Equal(new ChatGptAccess(own.AccessToken, "acct-own", ChatGptSource.CodeNinja), await signIn.GetAccessAsync());
        }
        else
        {
            var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => signIn.GetAccessAsync());

            Assert.Contains("codeninja login chatgpt", ex.Message, StringComparison.Ordinal);
            ChatGptOAuthTests.AssertNoSecret(ex, (recorded?.Secrets ?? []).Concat(_seeded.All));
            // A raw error body is never quoted.
            Assert.DoesNotContain("upstream-raw-body-sentinel", ex.ToString(), StringComparison.Ordinal);
        }

        recorded?.AssertComplete();
        before.AssertUnchanged(AuthPath);
    }

    [Session.PlatformFact(Session.Needs.Unprivileged)]
    public async Task RefreshSucceeded_ButTheSaveFailed_WarnsOnce_AndReturnsTheRotatedToken()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var before = FileSnapshot.Of(AuthPath);
        string folder = Path.GetDirectoryName(AuthPath)!;
        // Allow reads and lock acquisition, but block replacement on Windows or temp creation on Unix.
        File.WriteAllText(AuthPath + ".lock", string.Empty);
        using var preventReplace = OperatingSystem.IsWindows() ? File.OpenRead(AuthPath) : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var handler = RecordedExchangeHandler.Load("refresh.json");

            var access = await SignIn(handler).GetAccessAsync();

            handler.AssertComplete();
            Assert.Equal(handler.Jwts["access"], access.AccessToken);
            string warning = Assert.Single(_warnings);
            Assert.StartsWith("warning: ", warning, StringComparison.Ordinal);
            foreach (string secret in handler.Secrets.Concat(_seeded.All))
            {
                Assert.DoesNotContain(secret, warning, StringComparison.Ordinal);
            }

            before.AssertUnchanged(AuthPath);
            Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp", new EnumerationOptions { AttributesToSkip = 0 }));
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, Mode0700);
        }
    }

    // ---- Codex re-read -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    // Still expired on the re-read: the error names both ways to sign in again.
    [InlineData(false)]
    public async Task CodexNearExpiry_IsReadAgain_AndAFreshFileIsUsed_NeverWritten(bool refreshedByTheCodexCli)
    {
        string near = WriteCodex(FakeClock.Start.AddMinutes(2));
        var handler = new UnreachableHandler();
        var signIn = SignIn(handler);

        Assert.Equal(near, (await signIn.GetAccessAsync()).AccessToken);

        if (refreshedByTheCodexCli)
        {
            string fresh = WriteCodex(FakeClock.Start.AddHours(1));

            Assert.Equal(new ChatGptAccess(fresh, "acct-codex", ChatGptSource.Codex), await signIn.GetAccessAsync());
        }
        else
        {
            _clock.Advance(TimeSpan.FromMinutes(3));

            var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => signIn.GetAccessAsync());

            Assert.Contains("codeninja login chatgpt", ex.Message, StringComparison.Ordinal);
            Assert.Contains("Codex CLI", ex.Message, StringComparison.Ordinal);
            ChatGptOAuthTests.AssertNoSecret(ex, _seeded.All);
        }

        Assert.Equal(0, handler.Count);
        Assert.False(File.Exists(AuthPath));
    }

    // ---- FindProblem (Story 14.3) ------------------------------------------------------------------------------

    [Theory]
    [InlineData("none", "none", false)]
    [InlineData("fresh", "none", true)]
    // The own sign-in passes even when expired, whatever the Codex folder holds.
    [InlineData("expired", "none", true)]
    [InlineData("expired", "expired", true)]
    [InlineData("none", "chatgpt", true)]
    [InlineData("none", "expired", false)]
    [InlineData("none", "keyring", false)]
    [InlineData("none", "apikey", false)]
    // A corrupt own file is no sign-in, and warns once however many threads ask.
    [InlineData("corrupt", "none", false)]
    public async Task FindProblem_IsTheProblemGetAccessAsyncWouldThrow_WithoutNetworkRefreshOrWrite(string own, string codex, bool passes)
    {
        switch (own)
        {
            case "fresh":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
                break;
            case "expired":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddDays(-30));
                break;
            case "corrupt":
                WriteCorruptOwn();
                break;
        }

        SeedCodex(codex, codex == "expired" ? FakeClock.Start.AddMinutes(-1) : FakeClock.Start.AddMinutes(1));
        var ownBefore = File.Exists(AuthPath) ? FileSnapshot.Of(AuthPath) : null;
        var handler = new UnreachableHandler();
        var signIn = SignIn(handler);

        var problems = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(signIn.FindProblem)));

        Assert.All(problems, problem => Assert.Equal(passes, problem is null));
        Assert.Single(problems.Select(problem => problem?.Message).Distinct());
        Assert.Equal(own == "corrupt" ? 1 : 0, _warnings.Count);
        Assert.Equal(0, handler.Count);
        ownBefore?.AssertUnchanged(AuthPath);
        string ownFolder = Path.GetDirectoryName(AuthPath)!;
        if (own == "none") Assert.False(Directory.Exists(ownFolder));
        else Assert.Equal(["auth.json"], Directory.EnumerateFileSystemEntries(ownFolder).Select(Path.GetFileName));

        if (!passes)
        {
            var thrown = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync());
            Assert.Equal(thrown.Message, problems[0]!.Message);
            ChatGptOAuthTests.AssertNoSecret(problems[0]!, _seeded.All);
        }
    }
}
