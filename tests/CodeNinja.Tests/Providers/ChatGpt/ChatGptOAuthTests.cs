using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>
/// The ChatGPT OAuth wire format (Story 14.1) against recorded exchanges: constants, PKCE and state, the authorize URL,
/// the code exchange, the device code and its poll, the refresh and its failure classes, and redacted errors.
/// </summary>
public sealed class ChatGptOAuthTests
{
    private static ChatGptOAuth OAuth(HttpMessageHandler handler) => new(new HttpClient(handler));

    [Fact]
    public void WireConstants_AreCodexs()
    {
        Assert.Equal("https://auth.openai.com", ChatGptOAuth.DefaultIssuer);
        Assert.Equal("app_EMoamEEZ73f0CkXaXp7hrann", ChatGptOAuth.ClientId);
        Assert.Equal("openid profile email offline_access", ChatGptOAuth.Scope);
        Assert.Equal("codex_cli_rs", ChatGptOAuth.Originator);
        Assert.Equal([1455, 1457], ChatGptOAuth.CallbackPorts);
        Assert.Equal(TimeSpan.FromMinutes(15), ChatGptOAuth.DeviceCodeTimeout);

        var oauth = OAuth(new UnreachableHandler());
        Assert.Equal("https://auth.openai.com/codex/device", oauth.DeviceVerificationUrl);
        Assert.Equal("https://auth.openai.com/deviceauth/callback", oauth.DeviceRedirectUri);
        Assert.Equal("http://127.0.0.1:1455/auth/callback", ChatGptOAuth.CallbackRedirectUri(1455));
    }

