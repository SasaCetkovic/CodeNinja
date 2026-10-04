using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Tests.Providers.ChatGpt;

/// <summary>A clock that only moves when a test moves it. Every fixture JWT's <c>exp</c> is relative to <see cref="Start"/>.</summary>
internal sealed class FakeClock : TimeProvider
{
    public static readonly DateTimeOffset Start = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);

    private long _ticks;

    public FakeClock(DateTimeOffset? start = null) => _ticks = (start ?? Start).UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan span) => Interlocked.Add(ref _ticks, span.Ticks);
}

/// <summary>Synthetic, unsigned JWTs whose claims the product reads without verifying a signature.</summary>
internal static class TestJwt
{
    private static int _counter;

    public static string Create(JsonObject claims)
    {
        // A unique id keeps every token distinct, so a secret scan cannot match a different token by accident.
        claims["jti"] ??= $"test-jwt-{Interlocked.Increment(ref _counter)}-{Guid.NewGuid():N}";
        return Encode("""{"alg":"none","typ":"JWT"}""") + "." + Encode(claims.ToJsonString()) + "." +
               Encode("fixture-signature-" + claims["jti"]);
    }

    /// <summary>An access token with <c>exp</c> at <paramref name="expiresAt"/> (no <c>exp</c> when null).</summary>
    public static string Access(DateTimeOffset? expiresAt, string? accountId = null)
    {
        var claims = new JsonObject();
        if (expiresAt is { } exp) claims["exp"] = exp.ToUnixTimeSeconds();
        if (accountId is not null) claims["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = accountId };
        return Create(claims);
    }

    /// <summary>An id token naming the account, email and plan (each left out when null).</summary>
    public static string Id(string? accountId = "acct-test", string? email = "ninja@example.com", string? plan = "plus",
        bool emailInProfileClaim = false)
    {
        var auth = new JsonObject();
        if (accountId is not null) auth["chatgpt_account_id"] = accountId;
        if (plan is not null) auth["chatgpt_plan_type"] = plan;
        var claims = new JsonObject { ["exp"] = FakeClock.Start.AddHours(1).ToUnixTimeSeconds(), ["https://api.openai.com/auth"] = auth };
        if (email is not null)
        {
            if (emailInProfileClaim) claims["https://api.openai.com/profile"] = new JsonObject { ["email"] = email };
            else claims["email"] = email;
        }

        return Create(claims);
    }

    private static string Encode(string text) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
}

/// <summary>Seeds credential files the way CodeNinja and the Codex CLI write them, and remembers every secret.</summary>
internal sealed class SeededSecrets
{
    /// <summary>The tokens of every seeded file.</summary>
    public IEnumerable<string> All => Own.Concat(Codex);

    /// <summary>The tokens seeded into CodeNinja's own <c>auth.json</c>.</summary>
    public List<string> Own { get; } = [];

    /// <summary>The tokens (and API key) seeded into Codex files; they belong in the Codex file and nowhere else.</summary>
    public List<string> Codex { get; } = [];

    /// <summary>Writes CodeNinja's own <c>auth.json</c> (refresh token <c>fixture-old-refresh-token</c>).</summary>
    public ChatGptCredentials WriteOwn(string authPath, DateTimeOffset? expiresAt, DateTimeOffset? lastRefresh = null,
        string? email = "ninja@example.com", string? plan = "plus")
    {
        var credentials = new ChatGptCredentials(TestJwt.Id("acct-own", email, plan), TestJwt.Access(expiresAt),
            "fixture-old-refresh-token", "acct-own", expiresAt, lastRefresh ?? FakeClock.Start.AddDays(-1));
        new ChatGptCredentialStore(authPath).Save(credentials);
        Own.AddRange([credentials.IdToken, credentials.AccessToken, credentials.RefreshToken]);
        return credentials;
    }

