using System.Globalization;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>The stored <see cref="ExpiresAt" /> is authoritative, even when null. Do not reparse the token on load.</summary>
public sealed record ChatGptCredentials(
    string IdToken,
    string AccessToken,
    string RefreshToken,
    string? AccountId,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastRefresh)
{
    /// <summary>These claims are unverified. Do not use them for authorization.</summary>
    public ChatGptIdentity Identity => ChatGptJwt.ReadIdentity(IdToken);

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

// The default record ToString would expose the bearer token in logs.
public sealed record ChatGptAccess(string AccessToken, string? AccountId, ChatGptSource Source)
{
    public override string ToString()
    {
        return $"ChatGptAccess {{ AccountId = {AccountId}, Source = {Source} }}";
    }
}

public sealed record ChatGptIdentity(string? AccountId, string? Email, string? Plan);
