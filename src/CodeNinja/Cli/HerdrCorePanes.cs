using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

// Core terminals are independent of Herdr 1/tmux viewers. The existing hook relay, not
// terminal status or screen scraping, still owns turn completion and chat delivery.
internal sealed class HerdrCorePanes(string hc, string parent, IReadOnlyList<string> ownCommand) : IInteractivePanes
{
    private const string Label = "codeninja.runner";
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(15);
    // Core can wait a minute after the last human key, then settle and observe a new turn.
    internal TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(75);
    private readonly ConcurrentDictionary<string, Runner> _runners = new(StringComparer.Ordinal);

    private sealed class Runner(TmuxInteractivePane pane, string label, int pid, HcConnection connection)
    {
        public TmuxInteractivePane Pane { get; } = pane;
        public string Label { get; } = label;
        public int Pid { get; } = pid;
        public HcConnection? Connection { get; set; } = connection;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    public IReadOnlyList<string> OwnCommand => ownCommand;

    internal static string? ResolveHc(string projectRoot, Func<string, string?> resolve)
    {
        try
        {
            if (resolve(OperatingSystem.IsWindows() ? "hc.exe" : "hc") is not { } path || !Path.IsPathFullyQualified(path)) return null;
            var executable = ProjectTrust.Canonical(path, ProjectTrust.Canonical(projectRoot));
            return ExecutableSearch.IsExecutableFile(executable) ? executable : null;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
        {
            return null;
        }
    }

    public async Task<TmuxInteractiveOpening> OpenInteractiveAsync(TmuxInteractiveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        string? folder = null;
        HcConnection? connection = null;
        TmuxInteractivePane? pending = null;
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            opening.CancelAfter(LaunchTimeout);
            opening.Token.ThrowIfCancellationRequested();
            if (!Repl.ValidCoreId(parent) || !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) throw new PlatformNotSupportedException();
            folder = PrivateRuntimeFolder.Create();
            var script = Path.Combine(folder, "run");
            WriteLauncher(request, script);
            var label = Guid.NewGuid().ToString("N");
            var labels = new JsonObject { [Label] = label };
            if (request.AgentTab is { } tab) labels["codeninja.agent"] = tab;
            connection = new HcConnection(hc);
            var result = await connection.CallAsync("terminal.run", new JsonObject
            {
                ["parent"] = parent,
                ["no_notify"] = true,
                ["rm"] = true,
                ["die_with_parent"] = true,
                ["labels"] = labels,
                ["cwd"] = request.WorkingDirectory,
                ["argv"] = new JsonArray("/bin/sh", script)
            }, opening.Token) ?? throw new IOException();

            var address = result.GetProperty("address").GetString();
            if (address is null || !Repl.ValidCoreId(address) || address == parent) throw new JsonException();
            var pane = new TmuxInteractivePane(address);
            var runner = new Runner(pane, label, result.GetProperty("pid").GetInt32(), connection);
            if (runner.Pid <= 0 || Inspect(runner, result) != TmuxPaneState.Alive || !_runners.TryAdd(address, runner)) throw new JsonException();
            pending = pane;
            connection = null; // owned by the registered runner
            opening.Token.ThrowIfCancellationRequested();
            File.WriteAllBytes(script + ".go", Array.Empty<byte>());
            while (!File.Exists(script + ".ready")) await Task.Delay(25, opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            pending = null;
            return new TmuxInteractiveOpening(pane, failures);
        }
        catch (Exception ex) when (ExpectedFailure(ex))
        {
            if (!cancellationToken.IsCancellationRequested) failures.Add(new TmuxFailure("terminal.run", "cannot start a verified Herdr Core terminal"));
            return new TmuxInteractiveOpening(null, failures);
        }
        finally
        {
            connection?.Dispose();
            if (folder is not null) PrivateRuntimeFolder.TryDelete(folder);
            if (pending is not null)
            {
                using var cleanup = new CancellationTokenSource(TmuxProcessRunner.Timeout);
                failures.AddRange(await CloseInteractiveAsync(pending, true, cleanup.Token));
                Forget(pending);
            }
        }
    }

    // Don't run an orphan if the launch reply is lost. No command, title, prompt, or hook
    // token goes into terminal.run. Keep this noninteractive script as process-group leader:
    // Core samples the leader's argv for foreground metadata. Never drop into a prompt.
    private static void WriteLauncher(TmuxInteractiveRequest request, string script)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(request.WorkingDirectory) || request.WorkingDirectory.Contains('\0') ||
            request.Command.Count == 0 || !Path.IsPathFullyQualified(request.Command[0]) || request.Command.Any(arg => arg.Contains('\0')))
            throw new ArgumentException("Invalid runner command or working directory.", nameof(request));

