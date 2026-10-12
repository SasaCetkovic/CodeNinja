using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using CodeNinja.Cli;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tests.Providers.ChatGpt;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>codeninja login chatgpt [--device]</c>, <c>login status</c> and <c>logout chatgpt</c> through
/// <see cref="Program.Main"/> (Story 14.1). Every run isolates <c>HOME</c>, <c>XDG_STATE_HOME</c> and <c>CODEX_HOME</c>
/// to one temp user root (CodeNinja's file is <c>state/codeninja/auth.json</c> and Codex's <c>home/.codex/auth.json</c>
/// under it), replaces the network with recorded exchanges and the browser with a fake that fires the callback over
/// real loopback HTTP, and then scans stdout, stderr and every file under the temp root except CodeNinja's
/// <c>auth.json</c> for every fixture token, code and verifier.
/// </summary>
[Collection("SequentialCli")]
[UnsupportedOSPlatform("windows")]
public sealed class LoginCommandTests : IDisposable
{
    private const string Warning =
        "warning: Signing in with ChatGPT isn't officially supported for third-party tools like CodeNinja, and OpenAI may remove it at any time.";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-login-").FullName;
    private readonly Func<ChatGptLoginEnvironment>? _originalOverride = Program.ChatGptLoginOverride;
    private readonly string? _originalPath = System.Environment.GetEnvironmentVariable("PATH");
    private readonly FakeClock _clock = new();
    private readonly SeededSecrets _seeded = new();
    private readonly FakeBrowser _browser = new();
    private readonly List<TimeSpan> _pollDelays = [];
    private readonly List<RecordedExchangeHandler> _handlers = [];
    private readonly int[] _ports = TwoFreePorts();
    private ChatGptLoginEnvironment _environment;

    public LoginCommandTests()
    {
        Directory.CreateDirectory(UserRoot);
        _environment = LoginEnvironment(new UnreachableHandler());
        Program.ChatGptLoginOverride = () => _environment;
    }

    public void Dispose()
    {
        Program.ChatGptLoginOverride = _originalOverride;
        System.Environment.SetEnvironmentVariable("PATH", _originalPath);
        foreach (string folder in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).Prepend(_root))
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static int[] TwoFreePorts()
    {
        int first = ChatGptOAuthTests.FreePort();
        int second;
        do second = ChatGptOAuthTests.FreePort(); while (second == first);
        return [first, second];
    }

    // The space checks that paths are printed and used as one argument.
    private string UserRoot => Path.Combine(_root, "user root");
    private string StateFolder => Path.Combine(UserRoot, "state", "codeninja");
    private string AuthPath => Path.Combine(StateFolder, "auth.json");
    private string CodexHome => Path.Combine(UserRoot, "home", ".codex");
    private string CodexAuthPath => Path.Combine(CodexHome, "auth.json");

    private ChatGptLoginEnvironment LoginEnvironment(HttpMessageHandler handler, bool browserAvailable = true) => new()
    {
        HttpHandler = handler,
        CallbackPorts = _ports,
        BrowserLauncher = _browser,
        IsBrowserAvailable = () => browserAvailable,
        Time = _clock,
        PollDelay = (span, _) =>
        {
            _pollDelays.Add(span);
            _clock.Advance(span);
            return Task.CompletedTask;
        },
        BrowserTimeout = TimeSpan.FromSeconds(30),
        HttpTimeout = TimeSpan.FromSeconds(30),
    };

    private RecordedExchangeHandler Use(string fixture, bool browserAvailable = true)
    {
        var handler = RecordedExchangeHandler.Load(fixture);
        _handlers.Add(handler);
        _environment = LoginEnvironment(handler, browserAvailable);
        return handler;
    }

    private Task<ProgramHarness.Result> RunAsync(params string[] args) => RunAsync(CancellationToken.None, args);

    /// <summary>
    /// Runs Main and checks what every run must hold: no secret leaked (AC), the Codex file's bytes, last-write time and
    /// mode unchanged (AC), and, for every <c>login chatgpt</c> that got past the parser, the warning as stderr line 1.
    /// </summary>
    private async Task<ProgramHarness.Result> RunAsync(CancellationToken cancellationToken, params string[] args)
    {
        var codexBefore = File.Exists(CodexAuthPath) ? FileSnapshot.Of(CodexAuthPath) : null;

        var result = await ProgramHarness.RunAsync(args, userRoot: UserRoot, cancellationToken: cancellationToken);

        AssertNoSecretLeaked(result);
        if (codexBefore is not null) codexBefore.AssertUnchanged(CodexAuthPath);
        else Assert.False(File.Exists(CodexAuthPath));
        if (args is ["login", "chatgpt", ..] && result.ExitCode != 2)
        {
            Assert.Equal(Warning, Lines(result.Stderr)[0]);
        }

        return result;
    }

    private static string[] Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

