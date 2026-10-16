using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>A PKCE pair: the secret verifier and its S256 challenge. <see cref="ToString" /> shows neither.</summary>
public sealed record PkceCodes(string Verifier, string Challenge)
{
    public override string ToString()
    {
        return "PkceCodes { }";
    }
}

/// <summary>
///     The tokens an <c>/oauth/token</c> response returned; a refresh may leave any of them out. <see cref="ToString" />
///     shows which are present, never their text.
/// </summary>
public sealed record ChatGptTokenResponse(string? IdToken, string? AccessToken, string? RefreshToken)
{
    public override string ToString()
    {
        return $"ChatGptTokenResponse {{ IdToken = {Present(IdToken)}, AccessToken = {Present(AccessToken)}, RefreshToken = {Present(RefreshToken)} }}";
    }

    private static string Present(string? token)
    {
        return token is null ? "null" : "[present]";
    }
}

/// <summary>
///     A device code: the id to poll with, the code the user enters and the poll interval (at least one second).
///     <see cref="ToString" /> hides the device auth id, which anyone could poll with.
/// </summary>
public sealed record ChatGptDeviceCode(string DeviceAuthId, string UserCode, TimeSpan Interval)
{
    public override string ToString()
    {
        return $"ChatGptDeviceCode {{ UserCode = {UserCode}, Interval = {Interval} }}";
    }
}

/// <summary>An approved device code: the authorization code and the verifier to exchange it with. Never shown.</summary>
public sealed record ChatGptDeviceAuthorization(string AuthorizationCode, string CodeVerifier)
{
    public override string ToString()
    {
        return "ChatGptDeviceAuthorization { }";
    }
}

/// <summary>
///     A failed OAuth request. The message names the request, the HTTP status and the server's <c>error</c> and
///     <c>error_description</c> fields (each labelled with <see cref="DisplayText.Safe" />), never a raw body or a token.
///     <see cref="IsPermanent" /> marks a refresh failure that a retry cannot fix.
/// </summary>
public class ChatGptOAuthException : Exception
{
    public ChatGptOAuthException(
        string message,
        int? statusCode = null,
        string? errorCode = null,
        bool isPermanent = false,
        Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        IsPermanent = isPermanent;
    }

    /// <summary>The HTTP status, or null when no response arrived.</summary>
    public int? StatusCode { get; }

    /// <summary>The error code read from <c>error</c>, <c>error.code</c> or a top-level <c>code</c>, or null.</summary>
    public string? ErrorCode { get; }

    public bool IsPermanent { get; }
}

/// <summary>The device code was not approved before the deadline.</summary>
public sealed class ChatGptDeviceCodeTimeoutException(TimeSpan timeout)
    : ChatGptOAuthException($"the device code was not approved within {ChatGptOAuth.FormatDuration(timeout)}")
{
    public TimeSpan Timeout { get; } = timeout;
}

/// <summary>
///     The single owner of the ChatGPT (Codex) OAuth wire format, verified against the openai/codex <c>main</c> source on
///     2026-10-04 (commit <c>afb436df8b70</c>): the authorize URL, the PKCE and state values, the authorization-code
///     exchange, the device-code request and poll, and the refresh. Every request goes through the injected
///     <see cref="HttpClient" /> to <see cref="Issuer" />. There is no API-key token exchange.
/// </summary>
public sealed class ChatGptOAuth
{
    public const string DefaultIssuer = "https://auth.openai.com";
    private const string _ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    /// <summary>
    ///     The four base scopes. Codex also asks for its own connector scopes, which CodeNinja does not need; if the issuer
    ///     ever rejects this narrower set, switch to Codex's exact string.
    /// </summary>
    private const string _Scope = "openid profile email offline_access";

    public const string Originator = "codex_cli_rs";

    /// <summary>Server-provided error fields are cut to this many characters in messages.</summary>
    private const int _MaxErrorFieldLength = 200;

    /// <summary>The only ports on Codex's redirect allow-list, tried in this order, on 127.0.0.1 only.</summary>
    public static readonly IReadOnlyList<int> CallbackPorts = [1455, 1457];

    /// <summary>How long the device flow polls before it gives up.</summary>
    public static readonly TimeSpan DeviceCodeTimeout = TimeSpan.FromMinutes(15);

    /// <summary>The poll interval when the device-code response names none (RFC 8628's default).</summary>
    private static readonly TimeSpan _defaultPollInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan _minimumPollInterval = TimeSpan.FromSeconds(1);

    private static readonly string[] _permanentRefreshCodes =
        ["refresh_token_expired", "refresh_token_reused", "refresh_token_invalidated"];