    [Fact]
    public void Pkce_Is64RandomBytes_WithAnS256Challenge_AndStateIs32RandomBytes()
    {
        var first = ChatGptOAuth.CreatePkce();
        var second = ChatGptOAuth.CreatePkce();

        Assert.Equal(86, first.Verifier.Length);
        Assert.DoesNotContain('=', first.Verifier);
        Assert.Equal(64, Base64Url.DecodeFromChars(first.Verifier).Length);
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(first.Verifier))), first.Challenge);
        Assert.Equal(first.Challenge, ChatGptOAuth.ComputeChallenge(first.Verifier));
        Assert.DoesNotContain('=', first.Challenge);
        Assert.NotEqual(first.Verifier, second.Verifier);

        string state = ChatGptOAuth.CreateState();
        Assert.Equal(32, Base64Url.DecodeFromChars(state).Length);
        Assert.DoesNotContain('=', state);
        Assert.NotEqual(state, ChatGptOAuth.CreateState());

        Assert.DoesNotContain(first.Verifier, first.ToString());
        Assert.DoesNotContain(first.Challenge, first.ToString());
    }

    [Fact]
    public void AuthorizeUrl_CarriesEveryConstant()
    {
        var oauth = OAuth(new UnreachableHandler());
        string url = oauth.BuildAuthorizeUrl("http://127.0.0.1:1457/auth/callback", "the-challenge", "the-state");

        var uri = new Uri(url);
        Assert.Equal("https://auth.openai.com/oauth/authorize", uri.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal(10, query.Count);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("app_EMoamEEZ73f0CkXaXp7hrann", query["client_id"]);
        Assert.Equal("http://127.0.0.1:1457/auth/callback", query["redirect_uri"]);
        Assert.Equal("openid profile email offline_access", query["scope"]);
        Assert.Equal("the-challenge", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("true", query["id_token_add_organizations"]);
        Assert.Equal("true", query["codex_cli_simplified_flow"]);
        Assert.Equal("the-state", query["state"]);
        Assert.Equal("codex_cli_rs", query["originator"]);
        Assert.Contains("scope=openid%20profile%20email%20offline_access", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExchangeCode_PostsTheRecordedForm_AndReturnsAllThreeTokens()
    {
        var handler = RecordedExchangeHandler.Load("browser-signin.json");
        var tokens = await OAuth(handler).ExchangeCodeAsync(handler.CallbackCode!, "http://127.0.0.1:1455/auth/callback",
            "verifier-value", CancellationToken.None);

        handler.AssertComplete();
        Assert.Equal(handler.Jwts["id"], tokens.IdToken);
        Assert.Equal(handler.Jwts["access"], tokens.AccessToken);
        Assert.Equal("fixture-browser-refresh-token", tokens.RefreshToken);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://127.0.0.1:1455/auth/callback", request.Fields["redirect_uri"]);
        Assert.Equal("verifier-value", request.Fields["code_verifier"]);
        Assert.DoesNotContain(handler.Jwts["access"], tokens.ToString());
        Assert.DoesNotContain("fixture-browser-refresh-token", tokens.ToString());
    }

    [Fact]
    public async Task ExchangeCode_WithoutARefreshToken_Fails_NamingTheMissingField()
    {
        var handler = RecordedExchangeHandler.Load("token-exchange-incomplete.json");
        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() => OAuth(handler).ExchangeCodeAsync(handler.CallbackCode!,
            "http://127.0.0.1:1455/auth/callback", "verifier-value", CancellationToken.None));

        Assert.Contains("refresh_token", ex.Message, StringComparison.Ordinal);
        AssertNoSecret(ex, handler.Secrets);
    }

    [Fact]
    public async Task ExchangeCode_HttpFailure_QuotesOnlyTheStatus_NeverTheRawBody()
    {
        var handler = RecordedExchangeHandler.Load("token-exchange-failure.json");
        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() => OAuth(handler).ExchangeCodeAsync(handler.CallbackCode!,
            "http://127.0.0.1:1455/auth/callback", "verifier-value", CancellationToken.None));

        Assert.Equal("the token exchange failed with HTTP 500", ex.Message);
        Assert.Equal(500, ex.StatusCode);
        Assert.DoesNotContain("upstream-raw-body-sentinel", ex.Message, StringComparison.Ordinal);
        AssertNoSecret(ex, handler.Secrets);
    }

    [Fact]
    public async Task Errors_QuoteTheErrorFields_Labelled_AndClipped()
    {
        string body = """{"error":"invalid_request","error_description":"bad\u001b[31m code\nhere","secret":"body-only-sentinel"}""";
        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() =>
            OAuth(new StaticHandler(400, body)).ExchangeCodeAsync("c", "r", "v", CancellationToken.None));

        Assert.Equal("the token exchange failed with HTTP 400 (invalid_request: bad_[31m code here)", ex.Message);
        Assert.Equal("invalid_request", ex.ErrorCode);
        Assert.DoesNotContain("body-only-sentinel", ex.Message, StringComparison.Ordinal);

        string longBody = $$"""{"error":"x","error_description":"{{new string('d', 500)}}"}""";
        var clipped = await Assert.ThrowsAsync<ChatGptOAuthException>(() =>
            OAuth(new StaticHandler(400, longBody)).ExchangeCodeAsync("c", "r", "v", CancellationToken.None));
        Assert.True(clipped.Message.Length < 300, clipped.Message);
    }

    [Fact]
    public async Task NetworkFailure_IsATransientOAuthError()
    {
        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() =>
            OAuth(new UnreachableHandler()).RefreshAsync("fixture-old-refresh-token", CancellationToken.None));

        Assert.False(ex.IsPermanent);
        Assert.Null(ex.StatusCode);
        Assert.Contains("could not reach https://auth.openai.com", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-old-refresh-token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeviceFlow_ReadsTheUserCodeAlias_PollsThrough403And404_ThenExchangesWithTheDeviceRedirect()
    {
        var handler = RecordedExchangeHandler.Load("device-signin.json");
        var oauth = OAuth(handler);
        var clock = new FakeClock();
        var delays = new List<TimeSpan>();

        var code = await oauth.RequestDeviceCodeAsync(CancellationToken.None);
        Assert.Equal("NINJA-4821", code.UserCode);
        Assert.Equal(TimeSpan.FromSeconds(5), code.Interval);
        Assert.DoesNotContain("fixture-device-auth-id", code.ToString(), StringComparison.Ordinal);

        var authorization = await oauth.WaitForDeviceAuthorizationAsync(code, clock, (span, _) =>
        {
            delays.Add(span);
            clock.Advance(span);
            return Task.CompletedTask;
        }, ChatGptOAuth.DeviceCodeTimeout, CancellationToken.None);
        Assert.Equal("fixture-device-authorization-code", authorization.AuthorizationCode);
        Assert.Equal("fixture-device-code-verifier", authorization.CodeVerifier);
        Assert.DoesNotContain("fixture-device", authorization.ToString(), StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], delays);

        var tokens = await oauth.ExchangeCodeAsync(authorization.AuthorizationCode, oauth.DeviceRedirectUri,
            authorization.CodeVerifier, CancellationToken.None);
        Assert.Equal("fixture-device-refresh-token", tokens.RefreshToken);
        handler.AssertComplete();
    }

    [Theory]
    [InlineData("""{"device_auth_id":"d","user_code":"U","interval":3}""", 3)]
    [InlineData("""{"device_auth_id":"d","user_code":"U","interval":"7"}""", 7)]
    [InlineData("""{"device_auth_id":"d","user_code":"U","interval":"0"}""", 1)]
    [InlineData("""{"device_auth_id":"d","user_code":"U","interval":0.2}""", 1)]
    [InlineData("""{"device_auth_id":"d","usercode":"U"}""", 5)]
    [InlineData("""{"device_auth_id":"d","user_code":"U","interval":-1e300}""", 1)]
    [InlineData("""{"device_auth_id":"d","user_code":"U","interval":"-1e300"}""", 1)]
    public async Task DeviceCode_IntervalIsANumberOrString_AndAtLeastOneSecond(string body, int seconds)
    {
        var code = await OAuth(new StaticHandler(200, body)).RequestDeviceCodeAsync(CancellationToken.None);

        Assert.Equal("U", code.UserCode);
        Assert.Equal(TimeSpan.FromSeconds(seconds), code.Interval);
    }

    [Fact]
    public async Task DevicePoll_AnyOtherStatus_IsAFailure()
    {
        var handler = RecordedExchangeHandler.Load("device-poll-failure.json");
        var oauth = OAuth(handler);
        var code = await oauth.RequestDeviceCodeAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() => oauth.WaitForDeviceAuthorizationAsync(code, new FakeClock(),
            (_, _) => Task.CompletedTask, ChatGptOAuth.DeviceCodeTimeout, CancellationToken.None));

        Assert.Equal("the device code poll failed with HTTP 500 (server_error: device authorization failed)", ex.Message);
        handler.AssertComplete();
    }

    [Fact]
    public async Task DevicePoll_GivesUpAfter15Minutes_OnTheClock()
    {
        var handler = RecordedExchangeHandler.Load("device-timeout.json");
        var oauth = OAuth(handler);
        var clock = new FakeClock();
        var code = await oauth.RequestDeviceCodeAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<ChatGptDeviceCodeTimeoutException>(() => oauth.WaitForDeviceAuthorizationAsync(code,
            clock, (span, _) =>
            {
                clock.Advance(span);
                return Task.CompletedTask;
            }, ChatGptOAuth.DeviceCodeTimeout, CancellationToken.None));

        Assert.Equal(TimeSpan.FromMinutes(15), ex.Timeout);
        Assert.Equal(FakeClock.Start.AddMinutes(15), clock.GetUtcNow());
        // One user-code request, then a poll at 0 s, 5 s, ..., 900 s.
        Assert.Equal(1 + 181, handler.Requests.Count);
        handler.AssertComplete();
    }

    [Fact]
    public async Task Refresh_PostsJsonWithExactlyThreeFields_AndReturnsTheRotatedTokens()
    {
        var handler = RecordedExchangeHandler.Load("refresh.json");
        var tokens = await OAuth(handler).RefreshAsync("fixture-old-refresh-token", CancellationToken.None);

        handler.AssertComplete();
        Assert.Equal(handler.Jwts["access"], tokens.AccessToken);
        Assert.Equal(handler.Jwts["id"], tokens.IdToken);
        Assert.Equal("fixture-rotated-refresh-token", tokens.RefreshToken);
    }

    [Theory]
    [InlineData(401, """{"error":"unauthorized"}""", true)]
    [InlineData(401, "not json", true)]
    [InlineData(400, """{"error":"invalid_grant"}""", true)]
    [InlineData(400, """{"error":{"code":"refresh_token_expired","message":"expired"}}""", true)]
    [InlineData(400, """{"error":"refresh_token_reused"}""", true)]
    [InlineData(403, """{"code":"refresh_token_invalidated"}""", true)]
    [InlineData(400, """{"error":"invalid_request","code":"refresh_token_expired"}""", true)]
    [InlineData(400, """{"error":"invalid_request"}""", false)]
    [InlineData(403, """{"error":"invalid_grant"}""", false)]
    [InlineData(500, """{"error":"server_error"}""", false)]
    [InlineData(503, "<html>down</html>", false)]
    [InlineData(429, "{}", false)]
    public async Task Refresh_FailureClasses(int status, string body, bool permanent)
    {
        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() =>
            OAuth(new StaticHandler(status, body)).RefreshAsync("fixture-old-refresh-token", CancellationToken.None));

        Assert.Equal(permanent, ex.IsPermanent);
        Assert.Equal(status, ex.StatusCode);
        Assert.StartsWith($"the token refresh failed with HTTP {status}", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-old-refresh-token", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("<html>", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientTimeout_IsATransientOAuthError()
    {
        var handler = new HangingHandler();
        var oauth = new ChatGptOAuth(new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) });

        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() =>
            oauth.RefreshAsync("fixture-old-refresh-token", CancellationToken.None));

        Assert.False(ex.IsPermanent);
        Assert.Null(ex.StatusCode);
        Assert.Equal("the token refresh to https://auth.openai.com timed out", ex.Message);
        Assert.EndsWith("timed out", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Cancellation_IsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OAuth(new StaticHandler(200, "{}")).RefreshAsync("token", cts.Token));
    }

    // ---- The loopback callback listener --------------------------------------------------------------------------

    internal static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    internal static async Task<(int Status, string Body)> GetAsync(string url)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var response = await http.GetAsync(url);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Listener_TakesTheFirstFreePort_WithoutContactingABusyOne()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        int busyPort = ((IPEndPoint)busy.LocalEndpoint).Port;
        int freePort = FreePort();

        await using var listener = OAuthCallbackListener.Start([busyPort, freePort], "state-1");

        Assert.Equal(freePort, listener.Port);
        Assert.False(busy.Pending(), "the listener must never connect to (or send /cancel to) a process holding a port");
    }

    [Fact]
    public void Listener_AllPortsBusy_Throws()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        int[] ports = [((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port];

        var ex = Assert.Throws<CallbackPortsBusyException>(() => OAuthCallbackListener.Start(ports, "state-1"));

        Assert.Equal(ports, ex.Ports);
    }

    [Fact]
    public async Task Listener_Answers404_StateMismatch_AndMissingCode_ThenReturnsTheCode()
    {
        await using var listener = OAuthCallbackListener.Start([FreePort()], "the-state");
        string root = $"http://127.0.0.1:{listener.Port}";
        var wait = listener.WaitAsync(CancellationToken.None);

        Assert.Equal((404, "Not found"), await GetAsync(root + "/other?code=c&state=the-state"));
        Assert.Equal((404, "Not found"), await GetAsync(root + "/"));
        Assert.Equal((400, "State mismatch"), await GetAsync(root + "/auth/callback?code=c&state=wrong"));
        Assert.Equal((400, "State mismatch"), await GetAsync(root + "/auth/callback?code=c"));
        Assert.Equal((400, "State mismatch"), await GetAsync(root + "/auth/callback?error=access_denied&state=wrong"));
        Assert.Equal((400, "Missing authorization code"), await GetAsync(root + "/auth/callback?state=the-state"));
        Assert.False(wait.IsCompleted);

        var (status, body) = await GetAsync(root + "/auth/callback?code=the%20code%2Bplus&state=the-state");

        Assert.Equal(200, status);
        // The page claims no outcome: the token exchange and the save run only after it is served.
        Assert.Contains("CodeNinja received your sign-in", body, StringComparison.Ordinal);
        Assert.Contains("Return to the terminal to see whether signing in finished. You can close this tab.", body,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Signed in", body, StringComparison.Ordinal);
        var result = await wait.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new OAuthCallbackResult("the code+plus", null, null), result);
        Assert.DoesNotContain("the code", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listener_ErrorParameter_WithTheRightState_EndsTheWait()
    {
        await using var listener = OAuthCallbackListener.Start([FreePort()], "the-state");

        var (status, _) = await GetAsync(
            $"http://127.0.0.1:{listener.Port}/auth/callback?error=access_denied&error_description=User+said+no&state=the-state");

        Assert.Equal(400, status);
        Assert.Equal(new OAuthCallbackResult(null, "access_denied", "User said no"),
            await listener.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Listener_ReleasesItsPortOnDispose()
    {
        int port = FreePort();
        await using (OAuthCallbackListener.Start([port], "s"))
        {
        }

        await using var again = OAuthCallbackListener.Start([port], "s");
        Assert.Equal(port, again.Port);
    }

    internal static void AssertNoSecret(Exception ex, IEnumerable<string> secrets)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            foreach (string secret in secrets)
            {
                Assert.DoesNotContain(secret, current.Message, StringComparison.Ordinal);
            }
        }
    }
}