        using var file = new FileStream(script, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        using var writer = new StreamWriter(file);
        writer.WriteLine("""
            set +x
            /bin/rm -f "$0" || exit 1
            n=150
            while [ ! -f "$0.go" ]; do
                [ -d "${0%/*}" ] && [ "$n" -gt 0 ] || exit 1
                n=$((n - 1))
                /bin/sleep 0.1 || exit 1
            done
            : >"$0.ready" || exit 1
            """);
        writer.WriteLine(ShellQuote.Join(request.Command));
        writer.WriteLine("exit $?");
    }

    public Task<TmuxFailure?> PasteAsync(TmuxInteractivePane pane, string buffer, string text, CancellationToken cancellationToken) =>
        SendAsync(pane, text, null, cancellationToken);

    public Task<TmuxFailure?> TypeAsync(TmuxInteractivePane pane, string text, CancellationToken cancellationToken) =>
        SendAsync(pane, text, null, cancellationToken);

    internal async Task<TmuxFailure?> SendAsync(TmuxInteractivePane pane, string text, Func<bool>? ownsTurn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (text.Length > HcConnection.MaxFrame || text.Any(c => char.IsControl(c) && c is not ('\n' or '\t')))
            return new TmuxFailure("terminal.send", "invalid terminal input");

        // Core pastes and submits once. Omit caller to avoid <hc> wrapping and never force a blocked terminal.
        var result = await CheckedAsync(pane, "terminal.send", new JsonObject { ["text"] = text }, cancellationToken);
        if (result.State == TmuxPaneState.Alive) return null;
        if (result.CanceledSend && ownsTurn?.Invoke() == true)
        {
            // Disconnect cancels a queued send. A dispatched request alone isn't evidence
            // the paste reached the runner: only its matching prompt hook can tell us that.
            using var interrupt = new CancellationTokenSource(TmuxProcessRunner.Timeout);
            if (await SendKeysAsync(pane, ["Escape"], interrupt.Token) is { } failure) return failure;
        }
        return new TmuxFailure("terminal.send", "Herdr Core did not acknowledge input to the owned terminal");
    }

    public async Task<TmuxFailure?> SendKeysAsync(TmuxInteractivePane pane, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        // The only supported key is cancellation of a confirmed automatic turn.
        if (keys is not ["Escape"]) return new TmuxFailure("terminal.keys", "unsupported terminal key");
        var result = await CheckedAsync(pane, "terminal.interrupt", new JsonObject { ["timeout"] = 2 }, cancellationToken);
        return result.State is null ? new TmuxFailure("terminal.interrupt", "cannot confirm interruption of the Herdr Core terminal") : null;
    }

    public async Task<string?> CaptureAsync(TmuxInteractivePane pane, CancellationToken cancellationToken) =>
        (await CheckedAsync(pane, "terminal.read", new JsonObject(), cancellationToken)).Text;

    public async Task<TmuxPaneState?> PaneStateAsync(TmuxInteractivePane pane, CancellationToken cancellationToken) =>
        (await CheckedAsync(pane, "terminal.get", new JsonObject(), cancellationToken)).State;

    public async Task<IReadOnlyList<TmuxFailure>> CloseInteractiveAsync(TmuxInteractivePane pane, bool kill, CancellationToken cancellationToken)
    {
        var closed = await CheckedAsync(pane, kill ? "terminal.kill" : null, new JsonObject(), cancellationToken);
        return closed.State == TmuxPaneState.Gone ? [] : [new TmuxFailure("terminal.kill", "cannot verify closure of the Herdr Core terminal")];
    }

    // Called after the child has been released, when no subsequent wake can use this handle.
    internal void Forget(TmuxInteractivePane pane)
    {
        if (_runners.TryGetValue(pane.Id, out var runner) && ReferenceEquals(runner.Pane, pane) &&
            _runners.TryRemove(new KeyValuePair<string, Runner>(pane.Id, runner))) runner.Connection?.Dispose();
    }

    private readonly record struct Observation(TmuxPaneState? State, string? Text = null, bool CanceledSend = false);

