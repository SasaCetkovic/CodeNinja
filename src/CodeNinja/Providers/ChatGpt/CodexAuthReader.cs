using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>Keep credentials out of diagnostics: never quote file contents in <see cref="Reason" /> or <see cref="ToString" />.</summary>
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

/// <summary>Codex owns these credentials. Never modify its files or access the OS keyring.</summary>
public static partial class CodexAuthReader
{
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

    private static bool IsChatGptMode(JsonElement root)
    {
        if (root.TryGetProperty("auth_mode", out var mode) && mode.ValueKind != JsonValueKind.Null)
        {
            return mode.ValueKind == JsonValueKind.String && string.Equals(mode.GetString(), "chatgpt", StringComparison.Ordinal);
        }

        // Without auth_mode, a file that holds an API key is an API-key sign-in.
        return !root.TryGetProperty("OPENAI_API_KEY", out var apiKey) || apiKey.ValueKind == JsonValueKind.Null;
    }

    // Codex defaults to its file store when the top-level setting is missing.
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

    [GeneratedRegex("""^\s*cli_auth_credentials_store\s*=\s*(?:"(?<v>[^"]*)"|'(?<v>[^']*)'|(?<v>[A-Za-z0-9_-]+))\s*(?:#.*)?$""",
        RegexOptions.CultureInvariant)]
    private static partial Regex StoreLine();
}