    private readonly HttpClient _http;
    private readonly string _issuer;

    public ChatGptOAuth(HttpClient http, Uri? issuer = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        Issuer = issuer ?? new Uri(DefaultIssuer);
        _issuer = Issuer.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    public Uri Issuer { get; }

    /// <summary>The page where the user enters a device code: <c>{issuer}/codex/device</c>.</summary>
    public string DeviceVerificationUrl => _issuer + "/codex/device";

    /// <summary>The redirect URI the device flow's code exchange names: <c>{issuer}/deviceauth/callback</c>.</summary>
    public string DeviceRedirectUri => _issuer + "/deviceauth/callback";

    /// <summary>The browser flow's redirect URI for a callback listener on <paramref name="port" />.</summary>
    public static string CallbackRedirectUri(int port)
    {
        return string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/auth/callback");
    }

    /// <summary>A verifier of 64 random bytes, base64url without padding, and its S256 challenge.</summary>
    public static PkceCodes CreatePkce()
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(64));

        return new PkceCodes(verifier, ComputeChallenge(verifier));
    }

    /// <summary>The base64url-no-pad SHA-256 of the verifier's ASCII bytes.</summary>
    private static string ComputeChallenge(string verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);

        return Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }

    /// <summary>32 random bytes, base64url without padding.</summary>
    public static string CreateState()
    {
        return Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>The <c>{issuer}/oauth/authorize</c> URL that starts the browser sign-in.</summary>
    public string BuildAuthorizeUrl(string redirectUri, string codeChallenge, string state)
    {
        var query = new (string Name, string Value)[]
        {
            ("response_type", "code"),
            ("client_id", _ClientId),
            ("redirect_uri", redirectUri),
            ("scope", _Scope),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("id_token_add_organizations", "true"),
            ("codex_cli_simplified_flow", "true"),
            ("state", state),
            ("originator", Originator)
        };

        return _issuer + "/oauth/authorize?" +
               string.Join("&", query.Select(p => p.Name + "=" + Uri.EscapeDataString(p.Value)));
    }

    /// <summary>
    ///     Exchanges an authorization code (form-urlencoded <c>POST {issuer}/oauth/token</c>). The response must carry
    ///     <c>id_token</c>, <c>access_token</c> and <c>refresh_token</c>.
    /// </summary>
    public async Task<ChatGptTokenResponse> ExchangeCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(codeVerifier);

        var content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("client_id", _ClientId),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("redirect_uri", redirectUri),
            new KeyValuePair<string, string>("code_verifier", codeVerifier)
        ]);

        using var document = await PostAsync("the token exchange", "/oauth/token", content, refresh: false, cancellationToken);

        var tokens = ReadTokens(document.Root);
        if (tokens.IdToken is null || tokens.AccessToken is null || tokens.RefreshToken is null)
        {
            var missing = new (string Name, string? Value)[]
                {
                    ("id_token", tokens.IdToken),
                    ("access_token", tokens.AccessToken),
                    ("refresh_token", tokens.RefreshToken)
                }
                .Where(token => token.Value is null)
                .Select(token => token.Name);

            throw new ChatGptOAuthException($"the token exchange response has no {string.Join(", ", missing)}");
        }

        return tokens;
    }

    /// <summary>
    ///     Requests a device code (<c>POST {issuer}/api/accounts/deviceauth/usercode</c>, JSON <c>{client_id}</c>). The
    ///     response names <c>device_auth_id</c>, <c>user_code</c> (or <c>usercode</c>) and <c>interval</c>, a number or a
    ///     numeric string; the interval is at least one second.
    /// </summary>
    public async Task<ChatGptDeviceCode> RequestDeviceCodeAsync(CancellationToken cancellationToken)
    {
        var content = JsonContent(writer => writer.WriteString("client_id", _ClientId));
        using var document = await PostAsync(
            "the device code request",
            "/api/accounts/deviceauth/usercode",
            content,
            refresh: false,
            cancellationToken);

        var root = document.Root;
        var deviceAuthId = ChatGptJwt.NonBlankString(root, "device_auth_id");
        var userCode = ChatGptJwt.NonBlankString(root, "user_code") ?? ChatGptJwt.NonBlankString(root, "usercode");

        if (deviceAuthId is null || userCode is null)
        {
            throw new ChatGptOAuthException("the device code response has no device_auth_id or user_code");
        }

        return new ChatGptDeviceCode(deviceAuthId, userCode, ReadInterval(root));
    }

    /// <summary>
    ///     Polls once (<c>POST {issuer}/api/accounts/deviceauth/token</c>, JSON <c>{device_auth_id, user_code}</c>): 403
    ///     and 404 mean the code is still pending (null), 2xx returns the authorization code and verifier, and any other
    ///     status is a failure.
    /// </summary>
    private async Task<ChatGptDeviceAuthorization?> PollDeviceCodeAsync(ChatGptDeviceCode deviceCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deviceCode);
        var content = JsonContent(writer =>
        {
            writer.WriteString("device_auth_id", deviceCode.DeviceAuthId);
            writer.WriteString("user_code", deviceCode.UserCode);
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, _issuer + "/api/accounts/deviceauth/token") { Content = content };
        using var response = await SendAsync("the device code poll", request, cancellationToken);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return null;
        }

        using var document = await ReadAsync("the device code poll", response, refresh: false, cancellationToken);

        var authorizationCode = ChatGptJwt.NonBlankString(document.Root, "authorization_code");
        var codeVerifier = ChatGptJwt.NonBlankString(document.Root, "code_verifier");

        if (authorizationCode is null || codeVerifier is null)
        {
            throw new ChatGptOAuthException("the device code poll response has no authorization_code or code_verifier");
        }

        return new ChatGptDeviceAuthorization(authorizationCode, codeVerifier);
    }

    /// <summary>
    ///     Polls until the device code is approved, waiting the code's interval between polls through
    ///     <paramref name="delay" />, and throws <see cref="ChatGptDeviceCodeTimeoutException" /> once
    ///     <paramref name="timeout" /> has passed on <paramref name="time" />.
    /// </summary>
    public async Task<ChatGptDeviceAuthorization> WaitForDeviceAuthorizationAsync(
        ChatGptDeviceCode deviceCode,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deviceCode);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(delay);

        var deadline = time.GetUtcNow() + timeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await PollDeviceCodeAsync(deviceCode, cancellationToken) is { } authorization)
            {
                return authorization;
            }

            var remaining = deadline - time.GetUtcNow();

            if (remaining <= TimeSpan.Zero)
            {
                throw new ChatGptDeviceCodeTimeoutException(timeout);
            }

            await delay(deviceCode.Interval < remaining ? deviceCode.Interval : remaining, cancellationToken);
        }
    }

    /// <summary>
    ///     Refreshes the tokens (<c>POST {issuer}/oauth/token</c>, JSON <c>{client_id, grant_type, refresh_token}</c>).
    ///     A 401, a 400 with <c>invalid_grant</c>, or a <c>refresh_token_expired</c>, <c>refresh_token_reused</c> or
    ///     <c>refresh_token_invalidated</c> code is permanent; anything else, including no response, is transient.
    /// </summary>
    public async Task<ChatGptTokenResponse> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        var content = JsonContent(writer =>
        {
            writer.WriteString("client_id", _ClientId);
            writer.WriteString("grant_type", "refresh_token");
            writer.WriteString("refresh_token", refreshToken);
        });

        using var document = await PostAsync("the token refresh", "/oauth/token", content, refresh: true, cancellationToken);

        var tokens = ReadTokens(document.Root);

        if (tokens.AccessToken is null)
        {
            throw new ChatGptOAuthException("the token refresh response has no access_token");
        }

        return tokens;
    }

    /// <summary>Whole minutes when the span is a whole number of minutes, otherwise seconds.</summary>
    internal static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes >= 1 && span.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            var minutes = (long)span.TotalMinutes;

            return minutes == 1 ? "1 minute" : string.Create(CultureInfo.InvariantCulture, $"{minutes} minutes");
        }

        var seconds = (long)Math.Ceiling(span.TotalSeconds);

        return seconds == 1 ? "1 second" : string.Create(CultureInfo.InvariantCulture, $"{seconds} seconds");
    }

    private static TimeSpan ReadInterval(JsonElement root)
    {
        if (!root.TryGetProperty("interval", out var interval))
        {
            return _defaultPollInterval;
        }

        double? seconds = interval.ValueKind switch
        {
            JsonValueKind.Number when interval.TryGetDouble(out var n) => n,
            JsonValueKind.String when double.TryParse(interval.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) => s,
            _ => null
        };

        if (seconds is not { } value || double.IsNaN(value) || double.IsInfinity(value))
        {
            return _defaultPollInterval;
        }

        // Clamp before converting: TimeSpan.FromSeconds overflows for values such as -1e300.
        if (value < _minimumPollInterval.TotalSeconds)
        {
            return _minimumPollInterval;
        }

        return TimeSpan.FromSeconds(Math.Min(value, 3600));
    }

    private static ChatGptTokenResponse ReadTokens(JsonElement root)
    {
        return new ChatGptTokenResponse(
            ChatGptJwt.NonBlankString(root, "id_token"),
            ChatGptJwt.NonBlankString(root, "access_token"),
            ChatGptJwt.NonBlankString(root, "refresh_token"));
    }

    private static StringContent JsonContent(Action<Utf8JsonWriter> write)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return new StringContent(Encoding.UTF8.GetString(buffer.ToArray()), Encoding.UTF8, "application/json");
    }

    private async Task<ResponseDocument> PostAsync(
        string what,
        string path,
        HttpContent content,
        bool refresh,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _issuer + path) { Content = content };
        using var response = await SendAsync(what, request, cancellationToken);

        return await ReadAsync(what, response, refresh, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(string what, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Accept.ParseAdd("application/json");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout surfaces as a cancellation the caller did not ask for.
            throw new ChatGptOAuthException($"{what} to {DisplayText.Safe(_issuer)} timed out", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ChatGptOAuthException($"{what} could not reach {DisplayText.Safe(_issuer)}: {DisplayText.Safe(ex.Message)}", inner: ex);
        }
    }

    private static async Task<ResponseDocument> ReadAsync(string what, HttpResponseMessage response, bool refresh, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ChatGptOAuthException(
                $"{what} response could not be read: {DisplayText.Safe(ex.Message)}",
                (int)response.StatusCode,
                inner: ex);
        }

        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
        }

        var status = (int)response.StatusCode;
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            document?.Dispose();

            throw response.IsSuccessStatusCode
                ? new ChatGptOAuthException($"{what} response is not a JSON object", status)
                : Failure(what, status, null, refresh);
        }

        if (!response.IsSuccessStatusCode)
        {
            using (document)
            {
                throw Failure(what, status, root, refresh);
            }
        }

        return new ResponseDocument(document, root);
    }

    private static ChatGptOAuthException Failure(string what, int status, JsonElement? root, bool refresh)
    {
        List<string> codes = [];
        string? description = null;
        if (root is { } body)
        {
            codes = ErrorCodes(body);
            description = ChatGptJwt.NonBlankString(body, "error_description");
        }

        var code = codes.FirstOrDefault();
        var permanent = refresh && IsPermanentRefreshFailure(status, codes);
        var detail = Detail(code, description);
        var message = string.Create(CultureInfo.InvariantCulture, $"{what} failed with HTTP {status}") +
                      (detail.Length > 0 ? $" ({detail})" : string.Empty);

        return new ChatGptOAuthException(message, status, code, permanent);
    }

    /// <summary>The error codes a response body names, the one in <c>error</c> first, without repeats.</summary>
    private static List<string> ErrorCodes(JsonElement root)
    {
        // The error code may sit in "error" (a string), in "error.code" or in a top-level "code".
        var codes = new List<string>();
        if (root.TryGetProperty("error", out var errorElement))
        {
            var error = errorElement.ValueKind switch
            {
                JsonValueKind.String => errorElement.GetString(),
                JsonValueKind.Object => ChatGptJwt.NonBlankString(errorElement, "code"),
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(error))
            {
                codes.Add(error);
            }
        }

        if (ChatGptJwt.NonBlankString(root, "code") is { } topLevel && !codes.Contains(topLevel, StringComparer.Ordinal))
        {
            codes.Add(topLevel);
        }

        return codes;
    }

    /// <summary>A refresh failure a retry cannot fix: a 401, a 400 with <c>invalid_grant</c>, or a permanent refresh code.</summary>
    private static bool IsPermanentRefreshFailure(int status, List<string> codes)
    {
        return status == 401
               || (status == 400 && codes.Contains("invalid_grant", StringComparer.Ordinal))
               || codes.Any(c => _permanentRefreshCodes.Contains(c, StringComparer.Ordinal));
    }

    /// <summary><c>&lt;code&gt;: &lt;description&gt;</c>, each clipped, with whichever of the two is present; empty for neither.</summary>
    private static string Detail(string? code, string? description)
    {
        var detail = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(code))
        {
            detail.Append(Clip(code));
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            if (detail.Length > 0)
            {
                detail.Append(": ");
            }

            detail.Append(Clip(description));
        }

        return detail.ToString();
    }

    private static string Clip(string value)
    {
        var safe = DisplayText.Safe(value.Trim());

        return safe.Length <= _MaxErrorFieldLength ? safe : safe[.._MaxErrorFieldLength] + "...";
    }

    private sealed class ResponseDocument(JsonDocument document, JsonElement root) : IDisposable
    {
        public JsonElement Root { get; } = root;

        public void Dispose()
        {
            document.Dispose();
        }
    }
}