    /// <summary>Writes a Codex CLI <c>auth.json</c> with a ChatGPT sign-in and returns its access token.</summary>
    public string WriteCodex(string codexHome, DateTimeOffset? accessExpiresAt, string? authMode = "chatgpt",
        string? accountId = "acct-codex", string? email = "codex@example.com", bool apiKey = false)
    {
        string access = TestJwt.Access(accessExpiresAt);
        string id = TestJwt.Id("acct-codex-claim", email, "team");
        string refresh = "codex-refresh-" + Guid.NewGuid().ToString("N");
        var tokens = new JsonObject { ["id_token"] = id, ["access_token"] = access, ["refresh_token"] = refresh };
        if (accountId is not null) tokens["account_id"] = accountId;
        var root = new JsonObject
        {
            ["OPENAI_API_KEY"] = apiKey ? "sk-codex-api-key-sentinel" : null,
            ["tokens"] = tokens,
            ["last_refresh"] = "2026-10-03T12:00:00.000000Z",
        };
        if (authMode is not null) root["auth_mode"] = authMode;
        WriteCodexFile(codexHome, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Codex.AddRange([access, id, refresh]);
        if (apiKey) Codex.Add("sk-codex-api-key-sentinel");
        return access;
    }

    public static string WriteCodexFile(string codexHome, string content)
    {
        Directory.CreateDirectory(codexHome);
        string path = Path.Combine(codexHome, "auth.json");
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        // A last-write time in the past, so a rewrite within the same second would still show.
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 3, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

/// <summary>The bytes, last-write time and mode of a file, to prove nothing changed it.</summary>
internal sealed record FileSnapshot(byte[] Bytes, DateTime LastWriteUtc, UnixFileMode Mode)
{
    public static FileSnapshot Of(string path) => new(File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path),
        OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(path));

    public void AssertUnchanged(string path)
    {
        Assert.True(File.Exists(path), $"{path} was removed");
        var now = Of(path);
        Assert.Equal(Bytes, now.Bytes);
        Assert.Equal(LastWriteUtc, now.LastWriteUtc);
        Assert.Equal(Mode, now.Mode);
    }
}

/// <summary>One request the handler received, with its fields parsed from the form or JSON body.</summary>
internal sealed record RecordedRequest(string Method, Uri Uri, string? ContentType, IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// Plays a recorded exchange fixture (<c>Fixtures/*.json</c>) back as an <see cref="HttpMessageHandler"/>. Each request
/// must match the next scripted one: method, path, content type and exactly the listed fields (<c>&lt;any&gt;</c>
/// accepts any non-empty value). <c>{{jwt:name}}</c> in a response body becomes a synthetic JWT built from the
/// fixture's <c>jwts</c>, whose <c>exp</c> is seconds after <see cref="FakeClock.Start"/>. A <c>repeatForever</c>
/// exchange answers every further matching request. Anything unexpected is recorded in <see cref="Failures"/> and
/// answered with 599. Only <c>auth.openai.com</c> requests are accepted, and none leaves the process.
/// </summary>
internal sealed class RecordedExchangeHandler : HttpMessageHandler
{
    private const string AnyValue = "<any>";
    private static readonly string[] SecretFields =
        ["id_token", "access_token", "refresh_token", "authorization_code", "code_verifier", "code", "device_auth_id"];

    private readonly List<Exchange> _exchanges;
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);
    private int _next;

    private RecordedExchangeHandler(string name, JsonObject fixture)
    {
        Name = name;
        var jwts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (fixture["jwts"] is JsonObject jwtSpecs)
        {
            foreach (var (key, value) in jwtSpecs)
            {
                var claims = (JsonObject)value!.DeepClone();
                claims["exp"] = FakeClock.Start.AddSeconds(claims["exp"]!.GetValue<double>()).ToUnixTimeSeconds();
                claims["jti"] = $"{name}-{key}";
                jwts[key] = TestJwt.Create(claims);
            }
        }

        Jwts = jwts;
        CallbackCode = fixture["callback"]?["code"]?.GetValue<string>();
        if (CallbackCode is not null) _secrets.Add(CallbackCode);
        foreach (string jwt in jwts.Values) _secrets.Add(jwt);

        _exchanges = [];
        foreach (var node in fixture["exchanges"]!.AsArray())
        {
            var request = node!["request"]!;
            var response = node["response"]!;
            var fields = request["fields"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
            string? bodyText = response["bodyText"]?.GetValue<string>();
            if (response["body"] is JsonObject body)
            {
                var expanded = (JsonObject)Expand(body.DeepClone(), jwts)!;
                foreach (string field in SecretFields)
                {
                    if (expanded[field] is JsonValue secret && secret.TryGetValue(out string? text)) _secrets.Add(text);
                }

                bodyText = expanded.ToJsonString();
            }

            foreach (var (field, value) in fields)
            {
                if (SecretFields.Contains(field) && value != AnyValue) _secrets.Add(value);
            }

            _exchanges.Add(new Exchange(
                request["method"]!.GetValue<string>(),
                request["path"]!.GetValue<string>(),
                request["contentType"]!.GetValue<string>(),
                fields,
                response["status"]!.GetValue<int>(),
                bodyText ?? string.Empty,
                TimeSpan.FromMilliseconds(response["delayMs"]?.GetValue<int>() ?? 0),
                node["repeatForever"]?.GetValue<bool>() ?? false));
        }
    }

    public string Name { get; }

    /// <summary>The fixture's JWTs by name, as the handler returns them.</summary>
    public IReadOnlyDictionary<string, string> Jwts { get; }

    /// <summary>The authorization code a fake browser should deliver to the callback, when the fixture names one.</summary>
    public string? CallbackCode { get; }

    public List<RecordedRequest> Requests { get; } = [];

    public List<string> Failures { get; } = [];

    /// <summary>
    /// Every token, code and verifier of the exchange: fixture values, generated JWTs and every secret field a request
    /// carried (such as the verifier the client generated).
    /// </summary>
    public IReadOnlyCollection<string> Secrets
    {
        get
        {
            lock (_secrets) return _secrets.ToList();
        }
    }

    public static RecordedExchangeHandler Load(string fixtureName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Providers", "ChatGpt", "Fixtures", fixtureName);
        return new RecordedExchangeHandler(Path.GetFileNameWithoutExtension(fixtureName),
            JsonNode.Parse(File.ReadAllText(path))!.AsObject());
    }

    /// <summary>Whether a scripted exchange has not run yet.</summary>
    public bool HasPending
    {
        get
        {
            lock (_secrets) return _next < _exchanges.Count;
        }
    }

    /// <summary>Asserts that every scripted exchange ran and nothing unexpected arrived.</summary>
    public void AssertComplete()
    {
        Assert.Empty(Failures);
        int required = _exchanges.Count(e => !e.RepeatForever);
        Assert.True(_next >= required, $"{Name}: only {_next} of {required} scripted requests arrived");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        string? contentType = request.Content?.Headers.ContentType?.MediaType;
        var fields = ParseFields(contentType, body);
        var recorded = new RecordedRequest(request.Method.Method, request.RequestUri!, contentType, fields);

        Exchange? exchange;
        lock (_secrets)
        {
            Requests.Add(recorded);
            foreach (string field in SecretFields)
            {
                if (fields.TryGetValue(field, out string? value) && value.Length > 0) _secrets.Add(value);
            }

            exchange = Match(recorded);
        }

        if (exchange is null)
        {
            return new HttpResponseMessage((HttpStatusCode)599) { Content = new StringContent("unexpected request") };
        }

        if (exchange.Delay > TimeSpan.Zero) await Task.Delay(exchange.Delay, cancellationToken);
        return new HttpResponseMessage((HttpStatusCode)exchange.Status)
        {
            Content = new StringContent(exchange.Body, Encoding.UTF8, "application/json")
        };
    }

    private Exchange? Match(RecordedRequest request)
    {
        if (request.Uri.Scheme != "https" || request.Uri.Host != "auth.openai.com")
        {
            Failures.Add($"{Name}: request to an unexpected host {request.Uri}");
            return null;
        }

        if (_next >= _exchanges.Count)
        {
            if (_exchanges.Count > 0 && _exchanges[^1].RepeatForever && Problems(_exchanges[^1], request) is null)
            {
                return _exchanges[^1];
            }

            Failures.Add($"{Name}: unexpected extra request {request.Method} {request.Uri.AbsolutePath}");
            return null;
        }

        var exchange = _exchanges[_next];
        if (Problems(exchange, request) is { } problem)
        {
            Failures.Add($"{Name}: request {_next + 1}: {problem}");
            return null;
        }

        if (!exchange.RepeatForever) _next++;
        else _next = Math.Max(_next, _exchanges.Count);
        return exchange;
    }

    private static string? Problems(Exchange expected, RecordedRequest actual)
    {
        if (actual.Method != expected.Method) return $"method {actual.Method}, expected {expected.Method}";
        if (actual.Uri.AbsolutePath != expected.Path) return $"path {actual.Uri.AbsolutePath}, expected {expected.Path}";
        if (!string.IsNullOrEmpty(actual.Uri.Query)) return $"unexpected query {actual.Uri.Query}";
        if (actual.ContentType != expected.ContentType) return $"content type {actual.ContentType}, expected {expected.ContentType}";
        var expectedNames = expected.Fields.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        var actualNames = actual.Fields.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (!expectedNames.SequenceEqual(actualNames))
        {
            return $"fields [{string.Join(", ", actualNames)}], expected [{string.Join(", ", expectedNames)}]";
        }

        foreach (var (name, value) in expected.Fields)
        {
            string got = actual.Fields[name];
            if (value == AnyValue ? got.Length == 0 : got != value) return $"field {name} has an unexpected value";
        }

        return null;
    }

    private static Dictionary<string, string> ParseFields(string? contentType, string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (contentType == "application/x-www-form-urlencoded")
        {
            foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                fields[WebUtility.UrlDecode(pair[..equals])] = WebUtility.UrlDecode(pair[(equals + 1)..]);
            }
        }
        else if (contentType == "application/json" && body.Length > 0)
        {
            foreach (var property in JsonDocument.Parse(body).RootElement.EnumerateObject())
            {
                fields[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()!
                    : property.Value.GetRawText();
            }
        }

        return fields;
    }

    private static JsonNode? Expand(JsonNode? node, IReadOnlyDictionary<string, string> jwts)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(p => p.Key).ToList()) obj[key] = Expand(obj[key]?.DeepClone(), jwts);
                return obj;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++) array[i] = Expand(array[i]?.DeepClone(), jwts);
                return array;
            case JsonValue value when value.TryGetValue(out string? text) && text.StartsWith("{{jwt:", StringComparison.Ordinal):
                return JsonValue.Create(jwts[text[6..^2]]);
            default:
                return node;
        }
    }

