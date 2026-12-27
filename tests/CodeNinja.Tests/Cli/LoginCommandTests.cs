using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using CodeNinja.Cli;
using CodeNinja.Tests.Providers.ChatGpt;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>codeninja login chatgpt [--device]</c>, <c>login status</c> and <c>logout chatgpt</c> through
/// <see cref="Program.Main"/> (Story 14.1). Every run isolates <c>HOME</c>, <c>XDG_STATE_HOME</c> and <c>CODEX_HOME</c>
/// to one temp user root (CodeNinja's file is <c>state/codeninja/auth.json</c> and Codex's <c>home/.codex/auth.json</c>
/// under it), replaces the network with recorded exchanges and the browser with a fake that fires the callback over
/// real loopback HTTP, and then scans stdout, stderr and every file under the temp root except CodeNinja's
/// <c>auth.json</c> for every fixture token, code and verifier. The browser launcher itself runs a fake
/// <c>xdg-open</c> on <c>PATH</c>.
/// </summary>
[Collection("SequentialCli")]
public sealed class LoginCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-login-").FullName;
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
    }

    public void Dispose()
    {
        System.Environment.SetEnvironmentVariable("PATH", _originalPath);
        if (!OperatingSystem.IsWindows())
        {
            foreach (string folder in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).Prepend(_root))
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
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
    /// mode unchanged (AC), and, for every <c>login chatgpt</c> that got past the parser, a warning as stderr line 1.
    /// </summary>
    private async Task<ProgramHarness.Result> RunAsync(CancellationToken cancellationToken, string[] args, FileStream? heldLock = null)
    {
        var codexBefore = File.Exists(CodexAuthPath) ? FileSnapshot.Of(CodexAuthPath) : null;

        // Each run's provider reads the environment the test holds at that moment.
        var result = await ProgramHarness.RunAsync(args, userRoot: UserRoot, cancellationToken: cancellationToken,
            configureServices: services => services.AddSingleton(_ => _environment));

        AssertNoSecretLeaked(result, heldLock);
        if (codexBefore is not null) codexBefore.AssertUnchanged(CodexAuthPath);
        else Assert.False(File.Exists(CodexAuthPath));
        if (args is ["login", "chatgpt", ..] && result.ExitCode != 2)
        {
            Assert.StartsWith("warning: ", Lines(result.Stderr)[0], StringComparison.Ordinal);
        }

        return result;
    }

    private static string[] Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

    /// <summary>
    /// AC: no fixture token, code or verifier in stdout, stderr or any file under the root except CodeNinja's
    /// <c>auth.json</c>; seeded Codex tokens appear in Codex's own file only.
    /// </summary>
    private void AssertNoSecretLeaked(ProgramHarness.Result result, FileStream? heldLock)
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
            if (file == heldLock?.Name)
            {
                // The timeout fixture still owns this lock exclusively; check it through that handle.
                Assert.Equal(0, heldLock.Length);
                continue;
            }

            string content = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            var forbidden = file == CodexAuthPath ? fixtureSecrets : allSecrets;
            foreach (string secret in forbidden)
            {
                Assert.False(content.Contains(secret, StringComparison.Ordinal), $"a secret was written to {file}");
            }
        }
    }

    private void AssertCredentialPermissions()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AuthPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(StateFolder));
        }
    }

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
        string url = Assert.Single(_browser.Urls);
        Assert.Contains(url, Lines(result.Stderr)[1], StringComparison.Ordinal);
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
        string challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.Fields["code_verifier"])));
        Assert.Equal(query["code_challenge"], challenge);
        Assert.Equal(200, _browser.Responses[0].Status);

        AssertCredentialPermissions();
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
        Assert.Equal(400, _browser.Responses[0].Status);
        Assert.Equal(200, _browser.Responses[1].Status);
        handler.AssertComplete();
        Assert.True(File.Exists(AuthPath));
    }

    /// <summary>
    /// Every way a sign-in can end without credentials exits 1 and saves nothing. The two Ctrl+C rows cancel the token
    /// handed to <see cref="ProgramHarness.RunAsync"/>, which reaches the action through Main's shutdown token.
    /// </summary>
    [Theory]
    [InlineData("denied", "denied")]
    [InlineData("browser-timeout", "timed out")]
    [InlineData("device-timeout", "timed out")]
    [InlineData("ctrl-c-browser", "canceled")]
    [InlineData("ctrl-c-device", "canceled")]
    [InlineData("exchange-http-failure", "HTTP 500")]
    [InlineData("network-failure", "could not reach")]
    public async Task FailedSignIn_Exits1_AndSavesNothing(string failure, string cause)
    {
        using var cts = new CancellationTokenSource();
        string[] args = ["login", "chatgpt"];
        switch (failure)
        {
            case "denied":
                Use("browser-signin.json");
                _browser.OnLaunch = url => _browser.DeliverAsync(url, "error=access_denied&error_description=The+user+said+no");
                break;
            case "browser-timeout":
                Use("browser-signin.json");
                _environment = _environment with { BrowserTimeout = TimeSpan.FromMilliseconds(300) };
                break;
            case "device-timeout":
                Use("device-timeout.json");
                args = [.. args, "--device"];
                break;
            case "ctrl-c-browser":
                Use("browser-signin.json");
                _browser.OnLaunch = _ =>
                {
                    cts.Cancel();
                    return Task.CompletedTask;
                };
                break;
            case "ctrl-c-device":
                Use("device-timeout.json");
                _environment = _environment with
                {
                    PollDelay = (_, token) =>
                    {
                        cts.Cancel();
                        return Task.Delay(Timeout.Infinite, token);
                    }
                };
                args = [.. args, "--device"];
                break;
            case "exchange-http-failure":
            {
                var handler = Use("token-exchange-failure.json");
                _browser.OnLaunch = url => _browser.DeliverAsync(url, $"code={handler.CallbackCode}");
                break;
            }
            case "network-failure":
                args = [.. args, "--device"];
                break;
        }

        var result = await RunAsync(cts.Token, args);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(cause, Lines(result.Stderr)[^1], StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.False(Directory.Exists(StateFolder));
        switch (failure)
        {
            case "denied":
                Assert.Empty(_handlers[0].Requests);
                break;
            case "device-timeout":
                _handlers[0].AssertComplete();
                Assert.Equal(FakeClock.Start.AddMinutes(15), _clock.GetUtcNow());
                break;
            case "exchange-http-failure":
                _handlers[0].AssertComplete();
                Assert.DoesNotContain("upstream-raw-body-sentinel", result.Stderr, StringComparison.Ordinal);
                break;
        }
    }

    [Fact]
    public async Task FailedCredentialSave_Exits1_AndLeavesNoTempFile()
    {
        var handler = Use("browser-signin.json");
        _browser.OnLaunch = url => _browser.DeliverAsync(url, $"code={handler.CallbackCode}");
        // A folder where the file belongs: the temporary file is written beside it, and replacing the folder fails.
        Directory.CreateDirectory(Path.Combine(AuthPath, "occupied"));

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(1, result.ExitCode);
        handler.AssertComplete();
        Assert.Contains(AuthPath, Lines(result.Stderr)[^1], StringComparison.Ordinal);
        Assert.Equal(["auth.json"], Directory.EnumerateFileSystemEntries(StateFolder).Select(Path.GetFileName));
        Assert.Empty(Directory.EnumerateFiles(StateFolder, ".auth.json.*.tmp"));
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
        Assert.Contains("https://auth.openai.com/codex/device", lines[1], StringComparison.Ordinal);
        Assert.Contains("NINJA-4821", lines[1], StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], _pollDelays);
        Assert.Equal("https://auth.openai.com/deviceauth/callback", handler.Requests[^1].Fields["redirect_uri"]);
        Assert.Equal("fixture-device-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
        AssertCredentialPermissions();
    }

    [Theory]
    [InlineData("no-browser")]
    [InlineData("launch-failure")]
    [InlineData("ports-busy")]
    public async Task UnusableBrowserSignIn_FallsBackToTheDeviceFlow_WithOneLine(string cause)
    {
        var handler = Use("device-signin.json", browserAvailable: cause != "no-browser");
        if (cause == "no-browser" && OperatingSystem.IsWindows())
        {
            // Exercise the real Windows default, with the network and launcher still replaced.
            _environment = _environment with { IsBrowserAvailable = new ChatGptLoginEnvironment().IsBrowserAvailable };
        }
        if (cause == "launch-failure") _browser.LaunchFailure = "xdg-open exited with code 3";
        using var first = new TcpListener(IPAddress.Loopback, _ports[0]);
        using var second = new TcpListener(IPAddress.Loopback, _ports[1]);
        if (cause == "ports-busy")
        {
            first.Start();
            second.Start();
        }

        var result = await RunAsync("login", "chatgpt");

        Assert.Equal(0, result.ExitCode);
        handler.AssertComplete();
        Assert.Equal(cause == "launch-failure" ? 1 : 0, _browser.Urls.Count);
        string[] lines = Lines(result.Stderr);
        Assert.Equal(4, lines.Length); // The warning, the one fallback line, the device code and the result.
        Assert.Contains("NINJA-4821", lines[2], StringComparison.Ordinal);
        Assert.Equal("fixture-device-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
        if (cause == "ports-busy")
        {
            Assert.False(first.Pending());
            Assert.False(second.Pending());
        }
        else
        {
            // The listener (if any) was released.
            first.Start();
        }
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
        Assert.Contains(CodexAuthPath, Lines(result.Stderr).Single(l => !l.StartsWith("warning: ", StringComparison.Ordinal)),
            StringComparison.Ordinal);
        Assert.Equal(0, handler.Count);
        Assert.Empty(_browser.Urls);
        before.AssertUnchanged(CodexAuthPath);
        Assert.Equal(["auth.json"], Directory.EnumerateFileSystemEntries(CodexHome).Select(Path.GetFileName));
        Assert.False(Directory.Exists(StateFolder));
    }

    /// <summary>
    /// A usable own sign-in is reported without network; one close to expiry is refreshed; a revoked one is replaced by a
    /// new sign-in, even with a usable Codex sign-in (the dead own file would keep winning, so reusing Codex would loop).
    /// </summary>
    [Theory]
    [InlineData("usable")]
    [InlineData("near-expiry")]
    [InlineData("revoked")]
    [InlineData("revoked-with-codex")]
    public async Task OwnSignIn_IsReportedOrRefreshed_AndARevokedOneSignsInAgain(string state)
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddMinutes(state == "usable" ? 60 : 2));
        if (state is "usable" or "revoked-with-codex") _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
        var before = FileSnapshot.Of(AuthPath);
        var unreachable = new UnreachableHandler();
        RecordedExchangeHandler? refresh = null, device = null;
        string[] args = ["login", "chatgpt"];
        switch (state)
        {
            case "usable":
                _environment = LoginEnvironment(unreachable);
                break;
            case "near-expiry":
                refresh = Use("refresh.json");
                break;
            default:
                refresh = RecordedExchangeHandler.Load("refresh-revoked.json");
                device = RecordedExchangeHandler.Load("device-signin.json");
                _handlers.AddRange([refresh, device]);
                _environment = LoginEnvironment(new ChainedHandler(refresh, device));
                args = [.. args, "--device"];
                break;
        }

        var result = await RunAsync(args);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(_browser.Urls);
        refresh?.AssertComplete();
        device?.AssertComplete();
        switch (state)
        {
            case "usable":
                Assert.Contains(AuthPath, Lines(result.Stderr)[1], StringComparison.Ordinal);
                Assert.Equal(0, unreachable.Count);
                before.AssertUnchanged(AuthPath);
                break;
            case "near-expiry":
                Assert.Single(refresh!.Requests);
                Assert.Equal("fixture-rotated-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
                AssertCredentialPermissions();
                break;
            default:
                var entry = SavedEntry();
                Assert.Equal(device!.Jwts["access"], entry["accessToken"]!.GetValue<string>());
                Assert.Equal("fixture-device-refresh-token", entry["refreshToken"]!.GetValue<string>());
                break;
        }
    }

    // ---- login status -----------------------------------------------------------------------------------------

    public static TheoryData<string> StatusStates => new()
    {
        "none", "own", "codex", "both", "keyring", "unusable", "own-expired", "codex-expired", "own-unknown-expiry"
    };

    /// <summary>Seeds <paramref name="state"/>; returns the credentials file the status names as the sign-in, or null.</summary>
    private string? Seed(string state)
    {
        switch (state)
        {
            case "own":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
                return AuthPath;
            case "codex":
                _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
                return CodexAuthPath;
            case "both":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
                _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(2));
                return AuthPath;
            case "keyring":
                Directory.CreateDirectory(CodexHome);
                File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");
                return null;
            case "unusable":
                SeededSecrets.WriteCodexFile(CodexHome, "{ broken");
                return null;
            case "own-expired":
                _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(-1));
                return AuthPath;
            case "codex-expired":
                _seeded.WriteCodex(CodexHome, FakeClock.Start.AddHours(-2));
                return CodexAuthPath;
            case "own-unknown-expiry":
                _seeded.WriteOwn(AuthPath, expiresAt: null, email: null);
                return AuthPath;
            default:
                return null;
        }
    }

    private Dictionary<string, FileSnapshot> SnapshotAll() =>
        Directory.EnumerateFiles(UserRoot, "*", SearchOption.AllDirectories).ToDictionary(f => f, FileSnapshot.Of);

    [Theory]
    [MemberData(nameof(StatusStates))]
    public async Task Status_PrintsOneStdoutLine_WithNoNetworkAndNoRefresh(string state)
    {
        string? signIn = Seed(state);
        var handler = new UnreachableHandler();
        _environment = LoginEnvironment(handler);
        var before = SnapshotAll();

        var result = await RunAsync("login", "status");

        Assert.Equal(0, result.ExitCode);
        string line = Assert.Single(Lines(result.Stdout));
        Assert.Equal(signIn is null, line.Contains("not signed in", StringComparison.Ordinal));
        if (signIn is not null) Assert.Contains(signIn, line, StringComparison.Ordinal);
        if (state == "both") Assert.DoesNotContain(CodexAuthPath, line, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.Equal(0, handler.Count);
        Assert.Empty(_browser.Urls);
        foreach (var (path, snapshot) in before) snapshot.AssertUnchanged(path);
        Assert.Equal(before.Keys.Order(), SnapshotAll().Keys.Order());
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
        // Removing CodeNinja's file names it; a usable or expired Codex sign-in is named as the one left in place.
        Assert.Equal(hadOwn, result.Stderr.Contains(AuthPath, StringComparison.Ordinal));
        Assert.Equal(state is "codex" or "both" or "codex-expired", result.Stderr.Contains(CodexAuthPath, StringComparison.Ordinal));
        Assert.Equal(string.Empty, result.Stdout);
        Assert.False(File.Exists(AuthPath));
        AssertLockReleased(hadOwn);
        codexBefore?.AssertUnchanged(CodexAuthPath);
        Assert.Equal(codexFiles, Directory.Exists(CodexHome) ? Directory.EnumerateFileSystemEntries(CodexHome).Order().ToList() : []);
        Assert.Equal(0, handler.Count);
        if (!hadOwn) Assert.False(Directory.Exists(StateFolder));
    }

    private void AssertLockReleased(bool hadOwn)
    {
        string path = AuthPath + ".lock";
        if (OperatingSystem.IsWindows() && hadOwn)
        {
            // FileShare.None prevents unlinking the lock during logout. It must be empty and reusable.
            using var nextOwner = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(0, nextOwner.Length);
        }
        else
        {
            Assert.False(File.Exists(path));
        }
    }

    [Fact]
    public async Task Logout_WaitsForARefreshHoldingTheLock_AndOnTheLockTimeoutDeletesNothing()
    {
        _seeded.WriteOwn(AuthPath, FakeClock.Start.AddHours(1));
        var before = FileSnapshot.Of(AuthPath);

        // A refresh that holds the lock through the whole wait: nothing is deleted, exit 1.
        _environment = _environment with { LogoutLockTimeout = TimeSpan.FromMilliseconds(300) };
        ProgramHarness.Result result;
        using (var held = new FileStream(AuthPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            result = await RunAsync(CancellationToken.None, ["logout", "chatgpt"], held);
        }

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("another CodeNinja process is refreshing", result.Stderr);
        before.AssertUnchanged(AuthPath);
        Assert.True(File.Exists(AuthPath + ".lock"));

        // A refresh that releases the lock during the wait: only then may logout remove the file.
        _environment = _environment with { LogoutLockTimeout = TimeSpan.FromSeconds(30) };
        Task<ProgramHarness.Result> pending;
        bool waited;
        using (new FileStream(AuthPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            pending = RunAsync("logout", "chatgpt");
            waited = !pending.IsCompleted && File.Exists(AuthPath);
        }

        result = await pending;
        Assert.True(waited);
        Assert.Equal(0, result.ExitCode);
        Assert.False(File.Exists(AuthPath));
        AssertLockReleased(hadOwn: true);
    }

    [Fact]
    public async Task Logout_AllowsSigningInAgain_AndRefreshingTheNewCredentials()
    {
        Seed("own");
        Assert.Equal(0, (await RunAsync("logout", "chatgpt")).ExitCode);
        Assert.False(File.Exists(AuthPath));
        Assert.Contains("not signed in", (await RunAsync("login", "status")).Stdout);

        var device = Use("device-signin.json");
        Assert.Equal(0, (await RunAsync("login", "chatgpt", "--device")).ExitCode);
        Assert.Equal("fixture-device-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
        Assert.Contains(AuthPath, (await RunAsync("login", "status")).Stdout);
        device.AssertComplete();

        // The next refresh must acquire the sibling lock and save over the new sign-in, not the old one.
        _clock.Advance(TimeSpan.FromMinutes(57));
        string refreshed = TestJwt.Access(_clock.GetUtcNow().AddHours(1));
        _seeded.Own.Add(refreshed);
        _environment = LoginEnvironment(new StaticHandler(200, $$"""{"access_token":"{{refreshed}}"}"""));
        Assert.Equal(0, (await RunAsync("login", "chatgpt")).ExitCode);
        Assert.Equal(refreshed, SavedEntry()["accessToken"]!.GetValue<string>());
        Assert.Equal("fixture-device-refresh-token", SavedEntry()["refreshToken"]!.GetValue<string>());
    }

    // ---- The system launcher ----------------------------------------------------------------------------------

    // The launcher needs /bin/sh and open or xdg-open. Windows uses the device flow instead.
    [Session.PlatformFact(Session.Needs.Unix)]
    [UnsupportedOSPlatform("windows")]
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

    [UnsupportedOSPlatform("windows")]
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
