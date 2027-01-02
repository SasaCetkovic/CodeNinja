using System.Globalization;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrCoreViewersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-hc-viewers-").FullName;
    private string Mode => Path.Combine(_root, "mode");
    private string Log => Path.Combine(_root, "requests");
    private const string Group = "0123456789abcdef0123456789abcdef";
    private TmuxPaneRequest Request => new(Path.Combine(_root, "private-session.1.pane"), "agent-1", true, _root, AgentGroup: Group);
    private JsonElement[] Requests => File.ReadLines(Log).Select(line => JsonElement.Parse(line)).ToArray();
    public void Dispose() => Directory.Delete(_root, true);

    private HerdrCoreViewers Viewers()
    {
        File.WriteAllText(Mode, "live");
        var hc = TestScripts.WriteExecutable(Path.Combine(_root, "hc"), """
            #!/usr/bin/env python3
            import json, sys
            from pathlib import Path
            assert sys.argv[1:] == ['connect']
            root = Path(__file__).parent
            for line in sys.stdin:
                request = json.loads(line)
                p = request['params']
                mode = (root / 'mode').read_text()
                with (root / 'requests').open('a') as log: print(line.rstrip(), file=log)
                assert request['method'] == 'terminal.run'
                feed = Path(p['argv'][-2])
                assert feed.is_file() and feed.stat().st_mode & 0o077 == 0
                if mode == 'lost':
                    print('private diagnostic', file=sys.stderr)
                    sys.exit(1)
                if mode == 'wait':
                    (root / 'waiting').touch()
                    sys.stdin.readline()
                    sys.exit(1)
                record = dict(address='t5' if p['name'].startswith('agent-1-') else 't8', parent=p['parent'], name=p['name'],
                              state='live', keep=p['keep'], notify=not p['no_notify'], rm=p['rm'], die_with_parent=p['die_with_parent'])
                if mode == 'parent': record['parent'] = 't9'
                if mode == 'keep': record['keep'] = True
                if mode == 'remote': record['address'] = 'remote/t5'
                print(json.dumps(dict(jsonrpc='2.0', id=request['id'], result=record)), flush=True)
            """);
        return new HerdrCoreViewers(hc, "t7", ["/a b/dotnet", "/a b/CodeNinja.dll"]);
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task ReadOnlyHelpers_UseOnlyViewerArgv_AndUnlinkOnlyFinishedFeedsOnWake()
    {
        var viewers = Viewers();
        var first = Assert.IsType<TmuxPane>((await viewers.OpenAsync(Request, CancellationToken.None)).Pane);
        var second = Assert.IsType<TmuxPane>((await viewers.OpenAsync(Request with { Title = "agent-2" }, CancellationToken.None)).Pane);
        first.WriteHeader("Agent 1: private description", "private task");
        first.WriteAnswer("private answer");
        first.Finish("Agent 1: completed");
        var output = File.ReadAllText(first.FeedPath);
        Assert.StartsWith("\u001b]7501;state=working:app=codeninja\u001b\\", output);
        Assert.Contains("private task", output);
        Assert.Contains("private answer", output);
        Assert.EndsWith("\u001b]7501;state=idle:app=codeninja\u001b\\", output);

        var wake = Assert.IsType<TmuxPane>((await viewers.OpenAsync(Request, CancellationToken.None)).Pane);
        Assert.NotEqual(first.FeedPath, wake.FeedPath);
        Assert.False(File.Exists(first.FeedPath));
        Assert.True(File.Exists(second.FeedPath));
        Assert.True(File.Exists(wake.FeedPath));
        Assert.Empty(await viewers.CloseAllAsync(CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root, "*.pane"));

        TmuxPane[] panes = [first, second, wake];
        var requests = Requests;
        Assert.Equal(panes.Length, requests.Length);
        for (var i = 0; i < panes.Length; i++)
        {
            Assert.Equal("terminal.run", requests[i].GetProperty("method").GetString());
            var run = requests[i].GetProperty("params");
            Assert.Equal("t7", run.GetProperty("parent").GetString());
            Assert.True(run.GetProperty("no_notify").GetBoolean());
            Assert.True(run.GetProperty("rm").GetBoolean());
            Assert.True(run.GetProperty("die_with_parent").GetBoolean());
            Assert.False(run.GetProperty("keep").GetBoolean());
            Assert.Matches(i == 1 ? "^agent-2-[a-f0-9]{6}$" : "^agent-1-[a-f0-9]{6}$", run.GetProperty("name").GetString()!);
            Assert.Equal(Group + (i == 1 ? ":agent-2" : ":agent-1"), run.GetProperty("labels").GetProperty("codeninja.agent").GetString());
            Assert.Equal("1", run.GetProperty("env").GetProperty("CODENINJA_HERDR_VIEWER").GetString());
            Assert.Equal(["/a b/dotnet", "/a b/CodeNinja.dll", "tmux-pane", panes[i].FeedPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)],
                run.GetProperty("argv").EnumerateArray().Select(arg => arg.GetString()));
            Assert.DoesNotContain("private-session", run.GetRawText());
            Assert.DoesNotContain("private ", run.GetRawText());
        }
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task LostOrMismatchedReply_DeletesFeedWithoutRetryOrKill()
    {
        var viewers = Viewers();
        Assert.Null((await viewers.OpenAsync(Request with { Title = "agent-1: private description" }, CancellationToken.None)).Pane);
        Assert.False(File.Exists(Log));
        foreach (var mode in new[] { "lost", "remote", "keep", "parent" })
        {
            File.WriteAllText(Mode, mode);
            var opening = await viewers.OpenAsync(Request, CancellationToken.None);
            Assert.Null(opening.Pane);
            Assert.DoesNotContain("private", Assert.Single(opening.Failures).Error);
            Assert.Empty(Directory.GetFiles(_root, "*.pane"));
        }
        Assert.Equal(4, Requests.Length);
        Assert.All(Requests, call => Assert.Equal("terminal.run", call.GetProperty("method").GetString()));
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task CancellationWhileWaitingForCore_AlsoUnlinksWithoutKilling()
    {
        var viewers = Viewers();
        File.WriteAllText(Mode, "wait");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var pending = viewers.OpenAsync(Request, canceled.Token);
        while (!File.Exists(Path.Combine(_root, "waiting"))) await Task.Delay(10, limit.Token);
        canceled.Cancel();
        var opening = await pending;
        Assert.Null(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Empty(Directory.GetFiles(_root, "*.pane"));
        Assert.Equal("terminal.run", Assert.Single(Requests).GetProperty("method").GetString());
    }
}
