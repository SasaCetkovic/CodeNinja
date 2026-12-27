using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Mcp;

/// <summary>Exits immediately, leaving proof that the configured command was actually started.</summary>
internal static class McpMarker
{
    public const string Command = "python3";
    public static string[] Args(string path) => ["-c", "import pathlib, sys; pathlib.Path(sys.argv[1]).touch()", path];
}

internal sealed class StdioMcpFixture : IDisposable
{
    public string Root { get; } = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-mcp-stdio-").FullName);
    public string Log => Path.Combine(Root, "wire.jsonl");
    public string Pid => Path.Combine(Root, "pid");
    public string ToolFile => Path.Combine(Root, "tools.json");
    public string Script => Path.Combine(Root, "server.py");
    private string Signal => Path.Combine(Root, "signal");
    private string Release => Path.Combine(Root, "release");
    public StdioMcpFixture(string[]? tools = null, bool failList = false, bool unsupported = false,
        bool currentDiscovery = false, string[][]? pages = null, bool holdList = false, bool malformedSchema = false,
        Dictionary<string, bool>? annotations = null, Dictionary<string, object>? results = null, bool schemaTitles = false)
    {
        File.WriteAllText(ToolFile, JsonSerializer.Serialize(tools ?? ["echo"], TestJson.Options));
        string options = Path.Combine(Root, "options.json");
        File.WriteAllText(options, JsonSerializer.Serialize(new { currentDiscovery, pages, holdList, malformedSchema,
            signal = Signal, release = Release, annotations, results, schemaTitles }, TestJson.Options));
        File.WriteAllText(Script, """
import sys, json, os, time, threading
log, toolfile, pidfile, fail, unsupported, optionsfile = sys.argv[1:]
with open(optionsfile) as f: options=json.load(f)
write_lock=threading.Lock()
def record(data):
    with write_lock:
        with open(log, 'a') as f: f.write(json.dumps(data)+'\n')
def send(data):
    with write_lock: print(json.dumps(dict(jsonrpc='2.0', **data)), flush=True)
def wait_for_release():
    # While the reply is held we cannot see EOF if the test host dies.
    deadline=time.monotonic()+60
    while not os.path.exists(options['release']):
        if time.monotonic() >= deadline: os._exit(1)
        time.sleep(.01)
with open(pidfile+'.tmp', 'w') as f: f.write(str(os.getpid()))
os.replace(pidfile+'.tmp', pidfile)
record(dict(cwd=os.getcwd(), argv=sys.argv, testEnv=os.getenv('CN_MCP_TEST_VALUE')))
print('SECRET_STDERR_MUST_NOT_LEAK', file=sys.stderr, flush=True)
def signals():
    while True:
        if os.path.exists(pidfile+'.stop'): os._exit(1)
        if os.path.exists(options['signal']):
            os.remove(options['signal'])
            send(dict(method='notifications/tools/list_changed'))
            print('POST_START_SECRET_MUST_NOT_LEAK', file=sys.stderr, flush=True)
            record(dict(fixtureEvent='post-startup-list-changed'))
        time.sleep(.01)
threading.Thread(target=signals, daemon=True).start()
for line in sys.stdin:
    message=json.loads(line)
    record(message)
    method=message.get('method')
    if not method: continue
    if 'id' not in message: continue
    rid=message['id']
    if method=='server/discover':
        if options['currentDiscovery']:
            send(dict(id=rid,result=dict(supportedVersions=['2026-07-28'], capabilities=dict(tools=dict(listChanged=True)))))
        else: send(dict(id=rid, error=dict(code=-32601,message='older server')))
    elif method=='initialize':
        send(dict(id=rid,result=dict(protocolVersion='2025-11-25', capabilities=dict(tools=dict(listChanged=True)),serverInfo=dict(name='fixture',version='1'))))
    elif method=='tools/list':
        page=int(message.get('params',{}).get('cursor','0'))
        if options['holdList']: wait_for_release()
        if fail=='True': send(dict(id=rid,error=dict(code=-32603,message='SECRET_ERROR_MUST_NOT_LEAK'))); continue
        if unsupported=='True':
            for n,m in enumerate(['sampling/createMessage','elicitation/create','roots/list']):
                send(dict(id='server-'+str(n),method=m,params={}))
        with open(toolfile) as f: names=json.load(f)
        if options['pages']: names=options['pages'][page]
        tools=[dict(name=n,description='fixture tool',inputSchema=dict(required=['value'],properties=dict(value=dict(type='string')),type='object')) for n in names]
        for tool in tools:
            if options['schemaTitles']: tool['inputSchema']['title']=tool['name']
            if tool['name'] in (options['annotations'] or {}):
                tool['annotations']=dict(readOnlyHint=options['annotations'][tool['name']])
        result=dict(tools=tools)
        if options['pages'] and page+1<len(options['pages']): result['nextCursor']=str(page+1)
        if options['malformedSchema']:
            text=json.dumps(dict(jsonrpc='2.0',id=rid,result=result))
            text=text.replace('"type": "string"', '"type": "string", "type": "number"')
            with write_lock: print(text, flush=True)
        else: send(dict(id=rid,result=result))
    elif method=='tools/call':
        value=message['params']['arguments']['value']
        if value=='die': os._exit(1)
        if value=='protocol-error':
            send(dict(id=rid,error=dict(code=-32602,message='SECRET_REMOTE_ERROR'))); continue
        if value=='slow': wait_for_release()
        result=(options['results'] or {}).get(value,dict(content=[dict(type='text',text=message['params']['name']+':'+value)]))
        send(dict(id=rid,result=result))
    elif method=='ping': send(dict(id=rid,result={}))
    else: send(dict(id=rid,error=dict(code=-32601,message='unknown')))
""");
        Settings = new McpServerSettings(Command: "python3", Args: [Script, Log, ToolFile, Pid, failList.ToString(), unsupported.ToString(), options]);
    }
    public async Task EmitChangedAsync()
    {
        int previous = Messages.Count(m => m.TryGetProperty("fixtureEvent", out _));
        // Publish only after close: the Python thread immediately deletes this file.
        File.WriteAllText(Signal + ".tmp", "signal");
        File.Move(Signal + ".tmp", Signal);
        await McpConnectionsTests.WaitForAsync(() => Messages.Count(m => m.TryGetProperty("fixtureEvent", out _)) > previous);
    }
    public Task WaitForRequestAsync(string method) => McpConnectionsTests.WaitForAsync(() =>
        Messages.Any(m => m.TryGetProperty("method", out var name) && name.GetString() == method));
    public void ReleaseReply() => File.WriteAllText(Release, "");
    public McpServerSettings Settings { get; }
    // Don't deny the server append access, and ignore an incomplete last record while it writes.
    public JsonElement[] Messages => !File.Exists(Log) ? [] : LockedFile.Read(Log).Split('\n').SkipLast(1)
        .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
    public bool Running
    {
        get
        {
            if (!File.Exists(Pid)) return false;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Pid)));
                return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
        }
    }
    // Signal only this fixture's Python server, never kill a potentially recycled PID.
    private void RequestStop() => File.WriteAllText(Pid + ".stop", "");
    public async Task StopAsync()
    {
        RequestStop();
        await McpConnectionsTests.WaitForAsync(() => !Running);
    }
    public void Dispose()
    {
        // Last resort after the tests' own client-shutdown assertions. The server may hold Root as its cwd.
        if (Running)
        {
            RequestStop();
            if (!SpinWait.SpinUntil(() => !Running, TimeSpan.FromSeconds(3)))
                throw new TimeoutException("The MCP fixture did not exit.");
        }
        Directory.Delete(Root, true);
    }
}

