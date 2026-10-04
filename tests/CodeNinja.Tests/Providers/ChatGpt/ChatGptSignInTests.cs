using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>
/// <see cref="ChatGptSignIn.GetAccessAsync"/>, the API Story 14.2 signs requests with (Story 14.1): precedence, the own
/// sign-in's refresh under the lock, the Codex re-read, the failure messages, the network-free status snapshot, the
/// credentials file (0600 writes, 0700 folder, corrupt files) and the JWT claims. Nothing here reads the developer's
/// state or Codex folder: every path is under a temp root.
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

    private ChatGptSignIn SignIn(HttpMessageHandler? handler = null, TimeSpan? httpTimeout = null)
    {
        var http = new HttpClient(handler ?? new UnreachableHandler());
        if (httpTimeout is { } timeout) http.Timeout = timeout;
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthPath), CodexHome, new ChatGptOAuth(http), _clock, line =>
        {
            lock (_warnings) _warnings.Add(line);
        });
    }

    /// <summary>Whether this process can still write to a folder after its permissions were removed (it runs as root).</summary>
    private static bool CanWrite(string folder)
    {
        try
        {
            string probe = Path.Combine(folder, ".probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static UnixFileMode Mode(string path) => OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(path);

    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // ---- Paths ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AuthPaths_FollowXdgStateHome_AndCodexHome()
    {
        Assert.Equal(Path.Combine("/s", "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile("/s", "/h"));
        Assert.Equal(Path.Combine("/h", ".local", "state", "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile(" ", "/h"));
        Assert.Equal(Path.Combine("/h", ".local", "state", "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile("", "/h"));
        // The XDG spec ignores a relative value; using it would put tokens under the current folder, often a project.
        Assert.Equal(Path.Combine("/h", ".local", "state", "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile("relative/state", "/h"));
        Assert.Equal(Path.Combine("/h", ".local", "state", "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile("./state", "/h"));
        // Codex itself resolves a relative CODEX_HOME against the current folder, so it is used as it is.
        Assert.Equal("relative/codex", AuthPaths.CodexHome("relative/codex", "/h"));
        Assert.Equal("/c", AuthPaths.CodexHome("/c", "/h"));
        Assert.Equal(Path.Combine("/h", ".codex"), AuthPaths.CodexHome(" ", "/h"));
    }

    // ---- Claims and redaction ------------------------------------------------------------------------------------

    [Fact]
    public void Claims_AreReadWithoutVerifyingTheSignature()
    {
        string id = TestJwt.Id("acct-1", "a@example.com", "pro");
        Assert.Equal(new ChatGptIdentity("acct-1", "a@example.com", "pro"), ChatGptJwt.ReadIdentity(id));
        Assert.Equal(new ChatGptIdentity("acct-2", "p@example.com", null),
            ChatGptJwt.ReadIdentity(TestJwt.Id("acct-2", "p@example.com", null, emailInProfileClaim: true)));
        Assert.Equal(FakeClock.Start.AddMinutes(30), ChatGptJwt.ReadExpiry(TestJwt.Access(FakeClock.Start.AddMinutes(30))));

        Assert.Null(ChatGptJwt.ReadExpiry(TestJwt.Access(null)));
        Assert.Null(ChatGptJwt.ReadExpiry("not-a-jwt"));
        Assert.Null(ChatGptJwt.ReadExpiry("a.!!!.c"));
        Assert.Null(ChatGptJwt.ReadExpiry(null));
        Assert.Null(ChatGptJwt.ReadExpiry(TestJwt.Create(new JsonObject { ["exp"] = "soon" })));
        Assert.Equal(new ChatGptIdentity(null, null, null), ChatGptJwt.ReadIdentity("x.e30.y"));
    }

    [Fact]
    public void ToString_NeverContainsTokenText()
    {
        var credentials = new ChatGptCredentials("id-token-text", "access-token-text", "refresh-token-text", "acct",
            FakeClock.Start, FakeClock.Start);
        var access = new ChatGptAccess("access-token-text", "acct", ChatGptSource.CodeNinja);

        foreach (string text in new[] { credentials.ToString(), access.ToString(), new ChatGptStoreLoad(credentials, null).ToString() })
        {
            Assert.DoesNotContain("token-text", text, StringComparison.Ordinal);
            Assert.Contains("acct", text, StringComparison.Ordinal);
        }
    }

    // ---- The credentials file -----------------------------------------------------------------------------------

    [Fact]
    public void Save_Writes0600_CreatesTheFolder0700_AndRoundTrips()
    {
        if (OperatingSystem.IsWindows()) return;
        var credentials = new ChatGptCredentials(TestJwt.Id(), TestJwt.Access(FakeClock.Start.AddHours(1)), "refresh-1",
            "acct-1", FakeClock.Start.AddHours(1), FakeClock.Start);
        var store = new ChatGptCredentialStore(AuthPath);

        store.Save(credentials);

        Assert.Equal(Mode0600, Mode(AuthPath));
        Assert.Equal(Mode0700, Mode(Path.GetDirectoryName(AuthPath)!));
        Assert.Equal(Mode0700, Mode(StateHome));
        byte[] bytes = File.ReadAllBytes(AuthPath);
        Assert.NotEqual(0xEF, bytes[0]);
        var entry = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!["chatgpt"]!.AsObject();
        Assert.Equal(["idToken", "accessToken", "refreshToken", "accountId", "expiresAt", "lastRefresh"], entry.Select(p => p.Key));
        Assert.Equal("2026-10-04T13:00:00Z", entry["expiresAt"]!.GetValue<string>());
        Assert.Equal("2026-10-04T12:00:00Z", entry["lastRefresh"]!.GetValue<string>());
        Assert.Equal(credentials, store.Load().Credentials);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(AuthPath)!, "*.tmp"));
    }

    [Fact]
    public void Save_LeavesAnExistingFolderMode_AndReplacesALooserFileWith0600()
    {
        if (OperatingSystem.IsWindows()) return;
        string folder = Path.GetDirectoryName(AuthPath)!;
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.WriteAllText(AuthPath, "{}");
        File.SetUnixFileMode(AuthPath, Mode0600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        new ChatGptCredentialStore(AuthPath).Save(new ChatGptCredentials("i", "a", "r", null, null, null));

        Assert.Equal(Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
            Mode(folder));
        Assert.Equal(Mode0600, Mode(AuthPath));
        var entry = JsonNode.Parse(File.ReadAllText(AuthPath))!["chatgpt"]!;
        Assert.Null(entry["expiresAt"]);
        Assert.Null(entry["accountId"]);
    }

    [Theory]
    [InlineData("{ not json", "it is not valid JSON")]
    [InlineData("[]", "it is not a JSON object")]
    [InlineData("""{"chatgpt":{"accessToken":"a"}}""", "its chatgpt entry is incomplete or malformed")]
    [InlineData("""{"chatgpt":{"accessToken":"a","refreshToken":"r","expiresAt":"tomorrow"}}""", "its chatgpt entry is incomplete or malformed")]
    [InlineData("""{"chatgpt":"text"}""", "its chatgpt entry is incomplete or malformed")]
    public async Task CorruptFile_WarnsOnceNamingIt_AndIsIgnored(string content, string reason)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        File.WriteAllText(AuthPath, content);
        string codexAccess = WriteCodex(FakeClock.Start.AddHours(2));
        var signIn = SignIn();

        var access = await signIn.GetAccessAsync();
        await signIn.GetAccessAsync();
        signIn.Describe();

        Assert.Equal(ChatGptSource.Codex, access.Source);
        Assert.Equal(codexAccess, access.AccessToken);
        Assert.Equal($"warning: ignoring the ChatGPT sign-in in {AuthPath}: {reason}", Assert.Single(_warnings));
        Assert.Equal(content, File.ReadAllText(AuthPath));
    }

    [Fact]
    public void EmptyObjectOrNullEntry_IsNoSignIn_WithoutAWarning()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        File.WriteAllText(AuthPath, """{"chatgpt":null}""");

        Assert.Equal(new ChatGptStoreLoad(null, null), new ChatGptCredentialStore(AuthPath).Load());
    }

    [Fact]
    public void UnreadableFile_Warns()
    {
        if (OperatingSystem.IsWindows()) return;
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        File.SetUnixFileMode(AuthPath, UnixFileMode.None);
        try
        {
            try
            {
                File.ReadAllBytes(AuthPath);
                return; // Running as root: permissions do not apply.
            }
            catch (UnauthorizedAccessException)
            {
            }

            var load = new ChatGptCredentialStore(AuthPath).Load();
            Assert.Null(load.Credentials);
            Assert.StartsWith($"warning: ignoring the ChatGPT sign-in in {AuthPath}: cannot read it (", load.Warning, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(AuthPath, Mode0600);
        }
    }

    // ---- Precedence --------------------------------------------------------------------------------------------

    [Fact]
    public async Task OwnSignIn_WinsOverCodex_WithoutNetwork()
    {
        var own = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        WriteCodex(FakeClock.Start.AddHours(2));
        var codexBefore = FileSnapshot.Of(CodexAuthPath);
        var handler = new UnreachableHandler();

        var access = await SignIn(handler).GetAccessAsync();

        Assert.Equal(new ChatGptAccess(own.AccessToken, "acct-own", ChatGptSource.CodeNinja), access);
        Assert.Equal(0, handler.Count);
        codexBefore.AssertUnchanged(CodexAuthPath);
    }

    [Fact]
    public async Task CodexOnly_IsUsedReadOnly()
    {
        string codexAccess = WriteCodex(FakeClock.Start.AddHours(2));
        var before = FileSnapshot.Of(CodexAuthPath);
        var handler = new UnreachableHandler();
        var signIn = SignIn(handler);

        var access = await signIn.GetAccessAsync();
        var again = await signIn.GetAccessAsync();

        Assert.Equal(new ChatGptAccess(codexAccess, "acct-codex", ChatGptSource.Codex), access);
        Assert.Equal(access, again);
        Assert.Equal(0, handler.Count);
        before.AssertUnchanged(CodexAuthPath);
        Assert.False(File.Exists(AuthPath));
        Assert.Equal(new[] { "auth.json" }, Directory.EnumerateFileSystemEntries(CodexHome).Select(Path.GetFileName));
    }

    [Fact]
    public async Task NoSignIn_SaysToRunLogin()
    {
        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync());

        Assert.Equal("not signed in to ChatGPT; run codeninja login chatgpt", ex.Message);
    }

    [Fact]
    public async Task KeyringAndUnusableCodex_SayWhy_AndToRunLogin()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");
        var keyring = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync());
        Assert.Contains("OS keyring", keyring.Message, StringComparison.Ordinal);
        Assert.EndsWith("; run codeninja login chatgpt", keyring.Message, StringComparison.Ordinal);

        File.Delete(Path.Combine(CodexHome, "config.toml"));
        WriteCodex(FakeClock.Start.AddHours(2), authMode: "apikey");
        var unusable = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync());
        Assert.Equal($"not signed in to ChatGPT: the Codex CLI sign-in in {CodexAuthPath} is unusable (it is not a ChatGPT sign-in); " +
                     "run codeninja login chatgpt", unusable.Message);
    }

    // ---- Own sign-in refresh -----------------------------------------------------------------------------------

    [Fact]
    public async Task OwnNearExpiry_RefreshesOnce_AndSavesTheRotatedTokens0600()
    {
        var old = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        WriteCodex(FakeClock.Start.AddHours(2));
        var codexBefore = FileSnapshot.Of(CodexAuthPath);
        var handler = RecordedExchangeHandler.Load("refresh.json");
        var signIn = SignIn(handler);

        var access = await signIn.GetAccessAsync();
        var again = await signIn.GetAccessAsync();

        handler.AssertComplete();
        Assert.Single(handler.Requests);
        Assert.Equal(new ChatGptAccess(handler.Jwts["access"], "acct-refresh-fixture", ChatGptSource.CodeNinja), access);
        Assert.Equal(access, again);
        var saved = new ChatGptCredentialStore(AuthPath).Load().Credentials!;
        Assert.Equal(handler.Jwts["id"], saved.IdToken);
        Assert.Equal(handler.Jwts["access"], saved.AccessToken);
        Assert.Equal("fixture-rotated-refresh-token", saved.RefreshToken);
        Assert.Equal(FakeClock.Start.AddHours(2), saved.ExpiresAt);
        Assert.Equal(FakeClock.Start, saved.LastRefresh);
        Assert.NotEqual(old.RefreshToken, saved.RefreshToken);
        if (!OperatingSystem.IsWindows()) Assert.Equal(Mode0600, Mode(AuthPath));
        codexBefore.AssertUnchanged(CodexAuthPath);
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task RefreshKeepsTokensTheResponseLeavesOut()
    {
        var old = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(1));
        string newAccess = TestJwt.Access(FakeClock.Start.AddHours(3));

        var access = await SignIn(new StaticHandler(200, $$"""{"access_token":"{{newAccess}}"}""")).GetAccessAsync();

        Assert.Equal(newAccess, access.AccessToken);
        var saved = new ChatGptCredentialStore(AuthPath).Load().Credentials!;
        Assert.Equal(old.IdToken, saved.IdToken);
        Assert.Equal(old.RefreshToken, saved.RefreshToken);
        Assert.Equal(FakeClock.Start.AddHours(3), saved.ExpiresAt);
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(7, false)]
    public async Task UnknownExpiry_RefreshesOnlyAfterEightDays(int daysSinceRefresh, bool refreshes)
    {
        var own = _seeded.WriteOwn(AuthPath, expiresAt: null, lastRefresh: FakeClock.Start.AddDays(-daysSinceRefresh));
        var handler = RecordedExchangeHandler.Load("refresh.json");

        var access = await SignIn(handler).GetAccessAsync();

        Assert.Equal(refreshes ? 1 : 0, handler.Requests.Count);
        Assert.Equal(refreshes ? handler.Jwts["access"] : own.AccessToken, access.AccessToken);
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

    [Fact]
    public async Task RefreshRevoked_SaysToRunLogin_AndKeepsTheFile()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var before = FileSnapshot.Of(AuthPath);
        var handler = RecordedExchangeHandler.Load("refresh-revoked.json");

        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn(handler).GetAccessAsync());

        handler.AssertComplete();
        Assert.Equal($"the ChatGPT sign-in in {AuthPath} can no longer be refreshed (the token refresh failed with HTTP 400 " +
                     "(invalid_grant: The refresh token was revoked.)); run codeninja login chatgpt", ex.Message);
        ChatGptOAuthTests.AssertNoSecret(ex, handler.Secrets.Concat(_seeded.All));
        before.AssertUnchanged(AuthPath);
    }

    [Fact]
    public async Task TransientRefreshFailure_KeepsTheOldTokenWhileUnexpired()
    {
        var own = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var before = FileSnapshot.Of(AuthPath);
        var handler = RecordedExchangeHandler.Load("refresh-unavailable.json");

        var access = await SignIn(handler).GetAccessAsync();

        handler.AssertComplete();
        Assert.Equal(own.AccessToken, access.AccessToken);
        Assert.Equal(ChatGptSource.CodeNinja, access.Source);
        before.AssertUnchanged(AuthPath);
    }

    [Fact]
    public async Task RefreshTimeout_KeepsTheOldTokenWhileUnexpired()
    {
        var own = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var before = FileSnapshot.Of(AuthPath);
        var handler = new HangingHandler();

        var access = await SignIn(handler, httpTimeout: TimeSpan.FromMilliseconds(100)).GetAccessAsync();

        Assert.Equal(new ChatGptAccess(own.AccessToken, "acct-own", ChatGptSource.CodeNinja), access);
        Assert.Equal(1, handler.Count);
        before.AssertUnchanged(AuthPath);
    }

    [Fact]
    public async Task RefreshSucceeded_ButTheSaveFailed_WarnsOnce_AndReturnsTheRotatedToken()
    {
        if (OperatingSystem.IsWindows()) return;
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var before = FileSnapshot.Of(AuthPath);
        string folder = Path.GetDirectoryName(AuthPath)!;
        // The lock file exists, so the refresh can lock it; the read-only folder then refuses the temp file.
        File.WriteAllText(AuthPath + ".lock", string.Empty);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (CanWrite(folder)) return; // Running as root: permissions do not apply.
            var handler = RecordedExchangeHandler.Load("refresh.json");

            var access = await SignIn(handler).GetAccessAsync();

            handler.AssertComplete();
            Assert.Equal(handler.Jwts["access"], access.AccessToken);
            string warning = Assert.Single(_warnings);
            Assert.StartsWith("warning: cannot save the refreshed ChatGPT sign-in: ", warning, StringComparison.Ordinal);
            foreach (string secret in handler.Secrets.Concat(_seeded.All))
            {
                Assert.DoesNotContain(secret, warning, StringComparison.Ordinal);
            }

            before.AssertUnchanged(AuthPath);
            Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp", new EnumerationOptions { AttributesToSkip = 0 }));
        }
        finally
        {
            File.SetUnixFileMode(folder, Mode0700);
        }
    }

    [Fact]
    public async Task FileRemovedWhileWaitingForTheLock_SendsNoRefresh_AndFallsThroughToCodex()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        string codexAccess = WriteCodex(FakeClock.Start.AddHours(2));
        var handler = RecordedExchangeHandler.Load("refresh.json");
        var signIn = SignIn(handler);

        Task<ChatGptAccess> pending;
        using (new FileStream(AuthPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            // The call runs synchronously until it waits for the lock, so it has read the own sign-in by now.
            pending = signIn.GetAccessAsync();
            Assert.False(pending.IsCompleted);
            File.Delete(AuthPath); // codeninja logout in another process.
        }

        var access = await pending.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new ChatGptAccess(codexAccess, "acct-codex", ChatGptSource.Codex), access);
        Assert.Empty(handler.Requests);
        Assert.False(File.Exists(AuthPath));
    }

    [Fact]
    public async Task TransientRefreshFailure_OnceExpired_SaysToRunLogin()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(-1));
        var handler = RecordedExchangeHandler.Load("refresh-unavailable.json");

        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn(handler).GetAccessAsync());

        Assert.Equal($"the ChatGPT sign-in in {AuthPath} has expired and could not be refreshed (the token refresh failed " +
                     "with HTTP 503); run codeninja login chatgpt", ex.Message);
        Assert.DoesNotContain("upstream-raw-body-sentinel", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NetworkDown_OnceExpired_SaysToRunLogin()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(-1));

        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn(new UnreachableHandler()).GetAccessAsync());

        Assert.EndsWith("; run codeninja login chatgpt", ex.Message, StringComparison.Ordinal);
        ChatGptOAuthTests.AssertNoSecret(ex, _seeded.All);
    }

    // ---- Codex re-read -----------------------------------------------------------------------------------------

    [Fact]
    public async Task CodexNearExpiry_IsReadAgain_AndAFreshFileIsUsed_NeverWritten()
    {
        string near = WriteCodex(FakeClock.Start.AddMinutes(2));
        var handler = new UnreachableHandler();
        var signIn = SignIn(handler);

        Assert.Equal(near, (await signIn.GetAccessAsync()).AccessToken);

        // The Codex CLI refreshes its own file meanwhile.
        string fresh = WriteCodex(FakeClock.Start.AddHours(1));
        var freshBefore = FileSnapshot.Of(CodexAuthPath);
        var access = await signIn.GetAccessAsync();

        Assert.Equal(new ChatGptAccess(fresh, "acct-codex", ChatGptSource.Codex), access);
        Assert.Equal(0, handler.Count);
        freshBefore.AssertUnchanged(CodexAuthPath);
        Assert.False(File.Exists(AuthPath));
    }

    [Fact]
    public async Task CodexStillExpiredOnReRead_NamesLoginAndTheCodexCli()
    {
        WriteCodex(FakeClock.Start.AddMinutes(2));
        var before = FileSnapshot.Of(CodexAuthPath);
        var signIn = SignIn();
        await signIn.GetAccessAsync();
        _clock.Advance(TimeSpan.FromMinutes(3));

        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => signIn.GetAccessAsync());

        Assert.Equal($"the Codex CLI sign-in in {CodexAuthPath} expired 2026-10-04T12:02:00Z; run codeninja login chatgpt " +
                     "or refresh the sign-in through the Codex CLI", ex.Message);
        before.AssertUnchanged(CodexAuthPath);
        ChatGptOAuthTests.AssertNoSecret(ex, _seeded.All);
    }

    [Fact]
    public async Task CodexExpiredAtFirstRead_NamesLoginAndTheCodexCli()
    {
        WriteCodex(FakeClock.Start.AddDays(-1));

        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync());

        Assert.Contains("codeninja login chatgpt", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Codex CLI", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OwnSignInMadeMeanwhile_TakesOverOnceTheCodexTokenNearsExpiry()
    {
        WriteCodex(FakeClock.Start.AddMinutes(10));
        var signIn = SignIn();
        Assert.Equal(ChatGptSource.Codex, (await signIn.GetAccessAsync()).Source);

        var own = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        Assert.Equal(ChatGptSource.Codex, (await signIn.GetAccessAsync()).Source);
        _clock.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal(new ChatGptAccess(own.AccessToken, "acct-own", ChatGptSource.CodeNinja), await signIn.GetAccessAsync());
    }

    // ---- Describe ----------------------------------------------------------------------------------------------

    [Fact]
    public void Describe_ReportsEachState_WithoutNetworkOrRefresh()
    {
        var handler = new UnreachableHandler();

        var none = SignIn(handler).Describe();
        Assert.Null(none.Source);
        Assert.Equal(CodexAuthState.Missing, none.Codex.State);

        WriteCodex(FakeClock.Start.AddMinutes(-5));
        var codexExpired = SignIn(handler).Describe();
        Assert.Equal(ChatGptSource.Codex, codexExpired.Source);
        Assert.Equal(CodexAuthPath, codexExpired.Path);
        Assert.Equal("codex@example.com", codexExpired.Email);
        Assert.True(codexExpired.Expired);

        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(1));
        var before = FileSnapshot.Of(AuthPath);
        var own = SignIn(handler).Describe();
        Assert.Equal(new ChatGptSignInStatus(ChatGptSource.CodeNinja, AuthPath, "ninja@example.com", FakeClock.Start.AddMinutes(1),
            false, own.Codex), own);
        before.AssertUnchanged(AuthPath);
        Assert.Equal(0, handler.Count);
    }

    // ---- FindProblem (Story 14.3) ------------------------------------------------------------------------------

    [Fact]
    public async Task FindProblem_WithoutAnySignIn_GivesTheMessageGetAccessAsyncThrows()
    {
        var problem = SignIn().FindProblem();

        Assert.Equal("not signed in to ChatGPT; run codeninja login chatgpt", problem!.Message);
        Assert.Equal((await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync())).Message, problem.Message);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(1)]
    [InlineData(-60)]
    [InlineData(-60 * 24 * 30)]
    public void FindProblem_OwnSignIn_PassesEvenWhenExpired_WithoutNetworkRefreshOrWrite(int minutesToExpiry)
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(minutesToExpiry));
        var before = FileSnapshot.Of(AuthPath);
        var handler = new UnreachableHandler();

        Assert.Null(SignIn(handler).FindProblem());

        Assert.Equal(0, handler.Count);
        before.AssertUnchanged(AuthPath);
        Assert.Equal(new[] { "auth.json" }, Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(AuthPath)!).Select(Path.GetFileName));
        Assert.Empty(_warnings);
    }

    [Fact]
    public void FindProblem_OwnSignIn_PassesWhateverTheCodexFolderHolds()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddDays(-1));
        WriteCodex(FakeClock.Start.AddDays(-1));

        Assert.Null(SignIn().FindProblem());
    }

    [Fact]
    public void FindProblem_UsableCodexSignIn_Passes_AndReadsItOnly()
    {
        WriteCodex(FakeClock.Start.AddMinutes(1));
        var handler = new UnreachableHandler();

        Assert.Null(SignIn(handler).FindProblem());

        Assert.Equal(0, handler.Count);
        Assert.False(File.Exists(AuthPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(AuthPath)));
    }

    [Fact]
    public async Task FindProblem_ExpiredCodexSignIn_NamesLoginAndTheCodexCli_LikeGetAccessAsync()
    {
        WriteCodex(FakeClock.Start.AddMinutes(-1));

        var problem = SignIn().FindProblem();

        Assert.StartsWith($"the Codex CLI sign-in in {CodexAuthPath} expired ", problem!.Message, StringComparison.Ordinal);
        Assert.EndsWith("; run codeninja login chatgpt or refresh the sign-in through the Codex CLI", problem.Message, StringComparison.Ordinal);
        Assert.Equal((await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync())).Message, problem.Message);
        ChatGptOAuthTests.AssertNoSecret(problem, _seeded.All);
    }

    [Fact]
    public async Task FindProblem_KeyringAndUnusableCodex_GiveTheMessagesGetAccessAsyncThrows()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");
        var keyring = SignIn().FindProblem();
        Assert.Equal("not signed in to ChatGPT: Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read; " +
                     "run codeninja login chatgpt", keyring!.Message);
        Assert.Equal((await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync())).Message, keyring.Message);

        File.Delete(Path.Combine(CodexHome, "config.toml"));
        WriteCodex(FakeClock.Start.AddHours(2), authMode: "apikey");
        var unusable = SignIn().FindProblem();
        Assert.Equal($"not signed in to ChatGPT: the Codex CLI sign-in in {CodexAuthPath} is unusable (it is not a ChatGPT sign-in); " +
                     "run codeninja login chatgpt", unusable!.Message);
        Assert.Equal((await Assert.ThrowsAsync<ChatGptSignInException>(() => SignIn().GetAccessAsync())).Message, unusable.Message);
        ChatGptOAuthTests.AssertNoSecret(unusable, _seeded.All);
    }

    [Fact]
    public void FindProblem_CorruptOwnFile_IsNoSignIn_WarnsOncePerSignIn_AndLeavesTheFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        File.WriteAllText(AuthPath, "{ not json");
        var signIn = SignIn();

        var first = signIn.FindProblem();
        var second = signIn.FindProblem();

        Assert.Equal("not signed in to ChatGPT; run codeninja login chatgpt", first!.Message);
        Assert.Equal(first.Message, second!.Message);
        Assert.Contains(AuthPath, Assert.Single(_warnings), StringComparison.Ordinal);
        Assert.Equal("{ not json", File.ReadAllText(AuthPath));
    }

    [Fact]
    public async Task FindProblem_FromManyThreads_WarnsOnce()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        File.WriteAllText(AuthPath, "{ not json");
        var signIn = SignIn();

        var problems = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(signIn.FindProblem)));

        Assert.All(problems, Assert.NotNull);
        Assert.Single(_warnings);
    }

    [Fact]
    public async Task FindProblem_KeepsNoState_SoALaterSignInIsSeen_AndGetAccessAsyncStillWorks()
    {
        var signIn = SignIn();
        Assert.NotNull(signIn.FindProblem());

        var own = _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));

        Assert.Null(signIn.FindProblem());
        Assert.Equal(own.AccessToken, (await signIn.GetAccessAsync()).AccessToken);
    }
}
