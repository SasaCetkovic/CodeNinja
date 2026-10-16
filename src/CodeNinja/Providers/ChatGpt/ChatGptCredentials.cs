using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>Where a ChatGPT access token comes from.</summary>
public enum ChatGptSource
{
    /// <summary>CodeNinja's own sign-in, in <c>$XDG_STATE_HOME/codeninja/auth.json</c>, which CodeNinja refreshes.</summary>
    CodeNinja,

    /// <summary>A Codex CLI sign-in in <c>$CODEX_HOME/auth.json</c>, which CodeNinja only reads.</summary>
    Codex
}

/// <summary>
///     CodeNinja's own ChatGPT sign-in, as stored in its <c>auth.json</c>. <see cref="ExpiresAt" /> is the stored value,
///     which is authoritative; it was taken from the access token's <c>exp</c> when the tokens were saved, or is null.
///     <see cref="ToString" /> never contains token text.
/// </summary>
public sealed record ChatGptCredentials(
    string IdToken,
    string AccessToken,
    string RefreshToken,
    string? AccountId,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastRefresh)
{
    /// <summary>The email and plan claims of <see cref="IdToken" />, read without verifying its signature.</summary>
    public ChatGptIdentity Identity => ChatGptJwt.ReadIdentity(IdToken);

    /// <summary>
    ///     Builds credentials from a token response received at <paramref name="now" />: the expiry is the access token's
    ///     <c>exp</c> (or null) and the account id is the id token's <c>chatgpt_account_id</c> claim.
    /// </summary>
    public static ChatGptCredentials FromTokens(string idToken, string accessToken, string refreshToken, DateTimeOffset now)
    {
        return new ChatGptCredentials(idToken, accessToken, refreshToken, ChatGptJwt.ReadIdentity(idToken).AccountId, ChatGptJwt.ReadExpiry(accessToken),
            now);
    }

    public override string ToString()
    {
        return $"ChatGptCredentials {{ AccountId = {AccountId}, ExpiresAt = {Format(ExpiresAt)}, LastRefresh = {Format(LastRefresh)} }}";
    }

    internal static string Format(DateTimeOffset? value)
    {
        return value is { } time ? time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "null";
    }
}

/// <summary>
///     What a request signed with a ChatGPT sign-in needs: the bearer token, the <c>chatgpt-account-id</c> (when known) and
///     where the token came from. <see cref="ToString" /> never contains the token.
/// </summary>
public sealed record ChatGptAccess(string AccessToken, string? AccountId, ChatGptSource Source)
{
    public override string ToString()
    {
        return $"ChatGptAccess {{ AccountId = {AccountId}, Source = {Source} }}";
    }
}

/// <summary>The account id, email and plan an id token names; each is null when the token does not carry it.</summary>
public sealed record ChatGptIdentity(string? AccountId, string? Email, string? Plan);

/// <summary>
///     Reads JWT claims without verifying the signature: the token came straight from the issuer over TLS, or from a file
///     only the user can write, and the claims are used only to label output and to schedule refreshes.
/// </summary>
public static class ChatGptJwt
{
    private const string _AuthClaim = "https://api.openai.com/auth";
    private const string _ProfileClaim = "https://api.openai.com/profile";

    /// <summary>The access token's <c>exp</c> claim, or null when the token or the claim cannot be read.</summary>
    public static DateTimeOffset? ReadExpiry(string? jwt)
    {
        using var payload = ReadPayload(jwt);

        if (payload?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (!exp.TryGetDouble(out var seconds) || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(checked((long)Math.Floor(seconds)));
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The id token's <c>"https://api.openai.com/auth".chatgpt_account_id</c> and <c>chatgpt_plan_type</c>, and its
    ///     <c>email</c>, falling back to <c>"https://api.openai.com/profile".email</c>.
    /// </summary>
    public static ChatGptIdentity ReadIdentity(string? idToken)
    {
        using var payload = ReadPayload(idToken);

        if (payload?.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            return new ChatGptIdentity(null, null, null);
        }

        string? accountId = null;
        string? plan = null;
        if (root.TryGetProperty(_AuthClaim, out var auth) && auth.ValueKind == JsonValueKind.Object)
        {
            accountId = NonBlankString(auth, "chatgpt_account_id");
            plan = NonBlankString(auth, "chatgpt_plan_type");
        }

        var email = NonBlankString(root, "email");
        if (email is null && root.TryGetProperty(_ProfileClaim, out var profile) && profile.ValueKind == JsonValueKind.Object)
        {
            email = NonBlankString(profile, "email");
        }

        return new ChatGptIdentity(accountId, email, plan);
    }

    /// <summary>The decoded payload (the second base64url segment) as JSON, or null when it is not one.</summary>
    private static JsonDocument? ReadPayload(string? jwt)
    {
        if (string.IsNullOrEmpty(jwt))
        {
            return null;
        }

        var parts = jwt.Split('.');

        if (parts.Length < 2 || parts[1].Length == 0)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(parts[1].TrimEnd('='));
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? NonBlankString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                                                           && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;
    }
}