    /// <summary>
    /// AC: no fixture token, code or verifier in stdout, stderr or any file under the root except CodeNinja's
    /// <c>auth.json</c>; seeded Codex tokens appear in Codex's own file only.
    /// </summary>
    private void AssertNoSecretLeaked(ProgramHarness.Result result)
    {
        var fixtureSecrets = _handlers.SelectMany(h => h.Secrets).Concat(_browser.Codes).Concat(_seeded.Own).Distinct().ToList();
        var allSecrets = fixtureSecrets.Concat(_seeded.Codex).ToList();
        foreach (string secret in allSecrets)
        {
            Assert.DoesNotContain(secret, result.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, result.Stderr, StringComparison.Ordinal);
        }

        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (file == AuthPath) continue;
            string content;
            try
            {
                content = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                content = LockedFile.Read(file); // A lock file a test holds: .NET's own reader is refused.
            }

            var forbidden = file == CodexAuthPath ? fixtureSecrets : allSecrets;
            foreach (string secret in forbidden)
            {
                Assert.False(content.Contains(secret, StringComparison.Ordinal), $"a secret was written to {file}");
            }
        }
    }

    private static UnixFileMode Mode(string path) => File.GetUnixFileMode(path);

    private JsonObject SavedEntry() => JsonNode.Parse(File.ReadAllText(AuthPath))!["chatgpt"]!.AsObject();

    // ---- Browser sign-in ---------------------------------------------------------------------------------------

    [Fact]
    public async Task BrowserSignIn_CarriesEveryConstant_HashesTheVerifier_AndSaves0600()
    {
        var handler = Use("browser-signin.json");
        _browser.OnLaunch = url => _browser.DeliverAsync(url, $"code={handler.CallbackCode}");

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        string[] lines = Lines(result.Stderr);
        Assert.Equal(Warning, lines[0]);
        Assert.Equal(3, lines.Length);

        string url = Assert.Single(_browser.Urls);
        Assert.Contains(url, lines[1], StringComparison.Ordinal);
        var authorize = new Uri(url);
        Assert.Equal("https://auth.openai.com/oauth/authorize", authorize.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("app_EMoamEEZ73f0CkXaXp7hrann", query["client_id"]);
        Assert.Equal($"http://127.0.0.1:{_ports[0]}/auth/callback", query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("openid profile email offline_access", query["scope"]);
        Assert.Equal("true", query["id_token_add_organizations"]);
        Assert.Equal("true", query["codex_cli_simplified_flow"]);
        Assert.Equal("codex_cli_rs", query["originator"]);
        Assert.False(string.IsNullOrEmpty(query["state"]));

        var exchange = Assert.Single(handler.Requests);
        Assert.Equal(query["redirect_uri"], exchange.Fields["redirect_uri"]);
        Assert.Equal(query["code_challenge"], ChatGptOAuth.ComputeChallenge(exchange.Fields["code_verifier"]));
        Assert.Equal((200, true), (_browser.Responses[0].Status, _browser.Responses[0].Body.Contains("CodeNinja received your sign-in")));

        Assert.Equal($"Signed in with ChatGPT as ninja@example.com (plus plan); credentials saved to {AuthPath}", lines[2]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(AuthPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, Mode(StateFolder));
        var entry = SavedEntry();
        Assert.Equal(handler.Jwts["id"], entry["idToken"]!.GetValue<string>());
        Assert.Equal(handler.Jwts["access"], entry["accessToken"]!.GetValue<string>());
        Assert.Equal("fixture-browser-refresh-token", entry["refreshToken"]!.GetValue<string>());
        Assert.Equal("acct-browser-fixture", entry["accountId"]!.GetValue<string>());
        Assert.Equal("2026-10-04T13:00:00Z", entry["expiresAt"]!.GetValue<string>());
        Assert.Equal("2026-10-04T12:00:00Z", entry["lastRefresh"]!.GetValue<string>());
        Assert.Equal(string.Empty, result.Stdout);
    }

    [Fact]
    public async Task StateMismatch_Gets400_AndTheListenerKeepsWaiting()
    {
        var handler = Use("browser-signin.json");
        _browser.OnLaunch = async url =>
        {
            await _browser.DeliverAsync(url, $"code={handler.CallbackCode}", state: "forged-state");
            await _browser.DeliverAsync(url, $"code={handler.CallbackCode}");
        };

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal((400, "State mismatch"), _browser.Responses[0]);
        Assert.Equal(200, _browser.Responses[1].Status);
        handler.AssertComplete();
        Assert.True(File.Exists(AuthPath));
    }

    [Fact]
    public async Task Denied_PrintsOneLine_AndExits1()
    {
        var handler = Use("browser-signin.json");
        _browser.OnLaunch = url => _browser.DeliverAsync(url, "error=access_denied&error_description=The+user+said+no");

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(1, result.ExitCode);
        string[] lines = Lines(result.Stderr);
        Assert.Equal(Warning, lines[0]);
        Assert.Equal("ChatGPT sign-in was denied (access_denied: The user said no); nothing was saved", lines[^1]);
        Assert.Equal(3, lines.Length);
        Assert.Empty(handler.Requests);
        Assert.False(File.Exists(AuthPath));
    }

    [Fact]
    public async Task BrowserTimeout_PrintsOneLine_AndExits1()
    {
        Use("browser-signin.json");
        _environment = _environment with { BrowserTimeout = TimeSpan.FromMilliseconds(300) };

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("ChatGPT sign-in timed out: no browser sign-in arrived within 1 second; nothing was saved",
            Lines(result.Stderr)[^1]);
        Assert.False(File.Exists(AuthPath));
    }

    [Fact]
    public async Task CtrlC_PrintsOneLine_AndExits1()
    {
        Use("browser-signin.json");
        using var cts = new CancellationTokenSource();
        _browser.OnLaunch = _ =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        var result = await RunAsync(cts.Token, "login", "chatgpt");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("ChatGPT sign-in cancelled; nothing was saved", Lines(result.Stderr)[^1]);
        Assert.False(File.Exists(AuthPath));
    }

    /// <summary>
    /// A real Ctrl+C reaches the action only through the invocation's token (System.CommandLine's termination handler
    /// cancels it), so this cancels the token handed to the invocation.
    /// </summary>
    [Fact]
    public async Task CtrlC_CancelsTheActionToken_WithoutTheBuildersToken()
    {
        Use("browser-signin.json");
        _environment = _environment with { BrowserTimeout = TimeSpan.FromSeconds(5) };
        using var cts = new CancellationTokenSource();
        _browser.OnLaunch = _ =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        var root = CommandLineBuilder.BuildRootCommand((_, _) => throw new InvalidOperationException("no session runs"),
            chatGptLogin: () => _environment);

        var originalError = Console.Error;
        string? originalStateHome = System.Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        using var stderr = new StringWriter();
        int exitCode;
        using (new HermeticUserConfig(UserRoot))
        {
            try
            {
                System.Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(UserRoot, "state"));
                Console.SetError(stderr);
                exitCode = await root.Parse(["login", "chatgpt"]).InvokeAsync(cancellationToken: cts.Token);
            }
            finally
            {
                Console.SetError(originalError);
                System.Environment.SetEnvironmentVariable("XDG_STATE_HOME", originalStateHome);
            }
        }

        Assert.Equal(1, exitCode);
        string[] lines = Lines(stderr.ToString());
        Assert.Equal(Warning, lines[0]);
        Assert.Equal("ChatGPT sign-in cancelled; nothing was saved", lines[^1]);
        Assert.False(File.Exists(AuthPath));
        AssertNoSecretLeaked(new ProgramHarness.Result(exitCode, string.Empty, stderr.ToString()));
    }

    [Fact]
    public async Task CtrlC_DuringTheDeviceFlow_Exits1()
    {
        Use("device-timeout.json");
        using var cts = new CancellationTokenSource();
        _environment = _environment with
        {
            PollDelay = (_, token) =>
            {
                cts.Cancel();
                return Task.Delay(Timeout.Infinite, token);
            }
        };

        var result = await RunAsync(cts.Token, "login", "chatgpt", "--device");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("ChatGPT sign-in cancelled; nothing was saved", Lines(result.Stderr)[^1]);
    }

    [Fact]
    public async Task ExchangeHttpFailure_QuotesOnlyTheStatus_AndExits1()
    {
        var handler = Use("token-exchange-failure.json");
        _browser.OnLaunch = url => _browser.DeliverAsync(url, $"code={handler.CallbackCode}");

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(1, result.ExitCode);
        handler.AssertComplete();
        Assert.Equal("ChatGPT sign-in failed: the token exchange failed with HTTP 500", Lines(result.Stderr)[^1]);
        Assert.DoesNotContain("upstream-raw-body-sentinel", result.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(AuthPath));
    }

    [Fact]
    public async Task SaveFailure_PrintsOneLine_Exits1_AndLeavesNoTempFile()
    {
        var handler = Use("browser-signin.json");
        _browser.OnLaunch = url => _browser.DeliverAsync(url, $"code={handler.CallbackCode}");
        Directory.CreateDirectory(Path.Combine(AuthPath, "occupied")); // A folder where the file belongs.

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith($"ChatGPT sign-in failed: cannot write {AuthPath}: ", Lines(result.Stderr)[^1], StringComparison.Ordinal);
        Assert.Equal(["auth.json"], Directory.EnumerateFileSystemEntries(StateFolder).Select(Path.GetFileName));
    }

    // ---- Device sign-in and the fallbacks ----------------------------------------------------------------------

    [Fact]
    public async Task DeviceSignIn_ShowsTheCode_PollsPast403And404_AndExchangesWithTheDeviceRedirect()
    {
        var handler = Use("device-signin.json");

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Empty(_browser.Urls);
        string[] lines = Lines(result.Stderr);
        Assert.Equal(Warning, lines[0]);
        Assert.Equal("To sign in, open https://auth.openai.com/codex/device and enter NINJA-4821 (waiting up to 15 minutes)",
            lines[1]);
        Assert.Equal($"Signed in with ChatGPT as device@example.com (pro plan); credentials saved to {AuthPath}", lines[2]);
        Assert.Equal(3, lines.Length);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], _pollDelays);
        Assert.Equal("https://auth.openai.com/deviceauth/callback", handler.Requests[^1].Fields["redirect_uri"]);
        Assert.Equal("fixture-device-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(AuthPath));
    }

    [Fact]
    public async Task NoBrowser_FallsBackToTheDeviceFlow_WithOneLine()
    {
        var handler = Use("device-signin.json", browserAvailable: false);

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Empty(_browser.Urls);
        string[] lines = Lines(result.Stderr);
        Assert.Equal([Warning, "No browser is available here; signing in with a device code instead"], lines[..2]);
        Assert.StartsWith("To sign in, open https://auth.openai.com/codex/device", lines[2], StringComparison.Ordinal);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public async Task BrowserLaunchFailure_FallsBackToTheDeviceFlow_WithOneLine()
    {
        var handler = Use("device-signin.json");
        _browser.LaunchFailure = "xdg-open exited with code 3";

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        string[] lines = Lines(result.Stderr);
        Assert.Equal("Cannot open a browser (xdg-open exited with code 3); signing in with a device code instead", lines[1]);
        Assert.Equal(4, lines.Length);
        // The listener was released.
        using var probe = new TcpListener(IPAddress.Loopback, _ports[0]);
        probe.Start();
    }

    [Fact]
    public async Task PortsBusy_FallsBackToTheDeviceFlow_WithOneLine()
    {
        var handler = Use("device-signin.json");
        using var first = new TcpListener(IPAddress.Loopback, _ports[0]);
        using var second = new TcpListener(IPAddress.Loopback, _ports[1]);
        first.Start();
        second.Start();

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Empty(_browser.Urls);
        Assert.False(first.Pending());
        Assert.False(second.Pending());
        string[] lines = Lines(result.Stderr);
        Assert.Equal($"Ports {_ports[0]} and {_ports[1]} on 127.0.0.1 are in use, so the browser sign-in can't receive its " +
                     "callback; signing in with a device code instead", lines[1]);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public async Task DeviceTimeout_OnTheFakeClock_PrintsOneLine_AndSavesNothing()
    {
        var handler = Use("device-timeout.json");

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(1, result.ExitCode);
        handler.AssertComplete();
        string[] lines = Lines(result.Stderr);
        Assert.Equal("ChatGPT sign-in timed out: the device code was not approved within 15 minutes; nothing was saved", lines[^1]);
        Assert.Equal(3, lines.Length);
        Assert.Equal(FakeClock.Start.AddMinutes(15), _clock.GetUtcNow());
        Assert.False(Directory.Exists(StateFolder));
    }

    [Fact]
    public async Task NetworkFailure_PrintsOneLine_AndExits1()
    {
        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(1, result.ExitCode);
        string[] lines = Lines(result.Stderr);
        Assert.Equal([Warning, "ChatGPT sign-in failed: the device code request could not reach https://auth.openai.com: " +
                               "Connection refused (auth.openai.com:443)"], lines);
    }

    // ---- Existing sign-ins -------------------------------------------------------------------------------------

    [Fact]
    public async Task CodexReuse_NeedsNoHttpOrBrowser_AndLeavesTheCodexFileUntouched()
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        var before = FileSnapshot.Of(CodexAuthPath);
        var handler = new UnreachableHandler();
        _environment = LoginEnvironment(handler);

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([Warning, $"Reusing the Codex CLI sign-in at {CodexAuthPath} as codex@example.com, expires " +
                               "2026-10-04T14:00:00Z; CodeNinja only reads that file, so no new sign-in is needed"],
            Lines(result.Stderr));
        Assert.Equal(0, handler.Count);
        Assert.Empty(_browser.Urls);
        before.AssertUnchanged(CodexAuthPath);
        Assert.Equal(["auth.json"], Directory.EnumerateFileSystemEntries(CodexHome).Select(Path.GetFileName));
        Assert.False(Directory.Exists(StateFolder));
    }

    [Fact]
    public async Task CodexExpired_PrintsOneLine_ThenSignsInAgain()
    {
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddDays(-1));
        var before = FileSnapshot.Of(CodexAuthPath);
        var handler = Use("device-signin.json");

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        string[] lines = Lines(result.Stderr);
        Assert.Equal($"The Codex CLI sign-in at {CodexAuthPath} expired 2026-10-03T12:00:00Z; signing in to CodeNinja instead",
            lines[1]);
        Assert.StartsWith("To sign in, open", lines[2], StringComparison.Ordinal);
        Assert.Equal(4, lines.Length);
        before.AssertUnchanged(CodexAuthPath);
    }

    [Fact]
    public async Task CodexKeyring_PrintsOneLine_ThenSignsInAgain()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");
        var handler = Use("device-signin.json");

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Equal("Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read; signing in to CodeNinja instead",
            Lines(result.Stderr)[1]);
    }

    [Theory]
    [InlineData("{ \"tokens\": \"raw-contents-sentinel\"", "it is not valid JSON")]
    [InlineData("{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"raw-contents-sentinel\"}", "it is not a ChatGPT sign-in")]
    public async Task CodexUnusable_PrintsOneLineNamingThePathAndReason_ThenSignsInAgain(string content, string reason)
    {
        SeededSecrets.WriteCodexFile(CodexHome, content);
        var before = FileSnapshot.Of(CodexAuthPath);
        var handler = Use("device-signin.json");

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Equal($"Cannot reuse the Codex CLI sign-in at {CodexAuthPath}: {reason}; signing in to CodeNinja instead",
            Lines(result.Stderr)[1]);
        Assert.DoesNotContain("raw-contents-sentinel", result.Stderr, StringComparison.Ordinal);
        before.AssertUnchanged(CodexAuthPath);
    }

    [Fact]
    public async Task OwnSignIn_Usable_ReportsIt_WithoutNetwork()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        var before = FileSnapshot.Of(AuthPath);
        var codexBefore = FileSnapshot.Of(CodexAuthPath);
        var handler = new UnreachableHandler();
        _environment = LoginEnvironment(handler);

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([Warning, "Already signed in with ChatGPT as ninja@example.com (plus plan), expires 2026-10-04T13:00:00Z; " +
                               $"credentials in {AuthPath}. To sign out, run codeninja logout chatgpt"], Lines(result.Stderr));
        Assert.Equal(0, handler.Count);
        Assert.Empty(_browser.Urls);
        before.AssertUnchanged(AuthPath);
        codexBefore.AssertUnchanged(CodexAuthPath);
    }

    [Fact]
    public async Task OwnSignIn_NearExpiry_IsRefreshed_WithNoBrowserAndNoDeviceCode()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var handler = Use("refresh.json");

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Single(handler.Requests);
        Assert.Empty(_browser.Urls);
        Assert.Equal([Warning, "Already signed in with ChatGPT as ninja@example.com (plus plan), expires 2026-10-04T14:00:00Z; " +
                               $"credentials in {AuthPath}. To sign out, run codeninja logout chatgpt"], Lines(result.Stderr));
        Assert.Equal("fixture-rotated-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(AuthPath));
    }

    [Fact]
    public async Task OwnSignIn_Revoked_PrintsOneLine_ThenSignsInAgain()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        var revoked = RecordedExchangeHandler.Load("refresh-revoked.json");
        var device = RecordedExchangeHandler.Load("device-signin.json");
        _handlers.AddRange([revoked, device]);
        _environment = LoginEnvironment(new ChainedHandler(revoked, device));

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(0, result.ExitCode);
        revoked.AssertComplete();
        device.AssertComplete();
        string[] lines = Lines(result.Stderr);
        Assert.Equal($"The ChatGPT sign-in in {AuthPath} can no longer be refreshed (the token refresh failed with HTTP 400 " +
                     "(invalid_grant: The refresh token was revoked.)); signing in again", lines[1]);
        Assert.Equal("fixture-device-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
    }

    [Fact]
    public async Task OwnSignIn_Revoked_WithAUsableCodexSignIn_SignsInAgain_InsteadOfReusingCodex()
    {
        // The dead own file would keep winning over the Codex sign-in, so reusing Codex would only loop back here.
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(2));
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        var revoked = RecordedExchangeHandler.Load("refresh-revoked.json");
        var device = RecordedExchangeHandler.Load("device-signin.json");
        _handlers.AddRange([revoked, device]);
        _environment = LoginEnvironment(new ChainedHandler(revoked, device));

        var result = await RunAsync("login", "chatgpt", "--device");

        Assert.Equal(0, result.ExitCode);
        revoked.AssertComplete();
        device.AssertComplete();
        Assert.DoesNotContain("Reusing the Codex CLI sign-in", result.Stderr, StringComparison.Ordinal);
        string[] lines = Lines(result.Stderr);
        Assert.Equal(4, lines.Length);
        Assert.EndsWith("; signing in again", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("To sign in, open https://auth.openai.com/codex/device", lines[2], StringComparison.Ordinal);
        Assert.Equal($"Signed in with ChatGPT as device@example.com (pro plan); credentials saved to {AuthPath}", lines[3]);
        var entry = SavedEntry();
        Assert.Equal(device.Jwts["access"], entry["accessToken"]!.GetValue<string>());
        Assert.Equal("fixture-device-refresh-token", entry["refreshToken"]!.GetValue<string>());
    }

    [Fact]
    public async Task CorruptOwnFile_WarnsOnce_ThenFallsThrough()
    {
        Directory.CreateDirectory(StateFolder);
        File.WriteAllText(AuthPath, "{ not json");
        _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        string[] lines = Lines(result.Stderr);
        Assert.Equal(Warning, lines[0]);
        Assert.Equal($"warning: ignoring the ChatGPT sign-in in {AuthPath}: it is not valid JSON", lines[1]);
        Assert.StartsWith("Reusing the Codex CLI sign-in", lines[2], StringComparison.Ordinal);
        Assert.Equal(3, lines.Length);
    }

    // ---- login status -----------------------------------------------------------------------------------------

    public static TheoryData<string> StatusStates => new()
    {
        "none", "own", "codex", "both", "keyring", "unusable", "own-expired", "codex-expired", "own-unknown-expiry"
    };

    private string Seed(string state)
    {
        switch (state)
        {
            case "own":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
                return $"ChatGPT: signed in (CodeNinja, {AuthPath}) as ninja@example.com, expires 2026-10-04T13:00:00Z";
            case "codex":
                _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
                return $"ChatGPT: signed in (Codex CLI, {CodexAuthPath}) as codex@example.com, expires 2026-10-04T14:00:00Z";
            case "both":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
                _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
                return $"ChatGPT: signed in (CodeNinja, {AuthPath}) as ninja@example.com, expires 2026-10-04T13:00:00Z";
            case "keyring":
                Directory.CreateDirectory(CodexHome);
                File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");
                return "ChatGPT: not signed in (Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read); " +
                       "run codeninja login chatgpt";
            case "unusable":
                SeededSecrets.WriteCodexFile(CodexHome, "{ broken");
                return $"ChatGPT: not signed in (the Codex CLI sign-in at {CodexAuthPath} is unusable: it is not valid JSON); " +
                       "run codeninja login chatgpt";
            case "own-expired":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(-1));
                return $"ChatGPT: signed in (CodeNinja, {AuthPath}) as ninja@example.com, expired 2026-10-04T11:00:00Z; " +
                       "run codeninja login chatgpt to refresh it";
            case "codex-expired":
                _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(-2));
                return $"ChatGPT: signed in (Codex CLI, {CodexAuthPath}) as codex@example.com, expired 2026-10-04T10:00:00Z; " +
                       "run codeninja login chatgpt or refresh the sign-in through the Codex CLI";
            case "own-unknown-expiry":
                _seeded.WriteOwn(AuthPath, expiresAt: null, email: null);
                return $"ChatGPT: signed in (CodeNinja, {AuthPath}), expiry unknown";
            default:
                return "ChatGPT: not signed in; run codeninja login chatgpt";
        }
    }

    private Dictionary<string, FileSnapshot> SnapshotAll() =>
        Directory.EnumerateFiles(UserRoot, "*", SearchOption.AllDirectories).ToDictionary(f => f, FileSnapshot.Of);

    [Theory]
    [MemberData(nameof(StatusStates))]
    public async Task Status_PrintsOneStdoutLine_WithNoNetworkAndNoRefresh(string state)
    {
        string expected = Seed(state);
        var handler = new UnreachableHandler();
        _environment = LoginEnvironment(handler);
        var before = SnapshotAll();

        var result = await RunAsync("login", "status");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([expected], Lines(result.Stdout));
        Assert.Equal(string.Empty, result.Stderr);
        Assert.Equal(0, handler.Count);
        Assert.Empty(_browser.Urls);
        foreach (var (path, snapshot) in before) snapshot.AssertUnchanged(path);
        Assert.Equal(before.Keys.Order(), SnapshotAll().Keys.Order());
    }

    [Fact]
    public async Task Status_WithACorruptOwnFile_WarnsOnStderr()
    {
        Directory.CreateDirectory(StateFolder);
        File.WriteAllText(AuthPath, "[]");

        var result = await RunAsync("login", "status");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["ChatGPT: not signed in; run codeninja login chatgpt"], Lines(result.Stdout));
        Assert.Equal([$"warning: ignoring the ChatGPT sign-in in {AuthPath}: it is not a JSON object"], Lines(result.Stderr));
    }

    // ---- logout chatgpt ---------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(StatusStates))]
    public async Task Logout_RemovesOnlyCodeNinjasFile(string state)
    {
        Seed(state);
        bool hadOwn = File.Exists(AuthPath);
        if (hadOwn) File.WriteAllText(AuthPath + ".lock", string.Empty);
        var codexBefore = File.Exists(CodexAuthPath) ? FileSnapshot.Of(CodexAuthPath) : null;
        var codexFiles = Directory.Exists(CodexHome) ? Directory.EnumerateFileSystemEntries(CodexHome).Order().ToList() : [];
        var handler = new UnreachableHandler();
        _environment = LoginEnvironment(handler);

        var result = await RunAsync("logout", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        var expected = new List<string>
        {
            hadOwn ? $"Signed out of ChatGPT: removed {AuthPath}" : "CodeNinja has no ChatGPT sign-in to remove"
        };
        if (state is "codex" or "both" or "codex-expired")
        {
            expected.Add($"The Codex CLI sign-in at {CodexAuthPath} was left as is, and CodeNinja will keep reusing it");
        }

        Assert.Equal(expected, Lines(result.Stderr));
        Assert.Equal(string.Empty, result.Stdout);
        Assert.False(File.Exists(AuthPath));
        Assert.False(File.Exists(AuthPath + ".lock"));
        codexBefore?.AssertUnchanged(CodexAuthPath);
        Assert.Equal(codexFiles, Directory.Exists(CodexHome) ? Directory.EnumerateFileSystemEntries(CodexHome).Order().ToList() : []);
        Assert.Equal(0, handler.Count);
        if (!hadOwn) Assert.False(Directory.Exists(StateFolder));
    }

    [Fact]
    public async Task Logout_WaitsForARefreshHoldingTheLock_ThenRemovesTheFile()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        var held = new FileStream(AuthPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            await held.DisposeAsync();
        });

        var result = await RunAsync("logout", "chatgpt");
        await release;

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([$"Signed out of ChatGPT: removed {AuthPath}"], Lines(result.Stderr));
        Assert.False(File.Exists(AuthPath));
        Assert.False(File.Exists(AuthPath + ".lock"));
    }

    [Fact]
    public async Task Logout_WhileARefreshHoldsTheLockThroughTheWait_DeletesNothing_AndExits1()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        var before = FileSnapshot.Of(AuthPath);
        _environment = _environment with { LogoutLockTimeout = TimeSpan.FromMilliseconds(300) };

        ProgramHarness.Result result;
        using (new FileStream(AuthPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            result = await RunAsync("logout", "chatgpt");
        }

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["Cannot sign out of ChatGPT: another CodeNinja process is refreshing the sign-in; try again"],
            Lines(result.Stderr));
        before.AssertUnchanged(AuthPath);
        Assert.True(File.Exists(AuthPath + ".lock"));
    }

    [Fact]
    public async Task Logout_WhenTheFileCannotBeDeleted_Exits1()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        File.SetUnixFileMode(StateFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (CanWrite(StateFolder)) return; // Running as root: permissions do not apply.

            var result = await RunAsync("logout", "chatgpt");

            Assert.Equal(1, result.ExitCode);
            Assert.StartsWith($"Cannot sign out of ChatGPT: cannot delete {AuthPath}: ", Lines(result.Stderr).Single(),
                StringComparison.Ordinal);
            Assert.True(File.Exists(AuthPath));
        }
        finally
        {
            File.SetUnixFileMode(StateFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---- Usage and isolation ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("login")]
    [InlineData("login foo")]
    [InlineData("logout")]
    [InlineData("logout foo")]
    [InlineData("login status --device")]
    [InlineData("login chatgpt extra")]
    [InlineData("logout chatgpt --device")]
    public async Task UsageErrors_Exit2(string args)
    {
        var result = await RunAsync(args.Split(' '));

        Assert.Equal(2, result.ExitCode);
        Assert.DoesNotContain("warning: Signing in", result.Stderr, StringComparison.Ordinal);
        Assert.Empty(_browser.Urls);
    }

    [Fact]
    public async Task TheDevelopersCodexHome_IsNeverRead()
    {
        string dev = Path.Combine(_root, "developer codex");
        new SeededSecrets().WriteCodex(dev, FakeClock.Start.AddHours(2));
        string? original = System.Environment.GetEnvironmentVariable("CODEX_HOME");
        System.Environment.SetEnvironmentVariable("CODEX_HOME", dev);
        try
        {
            var result = await RunAsync("login", "status");

            Assert.Equal(["ChatGPT: not signed in; run codeninja login chatgpt"], Lines(result.Stdout));
            Assert.Equal(dev, System.Environment.GetEnvironmentVariable("CODEX_HOME"));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("CODEX_HOME", original);
        }
    }

    // ---- Browser detection and the system launcher ------------------------------------------------------------

    [Theory]
    [InlineData(true, false, null, null, null, null, true)]
    [InlineData(true, false, "1.2.3.4 5 6.7.8.9 22", null, null, null, false)]
    [InlineData(true, false, null, "/dev/ttys001", null, null, false)]
    [InlineData(false, true, null, null, ":0", null, true)]
    [InlineData(false, true, null, null, null, "wayland-0", true)]
    [InlineData(false, true, null, null, " ", "", false)]
    [InlineData(false, true, null, null, null, null, false)]
    [InlineData(false, false, null, null, ":0", null, false)]
    public void BrowserAvailability(bool macOS, bool linux, string? sshConnection, string? sshTty, string? display,
        string? wayland, bool expected)
    {
        var variables = new Dictionary<string, string?>
        {
            ["SSH_CONNECTION"] = sshConnection,
            ["SSH_TTY"] = sshTty,
            ["DISPLAY"] = display,
            ["WAYLAND_DISPLAY"] = wayland,
        };

        Assert.Equal(expected, ChatGptLoginEnvironment.BrowserAvailable(name => variables.GetValueOrDefault(name), macOS, linux));
    }

    [Fact]
    public async Task SystemLauncher_PassesTheUrlAsOneArgument_AndReportsAFailingExit()
    {
        string bin = Path.Combine(_root, "bin");
        string record = Path.Combine(_root, "launched.txt");
        string fds = Path.Combine(_root, "launcher-fds.txt");
        // The fake launcher records its argument, and whether its stdin, stdout and stderr are /dev/null, so a browser
        // it starts can never hold a pipe to CodeNinja.
        WriteLauncher(bin, $"printf '%s' \"$1\" > '{record}'\n" +
                           "r=''\nfor fd in 0 1 2; do if [ /dev/fd/$fd -ef /dev/null ]; then r=\"$r$fd:null \"; else r=\"$r$fd:other \"; fi; done\n" +
                           $"printf '%s' \"$r\" > '{fds}'\nexit 0");
        string url = "https://auth.openai.com/oauth/authorize?a=1&b=two words";

        Assert.Null(await new SystemBrowserLauncher().LaunchAsync(url, CancellationToken.None));
        Assert.Equal(url, File.ReadAllText(record));
        Assert.Equal("0:null 1:null 2:null ", File.ReadAllText(fds));

        WriteLauncher(bin, "exit 3");
        string launcher = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        Assert.Equal($"{launcher} exited with code 3", await new SystemBrowserLauncher().LaunchAsync(url, CancellationToken.None));

        // A launcher that is not installed: sh's exec fails with 127.
        File.Delete(Path.Combine(bin, launcher));
        System.Environment.SetEnvironmentVariable("PATH", bin);
        try
        {
            Assert.Equal($"{launcher} exited with code 127", await new SystemBrowserLauncher().LaunchAsync(url, CancellationToken.None));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("PATH", _originalPath);
        }
    }

    [Fact]
    public async Task SystemLauncher_NeverBlocksOnABrowserThatKeepsItsOutputOpen()
    {
        string bin = Path.Combine(_root, "bin");
        // The "browser" outlives the launcher and holds stdout and stderr; a launcher that never exits counts as launched.
        WriteLauncher(bin, "(sleep 3) &\necho opened\nexit 0");
        var started = DateTime.UtcNow;
        Assert.Null(await new SystemBrowserLauncher().LaunchAsync("https://example.invalid/", CancellationToken.None));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));

        WriteLauncher(bin, "sleep 3");
        started = DateTime.UtcNow;
        Assert.Null(await new SystemBrowserLauncher(TimeSpan.FromMilliseconds(300)).LaunchAsync("https://example.invalid/",
            CancellationToken.None));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    private void WriteLauncher(string bin, string body)
    {
        Directory.CreateDirectory(bin);
        foreach (string name in new[] { "open", "xdg-open" })
        {
            string path = Path.Combine(bin, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        System.Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + _originalPath);
    }

    private static bool CanWrite(string folder)
    {
        try
        {
            string probe = Path.Combine(folder, ".probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A browser that answers the sign-in by calling the loopback callback over real HTTP, like the issuer's redirect.
    /// </summary>
    private sealed class FakeBrowser : IBrowserLauncher
    {
        public List<string> Urls { get; } = [];
        public List<(int Status, string Body)> Responses { get; } = [];
        public List<string> Codes { get; } = [];
        public Func<string, Task>? OnLaunch { get; set; }
        public string? LaunchFailure { get; set; }

        public async Task<string?> LaunchAsync(string url, CancellationToken cancellationToken)
        {
            Urls.Add(url);
            if (LaunchFailure is not null) return LaunchFailure;
            if (OnLaunch is not null) await OnLaunch(url);
            return null;
        }

        /// <summary>Calls the authorize URL's redirect URI with <paramref name="query"/> and its state (or a forged one).</summary>
        public async Task DeliverAsync(string authorizeUrl, string query, string? state = null)
        {
            var parameters = HttpUtility.ParseQueryString(new Uri(authorizeUrl).Query);
            string redirect = parameters["redirect_uri"]!;
            foreach (string part in query.Split('&'))
            {
                if (part.StartsWith("code=", StringComparison.Ordinal)) Codes.Add(Uri.UnescapeDataString(part[5..]));
            }

            string url = $"{redirect}?{query}&state={Uri.EscapeDataString(state ?? parameters["state"]!)}";
            Responses.Add(await ChatGptOAuthTests.GetAsync(url));
        }
    }
}
