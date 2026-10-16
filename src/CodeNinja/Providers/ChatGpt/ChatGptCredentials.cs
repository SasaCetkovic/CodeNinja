using System.Globalization;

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
        return new ChatGptCredentials(
            idToken,
            accessToken,
            refreshToken,
            ChatGptJwt.ReadIdentity(idToken).AccountId,
            ChatGptJwt.ReadExpiry(accessToken),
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