internal sealed class HttpMcpFixture : IAsyncDisposable
{
    internal const int BindAttempts = 5;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    public Uri Url { get; }
    public string[] Tools { get; set; } = ["remote"];
    public double DeleteDelay { get; set; }
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HoldList { get; init; }
    public void ReleaseReply() => _release.TrySetResult();
    public Task WaitForRequestAsync(string method) => McpConnectionsTests.WaitForAsync(() =>
    {
        lock (Requests) return Requests.Any(r => r.Message.GetProperty("method").GetString() == method);
    });
    public Dictionary<string, bool> Annotations { get; set; } = [];
    public Dictionary<string, object> Results { get; set; } = [];
    public Dictionary<string, int> CallStatuses { get; set; } = [];
    private int _disposed;
    public bool Deleted { get; private set; }
    public List<(JsonElement Message, string? Header)> Requests { get; } = [];
    /// <param name="nextPort">Yields a candidate port per bind attempt; defaults to a fresh loopback probe.</param>
    public HttpMcpFixture(Func<int>? nextPort = null)
    {
        nextPort ??= ProbeFreePort;
        // A probed port is released before HttpListener binds it, so another process can take it in
        // between. Retry a bounded number of times with a fresh port and a fresh listener.
        for (int attempt = 1; ; attempt++)
        {
            var url = new Uri($"http://127.0.0.1:{nextPort()}/mcp/");
            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(url.ToString());
                listener.Start();
                Url = url;
                _listener = listener;
                break;
            }
            catch (Exception ex)
            {
                listener.Close();
                if (ex is not HttpListenerException || attempt >= BindAttempts) throw;
            }
        }
        _loop = LoopAsync();
    }
    internal static int ProbeFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }
    private async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                await HandleAsync(context);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
    }
    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            if (context.Request.HttpMethod == "DELETE")
            {
                Deleted = true;
                await Task.Delay(TimeSpan.FromSeconds(DeleteDelay), _stop.Token);
                response.StatusCode = 200;
                return;
            }
            if (context.Request.HttpMethod != "POST") { response.StatusCode = 405; return; }
            using var document = await JsonDocument.ParseAsync(context.Request.InputStream);
            var message = document.RootElement.Clone();
            lock (Requests) Requests.Add((message, context.Request.Headers["X-Fixture"]));
            if (!message.TryGetProperty("id", out var id)) { response.StatusCode = 202; return; }
            string method = message.GetProperty("method").GetString()!;
            if (method == "tools/list" && HoldList) await _release.Task.WaitAsync(_stop.Token);
            object? callResult = null;
            if (method == "tools/call")
            {
                string value = message.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString()!;
                if (CallStatuses.TryGetValue(value, out int status))
                {
                    response.StatusCode = status;
                    return;
                }
                if (value == "no-reply")
                {
                    response.ContentType = "application/json";
                    return;
                }
                if (value == "die")
                {
                    _stop.Cancel(); _listener.Close(); return;
                }
                if (value == "slow") await _release.Task.WaitAsync(_stop.Token);
                callResult = value == "protocol-error" ? null : Results.GetValueOrDefault(value) ??
                    new { content = new[] { new { type = "text", text = message.GetProperty("params").GetProperty("name").GetString() + ":" + value } } };
            }
            object envelope = method switch
            {
                "initialize" => new { jsonrpc = "2.0", id, result = (object)new { protocolVersion = "2025-11-25", capabilities = new { tools = new { } }, serverInfo = new { name = "http-fixture", version = "1" } } },
                "tools/call" when callResult is null => new { jsonrpc = "2.0", id, error = new { code = -32602, message = "SECRET_REMOTE_ERROR" } },
                "tools/call" => new { jsonrpc = "2.0", id, result = callResult },
                "tools/list" => new { jsonrpc = "2.0", id, result = (object)new { tools = Tools.Select(n => new { name = n, annotations = Annotations.TryGetValue(n, out bool hint) ? new { readOnlyHint = hint } : null, inputSchema = new { type = "object", properties = new { value = new { type = "string" } }, required = new[] { "value" } } }) } },
                _ => new { jsonrpc = "2.0", id, error = new { code = -32601, message = "unsupported" } }
            };
            if (method == "initialize") response.Headers["Mcp-Session-Id"] = "fixture-session";
            response.ContentType = "application/json";
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, TestJson.Options));
            await response.OutputStream.WriteAsync(bytes, _stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or IOException or ObjectDisposedException) { }
        finally
        {
            // Aborted requests may also fail on close. Don't end the accept loop for a single canceled POST.
            try { response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { }
        }
    }
    public async Task StopAsync()
    {
        _stop.Cancel();
        _listener.Close();
        await _loop;
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _listener.Close();
        await _loop;
        _stop.Dispose();
    }
}
