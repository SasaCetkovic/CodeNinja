using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Lsp;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Lsp;

/// <summary>
/// A fake language server: an inline python3 script on stdio that logs every message it receives (and its own events) to
/// a jsonl wire log with timestamps. It is configured through an options file it reads again for every request, so a test
/// can change canned results between calls:
/// <list type="bullet">
/// <item><c>capabilities</c>: the server capabilities (default: every provider the tool uses);</item>
/// <item><c>results</c>: method → canned result; <c>contentModified</c>: method → how many requests to answer -32801 first;</item>
/// <item><c>progress</c>: <c>[title, seconds]</c> pairs, each a work-done progress begun at <c>initialized</c>;</item>
/// <item><c>serverRequests</c>: requests the server sends at <c>initialized</c> (their answers land in the log);</item>
/// <item><c>initError</c>, <c>initDelay</c>, <c>exitAtStart</c> (a stderr line, then exit 3), <c>crashOn</c> and <c>hangOn</c> (a method).</item>
/// </list>
/// The project root is a separate temp folder, so the fixture's own files never count as project files.
/// </summary>
internal sealed class FakeLspServer : IDisposable
{
    /// <summary>Readiness delays short enough for tests that do not test readiness.</summary>
    public static readonly LspTimings Fast = new(TimeSpan.FromMilliseconds(50), TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("cn-lsp-fake-").FullName;

    public FakeLspServer(Dictionary<string, object?>? options = null)
    {
        Root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-lsp-root-").FullName);
        SetOptions(options ?? []);
        File.WriteAllText(Script, ScriptText);
    }

    public string Root { get; }
    private string OptionsFile => Path.Combine(_dir, "options.json");
    private string Script => Path.Combine(_dir, "server.py");

    /// <summary>The <c>lsp.servers.go</c> entry that starts this fake.</summary>
    public LspServerSettings ServerSettings => new("python3", [Script, _dir, OptionsFile]);

    /// <summary>Every message the fake received, in order, and its own events (<c>event</c>).</summary>
    // Workspace processes shut down concurrently, so each owns a log. Only a newline commits a row.
    public JsonElement[] Messages => Directory.EnumerateFiles(_dir, "wire-*.jsonl")
        .SelectMany(path => LockedFile.Read(path).Split('\n').SkipLast(1))
        .Select(line => JsonElement.Parse(line)).OrderBy(m => m.GetProperty("t").GetDouble()).ToArray();

    public JsonElement[] Received(string method) =>
        Messages.Where(m => m.TryGetProperty("method", out var name) && name.GetString() == method).ToArray();

    public JsonElement[] Events(string name) =>
        Messages.Where(m => m.TryGetProperty("event", out var e) && e.GetString() == name).ToArray();

    public void SetOptions(Dictionary<string, object?> options)
    {
        options.TryAdd("capabilities", new Dictionary<string, object?>
        {
            ["definitionProvider"] = true, ["implementationProvider"] = true, ["referencesProvider"] = true,
            ["hoverProvider"] = true, ["documentSymbolProvider"] = true, ["workspaceSymbolProvider"] = true,
            ["callHierarchyProvider"] = true
        });
        File.WriteAllText(OptionsFile, JsonSerializer.Serialize(options, TestJson.Options));
    }

    public string PathOf(string relative) => Path.Combine(Root, relative);

    public string Uri(string relative) => LspUri.FromPath(PathOf(relative));

    public string Write(string relative, string text)
    {
        string path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public LspManager Manager(int timeout = 10, LspTimings? timings = null) =>
        new(Root, new LspSettings(new Dictionary<string, LspServerSettings> { ["go"] = ServerSettings }, timeout), timings: timings ?? Fast);

    public static AIFunction Tool(LspManager manager) => new LspTool(manager).Create();

    public static async Task<string> InvokeAsync(AIFunction tool, Dictionary<string, object?> args, CancellationToken cancellationToken = default) =>
        (string)(await tool.InvokeAsync(new AIFunctionArguments(args), cancellationToken))!;

    /// <summary>An LSP location in a project file, 0-based.</summary>
    public Dictionary<string, object?> Location(string relative, int line, int character) => new()
    {
        ["uri"] = Uri(relative),
        ["range"] = Range(line, character, line, character + 1)
    };

    public static Dictionary<string, object?> Range(int line, int character, int endLine, int endCharacter) => new()
    {
        ["start"] = new Dictionary<string, object?> { ["line"] = line, ["character"] = character },
        ["end"] = new Dictionary<string, object?> { ["line"] = endLine, ["character"] = endCharacter }
    };

    public static bool ProcessRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        Directory.Delete(Root, true);
        Directory.Delete(_dir, true);
    }

    private const string ScriptText = """
import sys, json, os, time, threading
logdir, optionsfile = sys.argv[1:3]
log = os.path.join(logdir, 'wire-%d.jsonl' % os.getpid())
def options():
    with open(optionsfile) as f: return json.load(f)
lock = threading.Lock()
out, inp = sys.stdout.buffer, sys.stdin.buffer
def record(data):
    with lock:
        data['t'] = time.time()
        data['pid'] = os.getpid()
        with open(log, 'a') as f: f.write(json.dumps(data) + '\n')
def send(data):
    body = json.dumps(dict(jsonrpc='2.0', **data)).encode()
    with lock:
        out.write(b'Content-Length: %d\r\n\r\n' % len(body)); out.write(body); out.flush()
def read():
    length = None
    while True:
        line = inp.readline()
        if not line: return None
        line = line.strip()
        if not line:
            if length is not None: break
            continue
        k, _, v = line.decode().partition(':')
        if k.strip().lower() == 'content-length': length = int(v)
    if length > 1024 * 1024 and options().get('stallLargeFrame'):
        record(dict(event='stalled-body'))
        time.sleep(30)  # Bound the stall even if the client under test fails to retire us.
    return json.loads(inp.read(length))
record(dict(event='start', cwd=os.getcwd(), args=sys.argv[3:]))
print('fake server starting', file=sys.stderr, flush=True)
if options().get('exitAtStart'):
    print(options()['exitAtStart'], file=sys.stderr, flush=True); sys.exit(3)
next_id = [1000]
def server_request(method, params):
    next_id[0] += 1; send(dict(id=next_id[0], method=method, params=params))
def progress(title, seconds, token):
    server_request('window/workDoneProgress/create', dict(token=token))
    send(dict(method='$/progress', params=dict(token=token, value=dict(kind='begin', title=title))))
    record(dict(event='progress-begin', title=title))
    time.sleep(seconds)
    send(dict(method='$/progress', params=dict(token=token, value=dict(kind='report', message='half'))))
    send(dict(method='$/progress', params=dict(token=token, value=dict(kind='end'))))
    record(dict(event='progress-end', title=title))
modified = {}
while True:
    msg = read()
    if msg is None: break
    record(msg)
    method = msg.get('method')
    if method is None: continue
    o = options()
    if 'id' not in msg:
        if method == 'initialized':
            for i, (title, seconds) in enumerate(o.get('progress') or []):
                threading.Thread(target=progress, args=(title, seconds, 'p%d' % i), daemon=True).start()
            for req in o.get('serverRequests') or []:
                server_request(req['method'], req.get('params'))
        if method == 'textDocument/didOpen' and o.get('javaImport'):
            # Keep reading requests while project import finishes.
            def ready():
                record(dict(event='java-ready'))
                send(dict(method='language/status', params=dict(type='Started', message='Ready')))
            threading.Timer(0.5, ready).start()
        if method == 'exit': sys.exit(0)
        continue
    rid = msg['id']
    if method == 'initialize':
        if o.get('initError'): send(dict(id=rid, error=dict(code=-32603, message=o['initError']))); continue
        time.sleep(o.get('initDelay', 0))
        # Deliver Starting before the response so even a client with no initial delay sees the import.
        if o.get('javaImport'):
            send(dict(method='language/status', params=dict(type='Starting', message='Init...')))
        send(dict(id=rid, result=dict(capabilities=o['capabilities'], serverInfo=dict(name='fake'))))
    elif method == o.get('hangOn'):
        continue
    elif method == 'shutdown':
        send(dict(id=rid, result=None))
    elif method == o.get('crashOn'):
        print('crashing on ' + method, file=sys.stderr, flush=True); os._exit(1)
    elif modified.get(method, 0) < (o.get('contentModified') or {}).get(method, 0):
        modified[method] = modified.get(method, 0) + 1
        send(dict(id=rid, error=dict(code=-32801, message='content modified')))
    elif method in (o.get('results') or {}):
        send(dict(id=rid, result=o['results'][method]))
    else:
        send(dict(id=rid, error=dict(code=-32601, message='unhandled ' + method)))
""";
}

internal static class LspTestWait
{
    /// <summary>Polls <paramref name="predicate" /> until it holds, failing after five seconds.</summary>
    public static async Task ForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(20, timeout.Token);
    }
}
