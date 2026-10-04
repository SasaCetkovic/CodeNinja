using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>
/// The read-only classification of a Codex CLI sign-in (Story 14.1): usable, missing, keyring or unusable with a reason
/// that never quotes the file. Every test that writes a Codex file proves its bytes, last-write time and mode unchanged.
/// </summary>
public sealed class CodexAuthReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-codex-reader-").FullName;
    private readonly SeededSecrets _seeded = new();

    private string CodexHome => Path.Combine(_root, "codex home");
    private string AuthPath => Path.Combine(CodexHome, "auth.json");

    public void Dispose()
    {
        if (Directory.Exists(CodexHome) && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(CodexHome, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Directory.Delete(_root, recursive: true);
    }

    private CodexAuthStatus ReadUnchanged()
    {
        var before = File.Exists(AuthPath) ? FileSnapshot.Of(AuthPath) : null;
        var status = CodexAuthReader.Read(CodexHome);
        before?.AssertUnchanged(AuthPath);
        Assert.False(Directory.Exists(CodexHome) && Directory.EnumerateFiles(CodexHome, "*.tmp").Any());
        foreach (string secret in _seeded.All)
        {
            Assert.DoesNotContain(secret, status.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, status.Reason ?? string.Empty, StringComparison.Ordinal);
        }

        return status;
    }

    [Fact]
    public void NoFile_IsMissing()
    {
        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Missing, status.State);
        Assert.Null(status.Reason);
        Assert.Equal(AuthPath, status.AuthPath);
        Assert.False(Directory.Exists(CodexHome));
    }

    [Theory]
    [InlineData("chatgpt", false)]
    [InlineData(null, false)]
    public void ChatGptSignIn_IsUsable(string? authMode, bool apiKey)
    {
        string access = _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2), authMode, apiKey: apiKey);

        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Usable, status.State);
        Assert.Equal(access, status.AccessToken);
        Assert.Equal("acct-codex", status.AccountId);
        Assert.Equal(FakeClock.Start.AddHours(2), status.ExpiresAt);
        Assert.Equal("codex@example.com", status.Email);
        Assert.Equal("team", status.Plan);
    }

    [Fact]
    public void ChatGptMode_WithAStoredApiKey_IsStillUsable()
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2), "chatgpt", apiKey: true);

        Assert.Equal(CodexAuthState.Usable, ReadUnchanged().State);
    }

    [Fact]
    public void AccountId_FallsBackToTheIdTokenClaim()
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2), accountId: null);

        Assert.Equal("acct-codex-claim", ReadUnchanged().AccountId);
    }

    [Fact]
    public void ExpiredToken_IsStillUsable_WithItsExpiry()
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddDays(-1));

        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Usable, status.State);
        Assert.Equal(FakeClock.Start.AddDays(-1), status.ExpiresAt);
    }

    [Theory]
    [InlineData("apikey", false, "it is not a ChatGPT sign-in")]
    [InlineData(null, true, "it is not a ChatGPT sign-in")]
    public void ApiKeySignIn_IsUnusable(string? authMode, bool apiKey, string reason)
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2), authMode, apiKey: apiKey);

        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Unusable, status.State);
        Assert.Equal(reason, status.Reason);
        Assert.Null(status.AccessToken);
    }

    [Theory]
    [InlineData("{ \"tokens\": { \"access_token\": \"raw-contents-sentinel\"", "it is not valid JSON")]
    [InlineData("[\"raw-contents-sentinel\"]", "it is not a JSON object")]
    [InlineData("{\"auth_mode\":\"chatgpt\"}", "it has no ChatGPT tokens")]
    [InlineData("{\"auth_mode\":\"chatgpt\",\"tokens\":{\"access_token\":\"raw-contents-sentinel\"}}",
        "it has no ChatGPT access or refresh token")]
    [InlineData("{\"auth_mode\":\"chatgpt\",\"tokens\":{\"access_token\":\"raw-contents-sentinel\",\"refresh_token\":\"r\"}}",
        "its access token has no readable expiry")]
    public void BrokenFile_IsUnusable_WithAReasonThatQuotesNothing(string content, string reason)
    {
        SeededSecrets.WriteCodexFile(CodexHome, content);

        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Unusable, status.State);
        Assert.Equal(reason, status.Reason);
        Assert.DoesNotContain("raw-contents-sentinel", status.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AccessTokenWithoutExp_IsUnusable()
    {
        SeededSecrets.WriteCodexFile(CodexHome,
            $$$"""{"auth_mode":"chatgpt","tokens":{"access_token":"{{{TestJwt.Access(null)}}}","refresh_token":"r"}}""");

        Assert.Equal("its access token has no readable expiry", ReadUnchanged().Reason);
    }

    [Fact]
    public void UnreadableFile_IsUnusable()
    {
        if (OperatingSystem.IsWindows()) return;
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        File.SetUnixFileMode(AuthPath, UnixFileMode.None);
        try
        {
            if (CanStillRead(AuthPath)) return; // Running as root: permissions do not apply.
            var status = CodexAuthReader.Read(CodexHome);

            Assert.Equal(CodexAuthState.Unusable, status.State);
            Assert.StartsWith("it cannot be read (", status.Reason, StringComparison.Ordinal);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(AuthPath));
        }
        finally
        {
            File.SetUnixFileMode(AuthPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Theory]
    [InlineData("cli_auth_credentials_store = \"keyring\"\n", true)]
    [InlineData("model = \"gpt-5\"\ncli_auth_credentials_store='keyring' # comment\n[profiles.x]\nmodel = \"y\"\n", true)]
    [InlineData("cli_auth_credentials_store = keyring\n", true)]
    [InlineData("[section]\ncli_auth_credentials_store = \"keyring\"\n", false)]
    [InlineData("cli_auth_credentials_store = \"file\"\n", false)]
    [InlineData("# cli_auth_credentials_store = \"keyring\"\n", false)]
    public void KeyringStore_IsKeyring_EvenWithAFile(string config, bool keyring)
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), config);
        var configBefore = FileSnapshot.Of(Path.Combine(CodexHome, "config.toml"));

        var status = ReadUnchanged();

        Assert.Equal(keyring ? CodexAuthState.Keyring : CodexAuthState.Usable, status.State);
        if (keyring) Assert.Null(status.AccessToken);
        configBefore.AssertUnchanged(Path.Combine(CodexHome, "config.toml"));
    }

    [Fact]
    public void AutoStore_IsKeyringOnlyWithoutAFile()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"auto\"\n");

        Assert.Equal(CodexAuthState.Keyring, ReadUnchanged().State);

        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        Assert.Equal(CodexAuthState.Usable, ReadUnchanged().State);
    }

    private static bool CanStillRead(string path)
    {
        try
        {
            File.ReadAllBytes(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
