using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>How a Codex CLI sign-in looks to CodeNinja.</summary>
public enum CodexAuthState
{
    /// <summary>There is no <c>auth.json</c>: no Codex sign-in, and nothing is printed.</summary>
    Missing,

    /// <summary>A ChatGPT sign-in CodeNinja can reuse (its token may still have expired).</summary>
    Usable,

    /// <summary>Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read.</summary>
    Keyring,

    /// <summary>The file exists but is not a sign-in CodeNinja can use; <see cref="CodexAuthStatus.Reason" /> says why.</summary>
    Unusable
}

/// <summary>
///     One read of the Codex CLI's sign-in. For <see cref="CodexAuthState.Usable" />, <see cref="AccessToken" /> and
///     <see cref="ExpiresAt" /> are set. <see cref="Reason" /> never quotes file contents, and <see cref="ToString" /> never
///     contains the token.
/// </summary>
public sealed record CodexAuthStatus(
    CodexAuthState State,
    string AuthPath,
    string? Reason = null,
    string? AccessToken = null,
    string? AccountId = null,
    DateTimeOffset? ExpiresAt = null,
    string? Email = null,
    string? Plan = null)
{
    public override string ToString()
    {
        return $"CodexAuthStatus {{ State = {State}, AuthPath = {AuthPath}, Reason = {Reason}, AccountId = {AccountId}, " +
               $"ExpiresAt = {ChatGptCredentials.Format(ExpiresAt)} }}";
    }
}

/// <summary>
///     Reads the Codex CLI's <c>$CODEX_HOME/auth.json</c> (and the store setting in its <c>config.toml</c>) read-only:
///     nothing here ever writes, renames, changes the mode of or deletes a Codex file, and the OS keyring is never read.
/// </summary>
public static partial class CodexAuthReader
{
    /// <summary>Classifies the sign-in in <paramref name="codexHome" />.</summary>
    public static CodexAuthStatus Read(string codexHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codexHome);
        var authPath = Path.Combine(codexHome, "auth.json");
        var store = ReadStoreMode(Path.Combine(codexHome, "config.toml"));
        var authExists = File.Exists(authPath);

        if (string.Equals(store, "keyring", StringComparison.Ordinal)
            || (string.Equals(store, "auto", StringComparison.Ordinal) && !authExists))
        {
            return new CodexAuthStatus(CodexAuthState.Keyring, authPath);
        }

        if (!authExists)
        {
            return new CodexAuthStatus(CodexAuthState.Missing, authPath);
        }

        byte[] bytes;
        try
        {
            using var stream = new FileStream(authPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            bytes = copy.ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new CodexAuthStatus(CodexAuthState.Missing, authPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or SecurityException)
        {
            return Unusable(authPath, $"it cannot be read ({ex.Message})");
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);

            return Classify(authPath, document.RootElement);
        }
        catch (JsonException)
        {
            return Unusable(authPath, "it is not valid JSON");
        }
    }

    private static CodexAuthStatus Classify(string authPath, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Unusable(authPath, "it is not a JSON object");
        }

        if (!IsChatGptMode(root))
        {
            return Unusable(authPath, "it is not a ChatGPT sign-in");
        }

        if (!root.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object)
        {
            return Unusable(authPath, "it has no ChatGPT tokens");
        }

        var accessToken = ChatGptJwt.NonBlankString(tokens, "access_token");
        var refreshToken = ChatGptJwt.NonBlankString(tokens, "refresh_token");

        if (accessToken is null || refreshToken is null)
        {
            return Unusable(authPath, "it has no ChatGPT access or refresh token");
        }

        if (ChatGptJwt.ReadExpiry(accessToken) is not { } expiresAt)
        {
            return Unusable(authPath, "its access token has no readable expiry");
        }

        var identity = ChatGptJwt.ReadIdentity(ChatGptJwt.NonBlankString(tokens, "id_token"));
        var accountId = ChatGptJwt.NonBlankString(tokens, "account_id") ?? identity.AccountId;

        return new CodexAuthStatus(
            CodexAuthState.Usable,
            authPath,
            null,
            accessToken,
            accountId,
            expiresAt,
            identity.Email,
            identity.Plan);
    }

    /// <summary>Whether the file is a ChatGPT sign-in: its <c>auth_mode</c> says so, or, without one, it holds no API key.</summary>
    private static bool IsChatGptMode(JsonElement root)
    {
        if (root.TryGetProperty("auth_mode", out var mode) && mode.ValueKind != JsonValueKind.Null)
        {
            return mode.ValueKind == JsonValueKind.String && string.Equals(mode.GetString(), "chatgpt", StringComparison.Ordinal);
        }

        // Without auth_mode, a file that holds an API key is an API-key sign-in.
        return !root.TryGetProperty("OPENAI_API_KEY", out var apiKey) || apiKey.ValueKind == JsonValueKind.Null;
    }

    /// <summary>
    ///     The top-level <c>cli_auth_credentials_store</c> value of <c>config.toml</c>, or null when the file, the line or a
    ///     readable value is missing (Codex then uses its file store).
    /// </summary>
    private static string? ReadStoreMode(string configPath)
    {
        string[] lines;
        try
        {
            if (!File.Exists(configPath))
            {
                return null;
            }

            using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            return null;
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r').Trim();

            if (line.StartsWith('['))
            {
                break;
            }

            var match = StoreLine().Match(line);

            if (match.Success)
            {
                return match.Groups["v"].Value.Trim().ToLowerInvariant();
            }
        }

        return null;
    }

    private static CodexAuthStatus Unusable(string authPath, string reason)
    {
        return new CodexAuthStatus(CodexAuthState.Unusable, authPath, reason);
    }

    // A top-level `cli_auth_credentials_store = "<mode>"` line (before any [table] header); quotes are optional.
    [GeneratedRegex("""^\s*cli_auth_credentials_store\s*=\s*(?:"(?<v>[^"]*)"|'(?<v>[^']*)'|(?<v>[A-Za-z0-9_-]+))\s*(?:#.*)?$""",
        RegexOptions.CultureInvariant)]
    private static partial Regex StoreLine();
}
