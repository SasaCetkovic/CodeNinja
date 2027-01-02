using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Cli;

// The REPL serializes reports with session switches and release. No hc process or socket is involved.
internal sealed class HerdrOsc(ITerminal terminal, Func<string, string?>? environment, string? cwd)
{
    private const string _TokenVariable = "OSC7577_TOKEN";
    private const int _MaxFrameBytes = 8192;

    private static readonly Lazy<string?> _inheritedToken = new(() =>
    {
        var token = Environment.GetEnvironmentVariable(_TokenVariable);
        if (token is not null)
        {
            Environment.SetEnvironmentVariable(_TokenVariable, null);
        }

        return token;
    });

    private readonly string? _token = ResumeToken(environment);
    private HerdrState? _state;
    private string? _resumeId;

    // Called at entry, before settings expansion or any subprocess can inherit the per-PTY token.
    public static void CaptureToken() => _ = _inheritedToken.Value;

    private static string? ResumeToken(Func<string, string?>? environment)
    {
        var token = environment is null ? _inheritedToken.Value : environment(_TokenVariable);
        return string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl) ? null : token;
    }

    public bool CanResume => _token is not null;

    public void Report(HerdrState state, HerdrSession? target)
    {
        if (_state != state)
        {
            // OSC 7501 updates the root record. Don't put question text or any other user content on the wire.
            var status = state switch
            {
                HerdrState.Idle => "idle",
                HerdrState.Blocked => "blocked:kind=question",
                _ => "working"
            };
            if (TryWrite($"\u001b]7501;state={status}:app=codeninja\u001b\\"))
            {
                _state = state;
            }
        }

        UpdateResume(target);
    }

    public void Release()
    {
        UpdateResume(null);
        TryWrite("\u001b]7501;state=clear\u001b\\");
    }

    private void UpdateResume(HerdrSession? target)
    {
        if (_token is null || _resumeId == target?.Id)
        {
            return;
        }

        // Herdr 1 replaces the old command with plain codeninja after /clear. Core needs an explicit signed clear instead.
        var argv = target?.Id is null ? null : target.ResumeCommand;
        var frame = ResumeFrame(_token, Environment.ProcessId, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), argv, cwd);
        if (frame is not null && TryWrite(frame))
        {
            _resumeId = target?.Id;
        }
    }

    internal static string? ResumeFrame(
        string token,
        int pid,
        long seconds,
        IReadOnlyList<string>? argv,
        string? cwd = null)
    {
        var action = "clear=1";
        if (argv is not null)
        {
            if (argv.Count is 0 or > 64 || argv.Any(arg => arg.Any(char.IsControl)) ||
                cwd is not null && (!Path.IsPathFullyQualified(cwd) || cwd.Any(char.IsControl)))
            {
                return null;
            }

            action = "argv=" + string.Join(',', argv.Select(Encode));
            if (cwd is not null)
            {
                action += ":cwd=" + Encode(cwd);
            }
        }

        var body = FormattableString.Invariant($"pid={pid}:time={seconds}:{action}");
        // OSC 7577 specifies SHA-256(body + ':' + token), not HMAC. The token itself never goes to the terminal.
        var mac = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body + ":" + token)));
        var frame = $"\u001b]7577;{body}:mac={mac}\u001b\\";

        // Base64 makes the entire frame ASCII, including non-ASCII paths and arguments.
        return frame.Length <= _MaxFrameBytes ? frame : null;

        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    private bool TryWrite(string frame)
    {
        if (terminal.OscWriter is not { } write)
        {
            return false;
        }

        try
        {
            write(frame);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // A disappearing terminal must not interrupt a turn, and writer diagnostics may contain the frame.
            return false;
        }
    }
}
