using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Mcp;

internal sealed class StdioMcpFixture : IDisposable
{
    public string Root { get; } = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-mcp-stdio-").FullName);
    public string Log => Path.Combine(Root, "wire.jsonl");
    public string Pid => Path.Combine(Root, "pid");
    public string ToolFile => Path.Combine(Root, "tools.json");
    public string Script => Path.Combine(Root, "server.py");
    public string Signal => Path.Combine(Root, "signal");
    public StdioMcpFixture(string[]? tools = null, double delay = 0, bool failList = false, bool unsupported = false,
        bool currentDiscovery = false, string[][]? pages = null, double laterPageDelay = 0, bool malformedSchema = false,
        Dictionary<string, bool>? annotations = null, Dictionary<string, object>? results = null, double callDelay = 0, bool schemaTitles = false)
    {
        File.WriteAllText(ToolFile, JsonSerializer.Serialize(tools ?? ["echo"], TestJson.Options));
        string options = Path.Combine(Root, "options.json");
        File.WriteAllText(options, JsonSerializer.Serialize(new { currentDiscovery, pages, laterPageDelay, malformedSchema,
            signal = Signal, annotations, results, callDelay, schemaTitles }, TestJson.Options));
        File.WriteAllText(Script, """
import sys, json, os, time, threading
log, toolfile, pidfile, delay, fail, unsupported, optionsfile = sys.argv[1:]
with open(optionsfile) as f: options=json.load(f)
write_lock=threading.Lock()
def record(data):
    with write_lock:
        with open(log, 'a') as f: f.write(json.dumps(data)+'\n')
def send(data):
    with write_lock: print(json.dumps(dict(jsonrpc='2.0', **data)), flush=True)
with open(pidfile, 'w') as f: f.write(str(os.getpid()))
record(dict(cwd=os.getcwd(), argv=sys.argv, testEnv=os.getenv('CN_MCP_TEST_VALUE')))
print('SECRET_STDERR_MUST_NOT_LEAK', file=sys.stderr, flush=True)
def signals():
    while True:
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
        time.sleep(float(delay))
        send(dict(id=rid,result=dict(protocolVersion='2025-11-25', capabilities=dict(tools=dict(listChanged=True)),serverInfo=dict(name='fixture',version='1'))))
    elif method=='tools/list':
        page=int(message.get('params',{}).get('cursor','0'))
        time.sleep(float(delay) if page==0 else options['laterPageDelay'])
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
        if value=='slow': time.sleep(options['callDelay'])
        result=(options['results'] or {}).get(value,dict(content=[dict(type='text',text=message['params']['name']+':'+value)]))
        send(dict(id=rid,result=result))
    elif method=='ping': send(dict(id=rid,result={}))
    else: send(dict(id=rid,error=dict(code=-32601,message='unknown')))
""");
        Settings = new McpServerSettings(Command: "python3", Args: [Script, Log, ToolFile, Pid,
            delay.ToString(System.Globalization.CultureInfo.InvariantCulture), failList.ToString(), unsupported.ToString(), options]);
    }
    public async Task EmitChangedAsync()
    {
        int previous = Messages.Count(m => m.TryGetProperty("fixtureEvent", out _));
        File.WriteAllText(Signal, "signal");
        await McpConnectionsTests.WaitForAsync(() => Messages.Count(m => m.TryGetProperty("fixtureEvent", out _)) > previous);
    }
    public McpServerSettings Settings { get; }
    public JsonElement[] Messages => !File.Exists(Log) ? [] : File.ReadAllText(Log).Split('\n').SkipLast(1)
        .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
    public bool Running
    {
        get
        {
            if (!File.Exists(Pid)) return false;
            try { return !System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Pid))).HasExited; }
            catch (ArgumentException) { return false; }
        }
    }
    public async Task StopAsync()
    {
        if (Running) System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Pid))).Kill();
        await McpConnectionsTests.WaitForAsync(() => !Running);
    }
    public void Dispose() => Directory.Delete(Root, true);
}

internal sealed class HttpMcpFixture : IAsyncDisposable
{
    internal const int BindAttempts = 5;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    public Uri Url { get; }
    public string[] Tools { get; set; } = ["remote"];
    public double Delay { get; set; }
    public double ListDelay { get; set; }
    public double DeleteDelay { get; set; }
    public double CallDelay { get; set; }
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
            if (method is "initialize" or "tools/list")
                await Task.Delay(TimeSpan.FromSeconds(Delay), _stop.Token);
            if (method == "tools/list") await Task.Delay(TimeSpan.FromSeconds(ListDelay), _stop.Token);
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
                if (value == "slow") await Task.Delay(TimeSpan.FromSeconds(CallDelay), _stop.Token);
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
            try { response.Close(); }
            catch (ObjectDisposedException) { }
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
