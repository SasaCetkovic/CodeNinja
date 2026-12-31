using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Session;
using CodeNinja.Tools;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The pieces of interactive children below the REPL: the relay's protocol, server and fail-open client (and its
/// fail-closed <c>--chat-only-bash</c> case), Claude's hooks JSON, the <c>codeninja-chat</c> command against a real chat room,
/// and dialog parsing on the captured trust dialog.
/// </summary>
public sealed class InteractiveRelayTests : IDisposable
{
    /// <summary>The workspace trust dialog as captured from claude 2.1.308 (the spec's fixture).</summary>
    internal const string TrustDialog = """
                                         Accessing workspace:
                                         /private/tmp/cc-probe/work2
                                         Quick safety check: Is this a project you created or one you trust? (…)
                                         Claude Code'll be able to read, edit, and execute files here.
                                         Security guide
                                         ❯ No, exit
                                           Yes, I trust this folder
                                         Enter to confirm · Esc to cancel
                                        """;

    private readonly string _root = Directory.CreateTempSubdirectory("cn-relay-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static string Hook(string hookEvent, object? fields = null)
    {
        var hook = new Dictionary<string, object?> { ["session_id"] = "s", ["hook_event_name"] = hookEvent };
        if (fields is not null)
        {
            foreach (var property in JsonSerializer.SerializeToElement(fields, TestJson.Options).EnumerateObject())
                hook[property.Name] = property.Value;
        }

        return JsonSerializer.Serialize(hook, TestJson.Options);
    }

    /// <summary>A child that records each call's event and hook, and answers each event with <c>&lt;event&gt; reply</c>.</summary>
    private sealed class RecordingChild : IClaudeRelayChild
    {
        public List<(string Event, JsonElement Hook)> Calls { get; } = [];

        private Task<string?> Record(string name, JsonElement hook)
        {
            lock (Calls) Calls.Add((name, hook));
            return Task.FromResult<string?>(name + " reply");
        }

        public Task<string?> SessionStartAsync(JsonElement hook, CancellationToken cancellationToken) => Record("SessionStart", hook);
        public Task<string?> UserPromptSubmitAsync(JsonElement hook, CancellationToken cancellationToken) => Record("UserPromptSubmit", hook);
        public Task<string?> PreToolUseAsync(JsonElement hook, CancellationToken cancellationToken) => Record("PreToolUse", hook);
        public Task<string?> PostToolUseAsync(JsonElement hook, CancellationToken cancellationToken) => Record("PostToolUse", hook);
        public Task<string?> StopAsync(JsonElement hook, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> StopFailureAsync(JsonElement hook, CancellationToken cancellationToken) => Record("StopFailure", hook);
    }

    [Fact]
    public async Task TheRelay_AnswersEachEventThroughTheChildItsTokenNames_AndNothingForAnUnknownToken()
    {
        var child = new RecordingChild();
        await using var relay = InteractiveRelayServer.Start(_root);
        string token = relay.Register(child);

        Assert.Matches("^[0-9a-f]{32}$", token);
        Assert.Equal(Path.Combine(_root, "r.sock"), relay.SocketPath);
        foreach (var name in new[] { "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "StopFailure" })
            Assert.Equal(name + " reply", await InteractiveRelayCommand.ExchangeAsync(relay.SocketPath, token, Hook(name, new { prompt = "p" }), CancellationToken.None));

        // Stop answers null here; an unknown event, an unknown token and a removed one answer nothing.
        Assert.Null(await InteractiveRelayCommand.ExchangeAsync(relay.SocketPath, token, Hook("Stop"), CancellationToken.None));
        Assert.Null(await InteractiveRelayCommand.ExchangeAsync(relay.SocketPath, token, Hook("SessionEnd"), CancellationToken.None));
        Assert.Null(await InteractiveRelayCommand.ExchangeAsync(relay.SocketPath, "not-a-token", Hook("SessionStart"), CancellationToken.None));
        relay.Unregister(token);
        Assert.Null(await InteractiveRelayCommand.ExchangeAsync(relay.SocketPath, token, Hook("SessionStart"), CancellationToken.None));

        Assert.Equal(["SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "StopFailure"], child.Calls.Select(c => c.Event));
        Assert.Equal("p", child.Calls[1].Hook.GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task TheRelay_ReadsOneJsonLine_AndRepliesWithOneOutputLine()
    {
        await using var relay = InteractiveRelayServer.Start(_root);
        string token = relay.Register(new RecordingChild());

        // The raw wire: {"token":…,"hook":…} in, {"output":…} out.
        Assert.Equal("""{"token":"t","hook":{"a":1}}""", System.Text.Encoding.UTF8.GetString(InteractiveRelayProtocol.Request("t", " {\n \"a\": 1 }\n")));
        Assert.Equal("""{"output":null}""", System.Text.Encoding.UTF8.GetString(InteractiveRelayProtocol.Reply(null)));
        Assert.Equal("x", InteractiveRelayProtocol.ReadReply("""{"output":"x"}"""u8));
        Assert.Null(InteractiveRelayProtocol.ReadReply("not json"u8));

        Assert.Equal("SessionStart reply", await relay.AnswerAsync(InteractiveRelayProtocol.Request(token, Hook("SessionStart")), CancellationToken.None));
        Assert.Null(await relay.AnswerAsync("{ not json"u8.ToArray(), CancellationToken.None));
        Assert.Null(await relay.AnswerAsync(InteractiveRelayProtocol.Request(token, "[1]"), CancellationToken.None));
    }

    [Fact]
    public async Task TheRelay_DeletesItsSocket_WhenDisposed()
    {
        var relay = InteractiveRelayServer.Start(_root);
        Assert.True(File.Exists(relay.SocketPath));

        await relay.DisposeAsync();

        Assert.False(File.Exists(relay.SocketPath));
        Assert.Null(await InteractiveRelayCommand.ExchangeAsync(relay.SocketPath, "t", Hook("SessionStart"), CancellationToken.None));
    }

    /// <summary>
    /// With no relay, the hook prints nothing and exits 0, except a <c>PreToolUse</c> with <c>--chat-only-bash</c>, which
    /// prints the deny reply for no shell commands; input that is not JSON prints nothing either.
    /// </summary>
    [Theory]
    [InlineData("PreToolUse", false, false)]
    [InlineData("PreToolUse", true, true)]
    [InlineData("PostToolUse", true, false)]
    [InlineData("Stop", true, false)]
    [InlineData("not json", true, false)]
    public async Task TheHook_FailsOpen_ExceptAChatOnlyBashPreToolUse(string hookEvent, bool chatOnlyBash, bool denies)
    {
        string input = hookEvent == "not json" ? "{ broken" : Hook(hookEvent, new { tool_name = "Bash", tool_input = new { command = "ls" } });
        var output = new StringWriter();

        int code = await InteractiveRelayCommand.RunHookAsync(Path.Combine(_root, "gone.sock"), "t", chatOnlyBash, new StringReader(input), output, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal(denies ? InteractiveRelayProtocol.Deny(InteractiveRelayCommand.NoShellReason) : "", output.ToString());
        if (denies)
        {
            var reply = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("PreToolUse", reply.GetProperty("hookEventName").GetString());
            Assert.Equal("deny", reply.GetProperty("permissionDecision").GetString());
            Assert.Equal("error: this agent type may not run shell commands; only codeninja-chat commands are available",
                reply.GetProperty("permissionDecisionReason").GetString());
        }
    }

    /// <summary>
    /// A chat-only <c>PreToolUse</c> fails closed whatever goes wrong: a relay that accepts the call and never answers
    /// times out (here after 200 ms, 20 s in a real hook) and the hook prints the deny reply.
    /// </summary>
    [Fact]
    public async Task AChatOnlyPreToolUse_WhoseExchangeFails_PrintsTheDenyReply()
    {
        string path = Path.Combine(_root, "mute.sock");
        using var mute = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        mute.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        mute.Listen(1);
        var output = new StringWriter();

        int code = await InteractiveRelayCommand.RunHookAsync(path, "t", true, new StringReader(Hook("PreToolUse")), output, CancellationToken.None,
            TimeSpan.FromMilliseconds(200));

        Assert.Equal(0, code);
        Assert.Equal(InteractiveRelayProtocol.Deny(InteractiveRelayCommand.NoShellReason), output.ToString());
        Assert.Equal(TimeSpan.FromSeconds(20), InteractiveRelayCommand.ChatOnlyBashTimeout);
    }

    /// <summary>The hook prints the relay's output; its stdin may end with a line break and be spread over lines.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("pretty")]
    public async Task TheHook_PrintsTheRelaysOutput(string shape)
    {
        await using var relay = InteractiveRelayServer.Start(_root);
        string token = relay.Register(new RecordingChild());
        var output = new StringWriter();
        string input = shape == "pretty"
            ? JsonSerializer.Serialize(JsonDocument.Parse(Hook("PreToolUse")).RootElement, new JsonSerializerOptions(TestJson.Options) { WriteIndented = true })
            : Hook("PreToolUse") + shape;

        Assert.Equal(0, await InteractiveRelayCommand.RunHookAsync(relay.SocketPath, token, true, new StringReader(input), output, CancellationToken.None));

        Assert.Equal("PreToolUse reply", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheHooksJson_RegistersSixEvents_WithTheRelayCommandQuoted_AndTheirTimeouts(bool chatOnlyBash)
    {
        string json = ClaudeHookSettings.Build(["/opt/code ninja/codeninja"], "/tmp/cn-1/r.sock", "abc", chatOnlyBash);

        var hooks = JsonDocument.Parse(json).RootElement.GetProperty("hooks");
        Assert.Equal(["SessionStart", "UserPromptSubmit", "PostToolUse", "PreToolUse", "Stop", "StopFailure"], hooks.EnumerateObject().Select(p => p.Name));
        string expected = "'/opt/code ninja/codeninja' interactive-relay hook --socket /tmp/cn-1/r.sock --token abc" + (chatOnlyBash ? " --chat-only-bash" : "");
        foreach (var hookEvent in hooks.EnumerateObject())
        {
            var entry = Assert.Single(hookEvent.Value.EnumerateArray());
            string? matcher = entry.TryGetProperty("matcher", out var m) ? m.GetString() : null;
            Assert.Equal(hookEvent.Name switch { "PostToolUse" => "*", "PreToolUse" => "Bash", _ => null }, matcher);
            var command = Assert.Single(entry.GetProperty("hooks").EnumerateArray());
            Assert.Equal("command", command.GetProperty("type").GetString());
            Assert.Equal(expected, command.GetProperty("command").GetString());
            Assert.Equal(hookEvent.Name == "Stop" ? 600 : 30, command.GetProperty("timeout").GetInt32());
        }
    }

    [Theory]
    [InlineData("plain/path-1.0:x@y+z=%,", "plain/path-1.0:x@y+z=%,")]
    [InlineData("with space", "'with space'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("", "''")]
    [InlineData("$HOME;rm", "'$HOME;rm'")]
    [InlineData("*", "'*'")]
    public void ShellQuote_QuotesEverythingAShellWouldReadOtherwise(string word, string quoted)
    {
        Assert.Equal(quoted, ShellQuote.Quote(word));
        // The read-only check's tokenizer reads it back as the one word.
        Assert.Equal([word], BashReadOnlyCheck.Tokenize(ShellQuote.Quote(word))!);
    }

    // ----- codeninja-chat -----

    private ChatRoom Room()
    {
        var chat = new SessionChat(Path.Combine(_root, "chats"), "root", new SessionChatLimits(100, 50, 10));
        chat.AddMember("agent-1", "interactive child");
        return new ChatRoom(chat, maxWakeRuns: 0, CancellationToken.None);
    }

    [Theory]
    [InlineData("codeninja-chat post hi", true)]
    [InlineData("  codeninja-chat read", true)]
    [InlineData("'codeninja-chat' read", true)]
    [InlineData("codeninja-chat post hi; rm x", true)]
    [InlineData("codeninja-chat", true)]
    [InlineData("codeninja-chat;echo x", true)]
    [InlineData("codeninja-chat|cat", true)]
    [InlineData("codeninja-chatter post", false)]
    [InlineData("codeninja-chat-x post", false)]
    [InlineData("codeninja-chat_2 post", false)]
    [InlineData("echo codeninja-chat", false)]
    [InlineData("ls", false)]
    [InlineData("", false)]
    public void IsChatCommand_LooksAtTheFirstWord(string command, bool chat)
    {
        Assert.Equal(chat, InteractiveChatCommand.IsChatCommand(command));
    }

    [Fact]
    public void Post_StoresTheWordsAsTheChildsMessage_WithItsMentions()
    {
        var room = Room();

        string result = InteractiveChatCommand.Run(room, "agent-1", "codeninja-chat post --mention main --mention=@main 'hi all' -- again");

        Assert.Equal("posted message #1 as agent-1; it is stored, not yet read.", result);
        var message = Assert.Single(room.Chat.Messages);
        Assert.Equal(("agent-1", "hi all -- again"), (message.Sender, message.Text));
        Assert.Equal(["main"], message.Mentions);
        // After --, words that look like options are text.
        var post = Assert.IsType<InteractiveChatPost>(InteractiveChatCommand.Parse("codeninja-chat post -- --mention x"));
        Assert.Equal(("--mention x", 0), (post.Text, post.Mentions.Count));
    }

    [Theory]
    [InlineData("codeninja-chat post $(whoami)", "$(")]
    [InlineData("codeninja-chat post `whoami`", "backticks (`)")]
    public void ShellSubstitutions_ExplainHowToRetryWithoutPosting(string command, string rejected)
    {
        var room = Room();
        var result = InteractiveChatCommand.Run(room, "agent-1", command);
        Assert.StartsWith($"error: codeninja-chat does not accept {rejected}", result);
        Assert.Contains("Use plain text", result);
        Assert.Empty(room.Chat.Messages);
    }

    [Theory]
    [InlineData("codeninja-chat post")]
    [InlineData("codeninja-chat post --mention main")]
    [InlineData("codeninja-chat post --mention")]
    [InlineData("codeninja-chat post --")]
    [InlineData("codeninja-chat post --loud hi")]
    [InlineData("codeninja-chat post hi; rm x")]
    [InlineData("codeninja-chat post hi | cat")]
    [InlineData("codeninja-chat post hi > out")]
    [InlineData("codeninja-chat post hi & true")]
    [InlineData("codeninja-chat;echo x")]
    [InlineData("codeninja-chat post 'unclosed")]
    [InlineData("codeninja-chat read --after")]
    [InlineData("codeninja-chat read --after two")]
    [InlineData("codeninja-chat read --since 1")]
    [InlineData("codeninja-chat list")]
    [InlineData("codeninja-chat")]
    public void ABadCommand_IsTheUsageError(string command)
    {
        var room = Room();

        Assert.Equal(InteractiveChatCommand.Usage, InteractiveChatCommand.Run(room, "agent-1", command));
        Assert.Empty(room.Chat.Messages);
    }

    [Theory]
    [InlineData("codeninja-chat post ''", "error: the message text is empty")]
    [InlineData("codeninja-chat post --mention operator hi", "error: unknown mention 'operator'; the session's agents are: main, agent-1")]
    public void APostTheChatRejects_ReturnsItsError(string command, string error)
    {
        Assert.Equal(error, InteractiveChatCommand.Run(Room(), "agent-1", command));
    }

    [Theory]
    [InlineData("codeninja-chat read", 0, 50)]
    [InlineData("codeninja-chat read --after 2 --limit 5", 2, 5)]
    [InlineData("codeninja-chat read --limit 5 --after 2", 2, 5)]
    [InlineData("codeninja-chat read --after -3 --limit 0", 0, 1)]
    [InlineData("codeninja-chat read --limit 9999999999", 0, 200)]
    public void Read_TakesItsAfterAndLimit_Clamped(string command, long after, int limit)
    {
        Assert.Equal(new InteractiveChatRead(after, limit), InteractiveChatCommand.Parse(command));
    }

    [Fact]
    public void Read_ReturnsTheRoomsReadText()
    {
        var room = Room();
        for (int i = 1; i <= 8; i++)
            room.Post("main", "m" + i, null);

        Assert.Equal(room.Read("agent-1", 2, 5), InteractiveChatCommand.Run(room, "agent-1", "codeninja-chat read --after 2 --limit 5"));
        Assert.Contains("\"text\":\"m3\"", room.Read("agent-1", 2, 5));
    }

    // ----- Dialogs -----

    [Fact]
    public void TheTrustDialog_IsParsed_ItsOptionsInScreenOrder_AndTheCursorOnTheFirst()
    {
        var dialog = ClaudeDialogScreen.Parse(TrustDialog);

        Assert.NotNull(dialog);
        Assert.Equal(["No, exit", "Yes, I trust this folder"], dialog.Options);
        Assert.Equal(0, dialog.Current);
        Assert.Equal(["Down", "Enter"], dialog.KeysFor(1));
        Assert.Equal(["Enter"], dialog.KeysFor(0));
        Assert.Contains("Quick safety check", dialog.Screen);
        // The key leaves the cursor out, so the same dialog with the cursor moved is the same dialog.
        var moved = ClaudeDialogScreen.Parse(TrustDialog.Replace("❯ No, exit", "  No, exit").Replace("  Yes, I trust", "❯ Yes, I trust"));
        Assert.Equal((1, dialog.Key), (moved!.Current, moved.Key));
        Assert.Equal(["Up", "Enter"], moved.KeysFor(0));
    }

    /// <summary>The fullscreen-renderer question as captured live from claude 2.1.308: numbered options under a bullet list.</summary>
    private const string RendererDialog = """
                                           ▐▛███▛█   Claude Code v2.1.308
                                          ▝▜██████▀  Haiku 5.5 · API Usage Billing
                                           ▝▝   ▝▝   /private/tmp/cn-live/project


                                          ───────────────────────────────────────────────
                                            Try the new fullscreen renderer?

                                            · Flicker-free output
                                            · Mouse support — click to move your cursor or expand results
                                            · Selected text auto-copies to your clipboard

                                            ❯ 1. Yes, try it
                                              2. Not now

                                            Enter to confirm · Esc to cancel


                                          """;

    [Fact]
    public void TheRendererQuestion_IsParsed_AndItsKeyIgnoresTheRestOfTheScreen()
    {
        var dialog = ClaudeDialogScreen.Parse(RendererDialog);

        Assert.NotNull(dialog);
        Assert.Equal(["Yes, try it", "Not now"], dialog.Options);
        Assert.Equal(0, dialog.Current);
        Assert.Equal("· Flicker-free output\n· Mouse support — click to move your cursor or expand results\n" +
                     "· Selected text auto-copies to your clipboard\nYes, try it\nNot now", dialog.Key);
        // A header drawn differently, or not yet, is the same dialog.
        Assert.Equal(dialog.Key, ClaudeDialogScreen.Parse(RendererDialog.Replace("Haiku 5.5 · API Usage Billing", "Opus"))!.Key);
    }

    [Fact]
    public void NumberedAndBoxedOptions_AreLabelledWithoutTheirNumbers()
    {
        string screen = """
                        ╭────────────────────────────────────╮
                        │ Bypass Permissions mode            │
                        │                                    │
                        │   1. No, exit                      │
                        │ ❯ 2. Yes, I accept                 │
                        ╰────────────────────────────────────╯
                          Enter to confirm · Esc to cancel
                        """;

        var dialog = ClaudeDialogScreen.Parse(screen);

        Assert.NotNull(dialog);
        Assert.Equal(["No, exit", "Yes, I accept"], dialog.Options);
        Assert.Equal(1, dialog.Current);
    }

    [Theory]
    [InlineData("")]
    [InlineData("> type a prompt\n? for shortcuts")]
    [InlineData(" Accessing workspace:\n   No, exit\n   Yes\n Enter to confirm · Esc to cancel")]
    [InlineData("❯ No, exit\n  Yes\n\n\n just some text")]
    public void AScreenWithoutAnOptionListAboveTheFooter_IsNoDialog(string screen)
    {
        Assert.Null(ClaudeDialogScreen.Parse(screen));
    }
}
