using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// A tmux for interactive claude children that records every command (with the stdin of <c>load-buffer -</c>) and
/// answers like one: <c>split-window</c> opens <c>%1</c>, <c>%2</c>, …, <c>list-panes</c> lists the open panes as 100 by
/// 60 cells, <c>display-message</c> says whether a pane's process runs (<c>0</c>), is dead (<c>1</c>) or the pane is gone
/// (a failure), <c>capture-pane</c> shows <see cref="Screen"/>, <c>/exit</c> typed into a pane closes it unless
/// <see cref="KeepOnExit"/>, and <c>kill-pane</c> closes one. <see cref="OnCommand"/> sees each command, its input and the
/// pane a split opened, outside the lock.
/// </summary>
internal sealed class ClaudeTmux : ITmuxRunner
{
    private readonly Lock _lock = new();
    private readonly List<string> _open = [];
    private readonly HashSet<string> _dead = new(StringComparer.Ordinal);
    private int _opened;

    public List<(string[] Args, string? Input)> Commands { get; } = [];

    /// <summary>What <c>capture-pane</c> shows for a pane; empty when null.</summary>
    public Func<string, string?>? Screen { get; set; }

    /// <summary>Whether a pane stays open after <c>/exit</c> is typed into it.</summary>
    public bool KeepOnExit { get; set; }

    /// <summary>Replaces the answer to a command when it returns one.</summary>
    public Func<string[], TmuxResult?>? Answer { get; set; }

    public Action<string[], string?, string?>? OnCommand { get; set; }

    public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        Task.FromResult(Run(arguments.ToArray(), null));

    public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, string standardInput, CancellationToken cancellationToken) =>
        Task.FromResult(Run(arguments.ToArray(), standardInput));

    /// <summary>The argument lists of every command of <paramref name="subcommand"/>, in order.</summary>
    public string[][] Named(string subcommand)
    {
        lock (_lock) return Commands.Where(c => c.Args[0] == subcommand).Select(c => c.Args).ToArray();
    }

    /// <summary>The argument lists of every command aimed at <paramref name="pane"/> (<c>-t</c>), in order.</summary>
    public string[][] To(string pane)
    {
        lock (_lock) return Commands.Where(c => Target(c.Args) == pane).Select(c => c.Args).ToArray();
    }

    /// <summary>Whether <paramref name="pane"/> is open.</summary>
    public bool IsOpen(string pane)
    {
        lock (_lock) return _open.Contains(pane);
    }

    /// <summary>The pane's process exits: dead with <paramref name="remain"/>, else the pane is gone.</summary>
    public void Exit(string pane, bool remain = false)
    {
        lock (_lock)
        {
            if (remain) _dead.Add(pane);
            else _open.Remove(pane);
        }
    }

    private TmuxResult Run(string[] args, string? input)
    {
        TmuxResult result;
        string? opened = null;
        lock (_lock)
        {
            Commands.Add((args, input));
            result = Answer?.Invoke(args) ?? Default(args, out opened);
        }

        OnCommand?.Invoke(args, input, opened);
        return result;
    }

    private TmuxResult Default(string[] args, out string? opened)
    {
        opened = null;
        string? target = Target(args);
        switch (args[0])
        {
            case "split-window":
                opened = "%" + ++_opened;
                _open.Add(opened);
                return TmuxResult.Success(opened + " 100\n");
            case "list-panes":
                return TmuxResult.Success(string.Concat(_open.Select(id => id + " 100 60\n")));
            case "display-message":
                return target is not null && _open.Contains(target)
                    ? TmuxResult.Success(_dead.Contains(target) ? "1\n" : "0\n")
                    : TmuxResult.Failure("can't find pane: " + target);
            case "capture-pane":
                return target is not null && _open.Contains(target) ? TmuxResult.Success(Screen?.Invoke(target) ?? "") : TmuxResult.Failure("can't find pane: " + target);
            case "kill-pane":
                if (target is null || !_open.Remove(target)) return TmuxResult.Failure("can't find pane: " + target);
                _dead.Remove(target);
                return TmuxResult.Success();
            case "send-keys" when target is not null && args.Contains("-l") && args[^1] == "/exit" && !KeepOnExit:
                _open.Remove(target);
                return TmuxResult.Success();
            default:
                return TmuxResult.Success();
        }
    }

    private static string? Target(string[] args)
    {
        int t = Array.IndexOf(args, "-t");
        return t >= 0 && t + 1 < args.Length ? args[t + 1] : null;
    }
}

/// <summary>
/// Plays one claude child's Claude Code: sends hook JSON straight to the relay its pane's <c>--settings</c> name, as the
/// hidden <c>claude-relay hook</c> would, and keeps each reply.
/// </summary>
internal sealed class FakeClaude(string socket, string token, string pane)
{
    public string Socket { get; } = socket;
    public string Token { get; } = token;
    public string Pane { get; } = pane;

    public ConcurrentQueue<(string Event, string? Reply)> Replies { get; } = new();

    /// <summary>The claude a split of <paramref name="pane"/> starts: its relay socket and token, read from its hooks.</summary>
    public static FakeClaude From(string[] split, string pane)
    {
        using var settings = JsonDocument.Parse(split[Array.IndexOf(split, "--settings") + 1]);
        string command = settings.RootElement.GetProperty("hooks").GetProperty("Stop")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
        var words = BashReadOnlyCheck.Tokenize(command)!;
        return new FakeClaude(words[words.IndexOf("--socket") + 1], words[words.IndexOf("--token") + 1], pane);
    }

