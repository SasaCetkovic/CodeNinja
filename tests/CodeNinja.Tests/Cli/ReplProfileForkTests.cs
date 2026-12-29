using CodeNinja.Cli;
using CodeNinja.Config;

namespace CodeNinja.Tests.Cli;

public sealed class ReplProfileForkTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly string _root = Directory.CreateTempSubdirectory("cn-profile-fork-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("/profile", "second", "Current profile: first", "Current profile: second")]
    [InlineData("/effort", "low", "Current effort: high", "Current effort: low")]
    public async Task OperatorFork_DelaysChangesButNotQueries(string command, string argument, string before, string after)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new ScriptedProvider(async (_, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(Wait, token);
            return ScriptedProvider.Text("side reply");
        });
        var tmux = new InteractiveTmux
        {
            OnCommand = (args, _, _) =>
            {
                int chat = Array.IndexOf(args, "tmux-chat");
                if (chat >= 0) File.AppendAllText(args[chat + 2], "@main status?\n");
            }
        };
        var profile = new Profile("first", Model: "a", Endpoint: "https://example.invalid/v1", ApiKey: "fixture", Effort: "high|low");
        var settings = new Settings(DefaultProfile: profile.Name, Profiles: [profile, profile with { Name = "second", Model = "b" }],
            Jev: new JevSettings(ApiKey: ""), Tmux: new TmuxSettings(true));
        var stdout = new StringWriter();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var terminal = new ConsoleTerminal(TextReader.Null, stdout, new StringWriter(), onExit: _ => { }, width: 200,
            readKey: () => new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true), keyAvailable: () => exit.Task.IsCompleted);
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        await using var repl = await TestRepl.CreateAsync(project, settings, profile, terminal, new ReplOptions
        {
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, wire),
            ProfileName = profile.Name, SessionFolder = Path.Combine(_root, "sessions"),
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "xdg"),
            ResolveExecutable = name => name == "tmux" ? "/usr/bin/tmux" : null, TmuxRunner = tmux,
            TmuxEnvironment = name => name switch { "TMUX" => "/tmp/tmux-1/default,1,0", "TMUX_PANE" => "%0", _ => null }
        });

        // Dispatch directly so we can observe the pending command without timing the prompt loop.
        Task<bool> Dispatch(string line, CancellationToken token = default) =>
            Repl.FindSlashCommand(command)!.RunAsync(repl, new CommandInput(line, line.Split(' '), command), token);

        var running = Task.Run(() => repl.RunAsync());
        try
        {
            await started.Task.WaitAsync(Wait);
            string line = $"{command} {argument}";
            using var cancel = new CancellationTokenSource();
            var canceled = Dispatch(line, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Wait));

            var change = Dispatch(line);
            Assert.False(change.IsCompleted);
            await Dispatch(command).WaitAsync(Wait);
            Assert.Contains(before, stdout.ToString());

            release.SetResult();
            Assert.False(await change.WaitAsync(Wait));
            await Dispatch(command).WaitAsync(Wait);
            Assert.Contains(after, stdout.ToString());
        }
        finally
        {
            release.TrySetResult();
            exit.SetResult();
            await running.WaitAsync(Wait);
        }
    }
}
