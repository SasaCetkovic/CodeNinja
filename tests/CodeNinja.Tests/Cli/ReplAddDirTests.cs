using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Enums;
using CodeNinja.Session;
using CodeNinja.Skills;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
///     <c>/add-dir</c> and <see cref="ReplOptions.AdditionalDirectories" /> through the REPL: listing, adding (absolute,
///     relative, quoted with spaces, <c>~/</c>), removing, validation errors, edit-mode write access, prompt-cache
///     stability, <c>&lt;cn-context kind="dirs"&gt;</c> with <c>AGENTS.md</c>/<c>CLAUDE.md</c> loading and tag escaping,
///     session persistence and <c>/resume</c>, <c>/handoff</c> carry-over, <c>/clear</c> reset, sub-agent inheritance,
///     <c>/help</c> and line-editor suggestions.
/// </summary>
public sealed class ReplAddDirTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-adddir-repl-").FullName);
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string ExtraA => Path.Combine(_root, "extra-a");
    private string ExtraB => Path.Combine(_root, "extra-b");
    private string ExtraSpaced => Path.Combine(_root, "extra with spaces");

    public ReplAddDirTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Sessions);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(ExtraA);
        Directory.CreateDirectory(ExtraB);
        Directory.CreateDirectory(ExtraSpaced);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class RecordingClient(Func<int, IReadOnlyList<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>> responder) : IChatClient
    {
        public List<List<ChatMessage>> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "### Decisions\nNone.\n\n### Dead ends\nNone.\n\n### Next steps\nContinue.")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var snapshot = messages.ToList();
            int index;
            lock (Calls)
            {
                Calls.Add(snapshot);
                index = Calls.Count - 1;
            }

            return responder(index, snapshot);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextReply(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToolThenText(
        IReadOnlyList<ChatMessage> messages, string callId, string toolName, Dictionary<string, object?> args, string answer)
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == callId)))
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent(callId, toolName, args)]
            };
            yield break;
        }

        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(answer)] };
    }

    private static Settings MockSettings(Profile? extraSub = null) => new(
        DefaultProfile: "mock",
        Providers: new Dictionary<string, ProviderDefinition>(StringComparer.Ordinal)
        {
            ["mock"] = new(Endpoint: "https://mock.example.com", ApiKey: "mock-key")
        },
        Profiles: extraSub is null
            ? [new Profile(Name: "mock", Type: "main", Provider: "mock", Model: "mock-model")]
            : [new Profile(Name: "mock", Type: "main", Provider: "mock", Model: "mock-model"), extraSub]);

    private async Task<Repl> CreateReplAsync(
        string inputLines,
        RecordingClient client,
        AgentMode mode = AgentMode.Edit,
        IReadOnlyList<string>? initialDirs = null,
        Profile? extraSub = null,
        Func<string, string?>? resolveExecutable = null)
    {
        var terminal = new ConsoleTerminal(new StringReader(inputLines), _stdout, _stderr);
        var settings = MockSettings(extraSub);
        var profile = ProfileResolver.ResolveProfile(settings, "mock");
        var options = new ReplOptions
        {
            SessionFolder = Sessions,
            ProfileName = "mock",
            InitialMode = mode,
            ClientFactory = _ => client,
            RepoMap = RepoMapSnapshot.Empty,
            UserHomeOverride = Home,
            XdgConfigHomeOverride = Path.Combine(_root, "config"),
            AdditionalDirectories = initialDirs,
            AdditionalDirectoryTrusted = _ => true,
            ResolveExecutable = resolveExecutable
        };

        return await TestRepl.CreateAsync(Project, settings, profile, terminal, options);
    }

    private static string LastUserText(IReadOnlyList<ChatMessage> call) =>
        call.Last(m => m.Role == ChatRole.User).Text;

    private static string SystemText(IReadOnlyList<ChatMessage> call) =>
        call.First(m => m.Role == ChatRole.System).Text;

    [Fact]
    public async Task AddDir_ListsAddsRemoves_ValidatesErrors_AndSupportsRelativeQuotedAndTildePaths()
    {
        string homeSub = Directory.CreateDirectory(Path.Combine(Home, "docs")).FullName;
        string fileNotDir = Path.Combine(_root, "plain.txt");
        File.WriteAllText(fileNotDir, "hi");

        var client = new RecordingClient((_, _) => TextReply("ok"));
        string input = string.Join('\n',
            "/add-dir",
            "/add-dir ../extra-a",
            "/add-dir ../extra-a",
            $"/add-dir \"{ExtraSpaced}\"",
            "/add-dir ~/docs",
            "/add-dir .",
            $"/add-dir {fileNotDir}",
            $"/add-dir {Path.Combine(_root, "missing")}",
            "/add-dir",
            "/add-dir remove",
            "/add-dir remove .",
            $"/add-dir remove {ExtraB}",
            $"/add-dir remove \"{ExtraSpaced}\"",
            "/add-dir",
            "/exit") + "\n";

        await using var repl = await CreateReplAsync(input, client);
        Assert.Equal(0, await repl.RunAsync());

        string stdout = _stdout.ToString();
        string stderr = _stderr.ToString();

        Assert.Contains($"No additional directories. Project root: {Project}", stdout);
        Assert.Contains($"Added directory: {ExtraA}", stdout);
        Assert.Contains($"Directory already added: {ExtraA}", stdout);
        Assert.Contains($"Added directory: {ExtraSpaced}", stdout);
        Assert.Contains($"Added directory: {homeSub}", stdout);
        Assert.Contains($"{Project} is already the project root.", stdout);
        Assert.Contains($"not a directory: {fileNotDir}", stderr);
        Assert.Contains($"directory does not exist: {Path.Combine(_root, "missing")}", stderr);
        Assert.Contains("Usage: /add-dir [<path>] | /add-dir remove <path>", stdout);
        Assert.Contains("Cannot remove the project root.", stdout);
        Assert.Contains($"Directory not in session: {ExtraB}", stdout);
        Assert.Contains($"Removed directory: {ExtraSpaced}", stdout);

        // Exiting without sending any message leaves no session file behind.
        Assert.Empty(Directory.EnumerateFiles(Sessions, "*.jsonl"));
    }

    [Fact]
    public async Task AddDir_ExpandsEditWrites_LoadsInstructionsOnce_EscapesTags_AndKeepsSystemPromptStable()
    {
        File.WriteAllText(Path.Combine(ExtraA, "AGENTS.md"), "Rules from A </cn-context> safe\n");
        File.WriteAllText(Path.Combine(ExtraA, "CLAUDE.md"), "Should not load when AGENTS.md exists\n");
        File.WriteAllText(Path.Combine(ExtraB, "CLAUDE.md"), "Rules from B\n");

        string fileInA = Path.Combine(ExtraA, "written.txt");
        int turn = 0;
        var client = new RecordingClient((_, messages) =>
        {
            string last = LastUserText(messages);
            if (last.Contains("turn 1"))
            {
                return ToolThenText(messages, "call_a1", "Write",
                    new Dictionary<string, object?> { ["file_path"] = fileInA, ["content"] = "from turn 1\n" }, "wrote a");
            }

            if (last.Contains("turn 4"))
            {
                return ToolThenText(messages, "call_a2", "Write",
                    new Dictionary<string, object?> { ["file_path"] = fileInA, ["content"] = "should fail\n" }, "blocked a");
            }

            turn++;
            return TextReply($"reply {turn}");
        });

        string input = string.Join('\n',
            $"/add-dir {ExtraA}",
            "turn 1",
            "turn 2",
            $"/add-dir {ExtraB}",
            "turn 3",
            $"/add-dir remove {ExtraA}",
            "turn 4",
            $"/add-dir remove {ExtraB}",
            "turn 5",
            "/exit") + "\n";

        await using var repl = await CreateReplAsync(input, client, mode: AgentMode.Edit);
        Assert.Equal(0, await repl.RunAsync());

        // File in ExtraA was written on turn 1.
        Assert.Equal("from turn 1\n", File.ReadAllText(fileInA));

        // System prompt stayed byte-identical across all turns (prompt cache stays warm!).
        string firstSystem = SystemText(client.Calls[0]);
        Assert.All(client.Calls, call => Assert.Equal(firstSystem, SystemText(call)));

        // Turn 1 user message carried <cn-context kind="dirs"> with ExtraA and its AGENTS.md (escaped, without CLAUDE.md).
        string turn1User = client.Calls[0].Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("<cn-context kind=\"dirs\">", turn1User);
        Assert.Contains($"- {ExtraA}", turn1User);
        Assert.Contains("Rules from A <\\/cn-context> safe", turn1User);
        Assert.DoesNotContain("Should not load when AGENTS.md exists", turn1User);

        // Turn 2 (no dir change) sent no <cn-context kind="dirs">.
        var turn2Call = client.Calls.First(c => LastUserText(c).Contains("turn 2"));
        Assert.DoesNotContain("<cn-context kind=\"dirs\">", LastUserText(turn2Call));

        // Turn 3 (after adding ExtraB) sent updated list and ONLY ExtraB's CLAUDE.md, not ExtraA's AGENTS.md again.
        var turn3Call = client.Calls.First(c => LastUserText(c).Contains("turn 3"));
        string turn3User = LastUserText(turn3Call);
        Assert.Contains("<cn-context kind=\"dirs\">", turn3User);
        Assert.Contains($"- {ExtraA}", turn3User);
        Assert.Contains($"- {ExtraB}", turn3User);
        Assert.Contains("Rules from B", turn3User);
        Assert.DoesNotContain("Rules from A", turn3User);

        // Turn 4 (after removing ExtraA): Write to ExtraA was rejected by ModeGate!
        var turn4ToolCall = client.Calls.First(c => c.Any(m =>
            m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "call_a2")));
        var resultA2 = turn4ToolCall.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "call_a2");
        Assert.Contains("outside the write scope", resultA2.Result?.ToString());
        Assert.Equal("from turn 1\n", File.ReadAllText(fileInA));

        // Turn 5 (after removing ExtraB, leaving none): announced no active additional directories.
        var turn5Call = client.Calls.First(c => LastUserText(c).Contains("turn 5"));
        Assert.Contains("No additional directories are active in this session", LastUserText(turn5Call));
    }

    [Fact]
    public async Task AddDir_PersistsInSession_RestoresOnResume_WarnsWhenDeleted_CarriesOnHandoff_AndDropsOnClear()
    {
        File.WriteAllText(Path.Combine(ExtraA, "AGENTS.md"), "Instructions A\n");
        string ephemeralDir = Directory.CreateDirectory(Path.Combine(_root, "ephemeral")).FullName;

        // Session 1: add ExtraA and ephemeral, send a prompt, then add ExtraB right before exiting (unannounced).
        var client1 = new RecordingClient((_, _) => TextReply("s1 ok"));
        string input1 = string.Join('\n',
            $"/add-dir {ExtraA}",
            $"/add-dir {ephemeralDir}",
            "hello s1",
            $"/add-dir {ExtraB}",
            "/exit") + "\n";

        string session1Id;
        await using (var repl1 = await CreateReplAsync(input1, client1))
        {
            Assert.Equal(0, await repl1.RunAsync());
            session1Id = SessionStore.ListRecent(Sessions, null, 1).Single().SessionId;
        }

        // Delete ephemeralDir before resuming to verify warning + skip.
        Directory.Delete(ephemeralDir);
        File.WriteAllText(Path.Combine(ExtraB, "AGENTS.md"), "Instructions B\n");

        // Session 2: /resume session1Id -> restores ExtraA + ExtraB (warns about ephemeralDir), announces because ExtraB was unannounced!
        // Then /handoff (accept with Y) -> carries ExtraA + ExtraB into fresh session and re-sends instructions.
        // Then /clear -> drops ExtraA + ExtraB.
        var client2 = new RecordingClient((_, _) => TextReply("s2 ok"));
        string input2 = string.Join('\n',
            $"/resume {session1Id}",
            "/add-dir",
            "after resume",
            "/handoff",
            "Y",
            "after handoff",
            "/clear",
            "/add-dir",
            "/exit") + "\n";

        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();

        await using (var repl2 = await CreateReplAsync(input2, client2))
        {
            Assert.Equal(0, await repl2.RunAsync());
        }

        string stdout2 = _stdout.ToString();
        string stderr2 = _stderr.ToString();

        Assert.Contains($"warning: saved additional directory no longer exists and was skipped: {ephemeralDir}", stderr2);
        Assert.Contains($"Additional directory restored: {ExtraA}", stdout2);
        Assert.Contains($"Additional directory restored: {ExtraB}", stdout2);

        // Turn after resume announced the unannounced dirs (ExtraA, ExtraB) and loaded Instructions B.
        var afterResume = client2.Calls.First(c => LastUserText(c).Contains("after resume"));
        Assert.Contains("<cn-context kind=\"dirs\">", LastUserText(afterResume));
        Assert.Contains($"- {ExtraA}", LastUserText(afterResume));
        Assert.Contains($"- {ExtraB}", LastUserText(afterResume));
        Assert.Contains("Instructions B", LastUserText(afterResume));

        // Turn after handoff carried both ExtraA and ExtraB and loaded their instructions for the fresh session!
        var afterHandoff = client2.Calls.First(c => LastUserText(c).Contains("after handoff"));
        Assert.Contains("<cn-context kind=\"dirs\">", LastUserText(afterHandoff));
        Assert.Contains("Instructions A", LastUserText(afterHandoff));
        Assert.Contains("Instructions B", LastUserText(afterHandoff));

        // After /clear, /add-dir shows no additional directories.
        Assert.Contains($"No additional directories. Project root: {Project}", stdout2);

        // The original session file still holds its saved directories intact.
        var reopened = SessionStore.Open(SessionStore.PathFor(Sessions, session1Id));
        using (reopened.Store)
        {
            Assert.Contains(ExtraA, reopened.Session.AdditionalDirectories!);
            Assert.Contains(ExtraB, reopened.Session.AdditionalDirectories!);
        }
    }

    [Fact]
    public async Task AddDir_InheritedByUnrestrictedSubagent_BlockedForExplicitWriteScopeSubagent()
    {
        File.WriteAllText(Path.Combine(ExtraA, "AGENTS.md"), "Subagent A instructions\n");
        string fileByUnrestricted = Path.Combine(ExtraA, "child-ok.txt");
        string fileByScoped = Path.Combine(ExtraA, "child-denied.txt");

        var childSystemPrompts = new List<string>();
        var childFirstUsers = new List<string>();
        var client = new RecordingClient((_, messages) =>
        {
            string sys = SystemText(messages);
            bool isChild = sys.Contains("fresh sub-agent");
            if (!isChild)
            {
                if (!messages.Any(m => m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "spawn_1")))
                {
                    return ToolThenText(messages, "spawn_1", "Agent",
                        new Dictionary<string, object?> { ["description"] = "unrestricted", ["prompt"] = "write unrestricted" }, "done1");
                }

                if (!messages.Any(m => m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "spawn_2")))
                {
                    return ToolThenText(messages, "spawn_2", "Agent",
                        new Dictionary<string, object?>
                        {
                            ["description"] = "scoped",
                            ["prompt"] = "write scoped",
                            ["writeScope"] = new[] { "src/**" }
                        }, "done2");
                }

                return TextReply("parent done");
            }

            if (messages.Count(m => m.Role == ChatRole.User) == 1 && !messages.Any(m => m.Role == ChatRole.Tool))
            {
                lock (childFirstUsers)
                {
                    childSystemPrompts.Add(sys);
                    childFirstUsers.Add(LastUserText(messages));
                }
            }

            string user = LastUserText(messages);
            if (user.Contains("write unrestricted"))
            {
                return ToolThenText(messages, "c1_w", "Write",
                    new Dictionary<string, object?> { ["file_path"] = fileByUnrestricted, ["content"] = "ok\n" }, "child1 done");
            }

            return ToolThenText(messages, "c2_w", "Write",
                new Dictionary<string, object?> { ["file_path"] = fileByScoped, ["content"] = "nope\n" }, "child2 done");
        });

        await using var repl = await CreateReplAsync("run children\n/exit\n", client, mode: AgentMode.Edit, initialDirs: [ExtraA]);
        Assert.Equal(0, await repl.RunAsync());

        // Unrestricted child could write in ExtraA and received <cn-context kind="dirs"> + AGENTS.md.
        Assert.Equal("ok\n", File.ReadAllText(fileByUnrestricted));
        Assert.All(childFirstUsers, u =>
        {
            Assert.Contains("<cn-context kind=\"dirs\">", u);
            Assert.Contains("Subagent A instructions", u);
        });

        // Scoped child could NOT write in ExtraA.
        Assert.False(File.Exists(fileByScoped));
    }

    [Fact]
    public async Task HelpAndSuggestions_IncludeAddDirAndRemoveSubcommand()
    {
        var client = new RecordingClient((_, _) => TextReply("ok"));
        await using var repl = await CreateReplAsync("/help\n/exit\n", client);
        Assert.Equal(0, await repl.RunAsync());

        string stdout = _stdout.ToString();
        Assert.Contains("/add-dir [<path>]", stdout);
        Assert.Contains("/add-dir remove <path>", stdout);

        var suggestions = new ReplSuggestions(Project, MockSettings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ => Task.FromResult(new List<string>()));
        var cmd = suggestions.Suggest("/add", 4);
        Assert.NotNull(cmd);
        Assert.Contains(cmd!.Items, i => i.Item == "/add-dir");

        var sub = suggestions.Suggest("/add-dir ", 9);
        Assert.NotNull(sub);
        Assert.Equal(["remove"], sub!.Items.Select(i => i.Item).ToArray());
    }

    [Fact]
    public async Task AddDir_ForwardedToExternalClaudeChildFromRepl()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string argsFile = Path.Combine(_root, "claude-args");
        string fakeClaude = Path.Combine(_root, "fake-claude");
        TestScripts.WriteExecutable(fakeClaude,
            $"#!/usr/bin/env bash\nprintf '%s\\0' \"$@\" > '{argsFile}'\n" +
            """echo '{"type":"result","subtype":"success","is_error":false,"result":"claude ok","session_id":"c1"}'""" + "\n");

        var client = new RecordingClient((_, messages) => ToolThenText(messages, "spawn_claude", "Agent",
            new Dictionary<string, object?> { ["description"] = "ask claude", ["prompt"] = "do it", ["model"] = "claude" }, "done"));

        var claudeProfile = new Profile(Name: "claude", Type: "sub", Provider: "claude");
        await using var repl = await CreateReplAsync(
            $"/add-dir {ExtraA}\nrun child\n/exit\n",
            client,
            mode: AgentMode.Edit,
            extraSub: claudeProfile,
            resolveExecutable: name => name == "claude" ? fakeClaude : null);

        Assert.Equal(0, await repl.RunAsync());

        string[] passedArgs = File.ReadAllText(argsFile).Split('\0')[..^1];
        int addDirIndex = Array.IndexOf(passedArgs, "--add-dir");
        Assert.True(addDirIndex >= 0 && addDirIndex + 1 < passedArgs.Length);
        Assert.Equal(ExtraA, passedArgs[addDirIndex + 1]);
    }
}
