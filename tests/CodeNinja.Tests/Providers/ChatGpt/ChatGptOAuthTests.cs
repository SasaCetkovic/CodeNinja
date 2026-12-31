using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CodeNinja.Exceptions;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>
/// The ChatGPT OAuth wire format (Story 14.1) against recorded exchanges: PKCE and state, the code exchange, the device
/// code and its poll, the refresh's failure classes, and the loopback callback listener.
/// </summary>
public sealed class ChatGptOAuthTests
{
    private static ChatGptOAuth OAuth(HttpMessageHandler handler) => new(new HttpClient(handler));

    [Fact]
    public void Pkce_Is64RandomBytes_WithAnS256Challenge_AndStateIs32RandomBytes()
    {
        var first = ChatGptOAuth.CreatePkce();
        var second = ChatGptOAuth.CreatePkce();

        Assert.Equal(86, first.Verifier.Length);
        Assert.DoesNotContain('=', first.Verifier);
        Assert.Equal(64, Base64Url.DecodeFromChars(first.Verifier).Length);
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(first.Verifier))), first.Challenge);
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

        // A code nobody approves: the poll gives up after 15 minutes on the clock, not the wall clock.
        var pending = RecordedExchangeHandler.Load("device-timeout.json");
        var waiting = OAuth(pending);
        var pendingClock = new FakeClock();
        var pendingCode = await waiting.RequestDeviceCodeAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<ChatGptDeviceCodeTimeoutException>(() => waiting.WaitForDeviceAuthorizationAsync(
            pendingCode, pendingClock, (span, _) =>
            {
                pendingClock.Advance(span);
                return Task.CompletedTask;
            }, ChatGptOAuth.DeviceCodeTimeout, CancellationToken.None));

        Assert.Equal(TimeSpan.FromMinutes(15), ex.Timeout);
        Assert.Equal(FakeClock.Start.AddMinutes(15), pendingClock.GetUtcNow());
        // One user-code request, then a poll at 0 s, 5 s, ..., 895 s. No poll at the deadline.
        Assert.Equal(1 + 180, pending.Requests.Count);
        pending.AssertComplete();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeviceFlow_CancelsAnInFlightPoll_AndDistinguishesCallerCancellation(bool callerCancels)
    {
        var clock = new ManualTimeProvider();
        var handler = new HangingHandler();
        using var caller = new CancellationTokenSource();
        var wait = OAuth(handler).WaitForDeviceAuthorizationAsync(new("id", "code", TimeSpan.FromSeconds(5)), clock, Task.Delay, ChatGptOAuth.DeviceCodeTimeout, caller.Token);
        Assert.Equal(1, handler.Count);
        clock.Advance(ChatGptOAuth.DeviceCodeTimeout - TimeSpan.FromSeconds(1));
        Assert.False(wait.IsCompleted);

        if (callerCancels)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<ChatGptDeviceCodeTimeoutException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.Equal(0, clock.Waiting);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 1)]
    public async Task DeviceFlow_NeverAcceptsApprovalAtOrAfterTheDeadline(int timeoutSeconds, int expectedPolls)
    {
        // This clock advances without firing timers, so even a successful late response must be checked.
        var clock = new FakeClock();
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(200, """{"authorization_code":"late","code_verifier":"v"}"""))
        {
            OnRequest = _ => clock.Advance(TimeSpan.FromSeconds(5))
        };

        await Assert.ThrowsAsync<ChatGptDeviceCodeTimeoutException>(() => OAuth(handler).WaitForDeviceAuthorizationAsync(
            new("id", "code", TimeSpan.FromSeconds(1)), clock, Task.Delay, TimeSpan.FromSeconds(timeoutSeconds), CancellationToken.None));

        Assert.Equal(expectedPolls, handler.Requests.Count);
    }

    [Theory]
    [InlineData(null, 401, """{"error":"unauthorized"}""", true)]
    [InlineData(null, 400, """{"error":"invalid_grant"}""", true)]
    [InlineData(null, 400, """{"error":{"code":"refresh_token_expired","message":"expired"}}""", true)]
    [InlineData(null, 403, """{"code":"refresh_token_invalidated"}""", true)]
    [InlineData(null, 400, """{"error":"invalid_request"}""", false)]
    [InlineData(null, 503, "<html>down</html>", false)]
    // A network failure and a client timeout are transient, with no status.
    [InlineData("unreachable", 0, "", false)]
    [InlineData("hanging", 0, "", false)]
    public async Task Refresh_FailureClasses(string? transport, int status, string body, bool permanent)
    {
        HttpMessageHandler handler = transport switch
        {
            "unreachable" => new UnreachableHandler(),
            "hanging" => new HangingHandler(),
            _ => new StaticHandler(status, body)
        };
        var oauth = new ChatGptOAuth(new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(transport == "hanging" ? 100 : 30_000) });

        var ex = await Assert.ThrowsAsync<ChatGptOAuthException>(() => oauth.RefreshAsync("fixture-old-refresh-token", CancellationToken.None));

        Assert.Equal(permanent, ex.IsPermanent);
        Assert.Equal(transport is null ? status : (int?)null, ex.StatusCode);
        Assert.DoesNotContain("fixture-old-refresh-token", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("<html>", ex.Message, StringComparison.Ordinal);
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

    [Theory]
    [InlineData(false)]
    // An error parameter with the right state ends the wait too.
    [InlineData(true)]
    public async Task Listener_Answers404_StateMismatch_AndMissingCode_ThenReturnsTheCode(bool error)
    {
        await using var listener = OAuthCallbackListener.Start([FreePort()], "the-state");
        string root = $"http://127.0.0.1:{listener.Port}";
        var wait = listener.WaitAsync(CancellationToken.None);

        Assert.Equal(404, (await GetAsync(root + "/other?code=c&state=the-state")).Status);
        Assert.Equal(404, (await GetAsync(root + "/")).Status);
        Assert.Equal(400, (await GetAsync(root + "/auth/callback?code=c&state=wrong")).Status);
        Assert.Equal(400, (await GetAsync(root + "/auth/callback?code=c")).Status);
        Assert.Equal(400, (await GetAsync(root + "/auth/callback?error=access_denied&state=wrong")).Status);
        Assert.Equal(400, (await GetAsync(root + "/auth/callback?state=the-state")).Status);
        Assert.False(wait.IsCompleted);

        var (status, _) = await GetAsync(error
            ? root + "/auth/callback?error=access_denied&error_description=User+said+no&state=the-state"
            : root + "/auth/callback?code=the%20code%2Bplus&state=the-state");

        Assert.Equal(error ? 400 : 200, status);
        var result = await wait.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(error ? new OAuthCallbackResult(null, "access_denied", "User said no") : new OAuthCallbackResult("the code+plus", null, null),
            result);
        Assert.DoesNotContain("the code", result.ToString(), StringComparison.Ordinal);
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