    private async Task<Observation> CheckedAsync(TmuxInteractivePane pane, string? method, JsonObject parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (!_runners.TryGetValue(pane.Id, out var runner) || !ReferenceEquals(runner.Pane, pane)) return new(TmuxPaneState.Gone);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(method == "terminal.send" ? SendTimeout : TmuxProcessRunner.Timeout);
        try { await runner.Gate.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) { return default; }

        try
        {
            if (!_runners.TryGetValue(pane.Id, out var current) || current != runner) return new(TmuxPaneState.Gone);
            var result = method is null ? new Observation(TmuxPaneState.Gone) : await ObserveAsync(runner, method, parameters, timeout.Token);
            if (method is null or "terminal.kill" && result.State == TmuxPaneState.Gone) Forget(pane);
            return result;
        }
        catch (Exception ex) when (ExpectedFailure(ex))
        {
            // An internal deadline can expire while Core is protecting an unsent human draft.
            var canceledSend = method == "terminal.send" && cancellationToken.IsCancellationRequested && runner.Connection?.SendDispatched == true;
            runner.Connection?.Dispose();
            runner.Connection = null;
            return new(null, CanceledSend: canceledSend);
        }
        finally
        {
            runner.Gate.Release();
        }
    }

    private async Task<Observation> ObserveAsync(Runner runner, string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        // Ctrl+C at the parent PTY can also terminate its foreground hc connect process.
        // Start fresh before the ownership check; never retry a dispatched stop.
        if (method == "terminal.interrupt")
        {
            runner.Connection?.Dispose();
            runner.Connection = null;
        }
        var core = runner.Connection ??= new HcConnection(hc);
        var record = await core.CallAsync("terminal.get", new JsonObject { ["terminal"] = runner.Pane.Id }, cancellationToken);
        var state = Inspect(runner, record);
        if (state != TmuxPaneState.Alive || method == "terminal.get") return new(state);

        // For programs that report status, have Core check idle again at delivery, after waiting for any human draft.
        var reports = record is { } terminal && terminal.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object;
        if (method == "terminal.send" && reports) parameters["if"] = "idle";
        if (method == "terminal.interrupt" && !reports)
        {
            // Core's interrupt defaults to Ctrl+C without an OSC report. Ask for the
            // runner's literal Escape instead, and check delivery, not a status it never sends.
            method = "terminal.keys";
            parameters = new JsonObject { ["keys"] = new JsonArray("esc") };
        }
        parameters["terminal"] = runner.Pane.Id;
        var reply = await core.CallAsync(method, parameters, cancellationToken);
        if (method == "terminal.kill") return new(Inspect(runner, reply)); // rm can race the kill reply
        if (reply is null) return new(TmuxPaneState.Gone);
        if (method == "terminal.read") return new(TmuxPaneState.Alive, reply.Value.GetProperty("text").GetString());
        if (method == "terminal.interrupt") return reply.Value.GetProperty("outcome").GetString() switch
        {
            "stopped" => new(TmuxPaneState.Alive),
            "exited" => new(TmuxPaneState.Gone),
            _ => default
        };
        return reply.Value.GetProperty("turn").TryGetUInt64(out _) ? new(TmuxPaneState.Alive) : default;
    }

    // Lost ownership or an unreachable server isn't evidence that the conversation ended.
    // Don't allow a chat wake to open a second copy, or send input to a replacement shell.
    private TmuxPaneState? Inspect(Runner runner, JsonElement? record)
    {
        if (record is not { } terminal) return TmuxPaneState.Gone;
        if (terminal.GetProperty("address").GetString() != runner.Pane.Id || terminal.GetProperty("parent").GetString() != parent ||
            terminal.GetProperty("labels").GetProperty(Label).GetString() != runner.Label) return null;

        var state = terminal.GetProperty("state").GetString();
        if (state == "finished") return TmuxPaneState.Gone;
        return state == "live" && terminal.GetProperty("pid").GetInt32() == runner.Pid && !terminal.GetProperty("keep").GetBoolean() &&
               !terminal.GetProperty("notify").GetBoolean() && terminal.GetProperty("rm").GetBoolean() && terminal.GetProperty("die_with_parent").GetBoolean()
            ? TmuxPaneState.Alive : null;
    }

    internal static bool ExpectedFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException
        or ArgumentException or NotSupportedException or JsonException or KeyNotFoundException or FormatException or OperationCanceledException;
}