    private sealed record Exchange(
        string Method,
        string Path,
        string ContentType,
        IReadOnlyDictionary<string, string> Fields,
        int Status,
        string Body,
        TimeSpan Delay,
        bool RepeatForever);
}

/// <summary>A transport that fails every request as if the network were down, and counts them.</summary>
internal sealed class UnreachableHandler : HttpMessageHandler
{
    private int _count;

    public int Count => _count;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _count);
        throw new HttpRequestException("Connection refused (auth.openai.com:443)");
    }
}

/// <summary>A transport that never answers: each request waits until it is cancelled (by HttpClient.Timeout, say).</summary>
internal sealed class HangingHandler : HttpMessageHandler
{
    private int _count;

    public int Count => _count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _count);
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }
}

/// <summary>A transport that answers every request with one status and body.</summary>
internal sealed class StaticHandler(int status, string body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
}

/// <summary>Plays several recorded fixtures one after another: each request goes to the first one with a pending exchange.</summary>
internal sealed class ChainedHandler(params RecordedExchangeHandler[] handlers) : HttpMessageHandler
{
    public IReadOnlyList<RecordedExchangeHandler> Handlers { get; } = handlers;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var target = Handlers.FirstOrDefault(h => h.HasPending) ?? Handlers[^1];
        using var invoker = new HttpMessageInvoker(target, disposeHandler: false);
        return await invoker.SendAsync(request, cancellationToken);
    }
}
