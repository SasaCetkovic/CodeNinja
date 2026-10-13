using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>
/// The read-only classification of a Codex CLI sign-in (Story 14.1): a ChatGPT sign-in is usable, an API-key one is not,
/// with a reason that never quotes the file. Every read proves the file's bytes, last-write time and mode unchanged.
/// </summary>
public sealed class CodexAuthReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-codex-reader-").FullName;
    private readonly SeededSecrets _seeded = new();

    private string CodexHome => Path.Combine(_root, "codex home");
    private string AuthPath => Path.Combine(CodexHome, "auth.json");

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private CodexAuthStatus ReadUnchanged()
    {
        var before = FileSnapshot.Of(AuthPath);
        var status = CodexAuthReader.Read(CodexHome);
        before.AssertUnchanged(AuthPath);
        Assert.Empty(Directory.EnumerateFiles(CodexHome, "*.tmp"));
        foreach (string secret in _seeded.All)
        {
            Assert.DoesNotContain(secret, status.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, status.Reason ?? string.Empty, StringComparison.Ordinal);
        }

        return status;
    }

    [Theory]
    [InlineData("chatgpt", false)]
    [InlineData(null, false)]
    // The ChatGPT mode wins over an API key stored beside it.
    [InlineData("chatgpt", true)]
    public void ChatGptSignIn_IsUsable(string? authMode, bool apiKey)
    {
        string access = _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2), authMode, apiKey: apiKey);

        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Usable, status.State);
        Assert.Equal(AuthPath, status.AuthPath);
        Assert.Equal(access, status.AccessToken);
        Assert.Equal("acct-codex", status.AccountId);
        Assert.Equal(FakeClock.Start.AddHours(2), status.ExpiresAt);
        Assert.Equal("codex@example.com", status.Email);
        Assert.Equal("team", status.Plan);
    }

    [Theory]
    [InlineData("apikey", false)]
    [InlineData(null, true)]
    public void ApiKeySignIn_IsUnusable(string? authMode, bool apiKey)
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2), authMode, apiKey: apiKey);

        var status = ReadUnchanged();

        Assert.Equal(CodexAuthState.Unusable, status.State);
        Assert.False(string.IsNullOrWhiteSpace(status.Reason));
        Assert.Null(status.AccessToken);
    }
}