    public async Task<string?> SendAsync(string hookEvent, object? fields = null)
    {
        var hook = new Dictionary<string, object?>
        {
            ["session_id"] = "claude-session", ["transcript_path"] = "/tmp/claude.jsonl", ["cwd"] = "/tmp", ["hook_event_name"] = hookEvent
        };
        if (fields is not null)
        {
            foreach (var property in JsonSerializer.SerializeToElement(fields, TestJson.Options).EnumerateObject())
                hook[property.Name] = property.Value;
        }

        string? reply = await ClaudeRelayCommand.ExchangeAsync(Socket, Token, JsonSerializer.Serialize(hook, TestJson.Options), CancellationToken.None);
        Replies.Enqueue((hookEvent, reply));
        return reply;
    }

    public Task<string?> SessionStart(string source = "startup") => SendAsync("SessionStart", new { source });
    public Task<string?> Prompt(string prompt) => SendAsync("UserPromptSubmit", new { prompt });
    public Task<string?> PostTool(string tool = "Read") => SendAsync("PostToolUse", new { tool_name = tool, tool_input = new { }, tool_response = new { } });
    public Task<string?> Bash(string command) => SendAsync("PreToolUse", new { tool_name = "Bash", tool_input = new { command } });
    public Task<string?> Stop(string message) => SendAsync("Stop", new { stop_hook_active = false, last_assistant_message = message });
    public Task<string?> StopFailure(string error, string message) => SendAsync("StopFailure", new { error, last_assistant_message = message });

    /// <summary>The <c>additionalContext</c> or deny reason of a reply; null for none.</summary>
    public static string? Context(string? reply)
    {
        if (reply is null) return null;
        var output = JsonDocument.Parse(reply).RootElement.GetProperty("hookSpecificOutput");
        return output.TryGetProperty("additionalContext", out var context) ? context.GetString() : output.GetProperty("permissionDecisionReason").GetString();
    }
}

/// <summary>
/// Wires a <see cref="ClaudeTmux"/> to fake claudes: each claude split starts one (<see cref="OnStart"/>, a
/// <c>SessionStart</c> by default), and each paste into its pane runs <see cref="OnPaste"/> with the pasted text and the
/// paste's number (from 1). The steps run on the thread pool; <see cref="Done"/> surfaces their failures.
/// </summary>
internal sealed class ClaudeScript
{
    private readonly Lock _lock = new();
    private readonly List<Task> _tasks = [];
    private readonly List<FakeClaude> _claudes = [];
    private string? _loaded;
    private int _pastes;

    public ClaudeScript()
    {
        Tmux.OnCommand = Handle;
    }

    public ClaudeTmux Tmux { get; } = new();

    public Func<FakeClaude, Task> OnStart { get; set; } = claude => claude.SessionStart();

    public Func<FakeClaude, string, int, Task> OnPaste { get; set; } = async (claude, text, _) =>
    {
        await claude.Prompt(text);
        await claude.Stop("answer");
    };

    /// <summary>Called with each command, after the script's own steps for it.</summary>
    public Action<string[]>? OnCommand { get; set; }

    public FakeClaude[] Claudes
    {
        get { lock (_lock) return _claudes.ToArray(); }
    }

    public Task Done
    {
        get { lock (_lock) return Task.WhenAll(_tasks.ToArray()); }
    }

    private void Handle(string[] args, string? input, string? opened)
    {
        lock (_lock)
        {
            if (args[0] == "split-window" && opened is not null && args.Contains("--settings"))
            {
                var claude = FakeClaude.From(args, opened);
                _claudes.Add(claude);
                _tasks.Add(Task.Run(() => OnStart(claude)));
            }
            else if (args[0] == "load-buffer")
            {
                _loaded = input;
            }
            else if (args[0] == "paste-buffer")
            {
                string target = args[Array.IndexOf(args, "-t") + 1];
                var claude = _claudes.Last(c => c.Pane == target);
                string text = _loaded!;
                int number = ++_pastes;
                _tasks.Add(Task.Run(() => OnPaste(claude, text, number)));
            }
        }

        OnCommand?.Invoke(args);
    }
}

/// <summary>A provider whose <c>respond</c> gets the request number (from 1) and the request; requests are recorded in order.</summary>
internal sealed class ScriptedProvider(Func<int, JsonElement, CancellationToken, Task<string>> respond) : HttpMessageHandler
{
    private readonly List<JsonElement> _requests = [];

    public ScriptedProvider(params string[] rounds) : this(Rounds(rounds))
    {
    }

    public JsonElement[] Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    public static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

    public static string Call(string name, object arguments, string id) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new
        {
            tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } } }
        } } } }, TestJson.Options);

    /// <summary>The content of the tool message answering <paramref name="callId"/> in <paramref name="request"/>.</summary>
    public static string ToolResult(JsonElement request, string callId) => request.GetProperty("messages").EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId)
        .GetProperty("content").GetString()!;

    private static Func<int, JsonElement, CancellationToken, Task<string>> Rounds(string[] rounds)
    {
        var queue = new ConcurrentQueue<string>(rounds);
        return (_, _, _) => Task.FromResult(queue.TryDequeue(out var next) ? next : Text("default answer"));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
        int number;
        lock (_requests)
        {
            _requests.Add(body);
            number = _requests.Count;
        }

        string response = await respond(number, body, cancellationToken);
        return new(HttpStatusCode.OK) { Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
    }
}
