using System.Reflection;
using System.Text.Json;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>
/// The session chat store: posts and every rejected post, ids, roster and mentions, cursors and unread delivery with its
/// cap, reads, escaping, the file (lazy creation, its .gitignore, header, msg and cursor lines), loading (torn and bad
/// lines, the main cursor), the closed chat, and a chat continued by a handoff (its saved file, a failed save repaired by
/// the next post, the highest agent number); question records (ids shared with posts, limits, their question and
/// resolution lines, delivery only once resolved and never to the asker, held back past a cursor, their JSON shapes, bad
/// record lines), and version-1 and version-2 files round-tripped.
/// </summary>
public sealed class SessionChatTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-chat-").FullName;
    private string Folder => Path.Combine(_root, ".codeninja", "chats");
    private const string Id = "0199f3a2-0000-7000-8000-000000000001";

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private SessionChat New(int chars = 4000, int messages = 500, int delivery = 20) =>
        new(Folder, Id, new SessionChatLimits(chars, messages, delivery));

    private static IReadOnlyList<JsonElement> Lines(string path) =>
        LockedFile.Read(path).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    [Fact]
    public void Post_StoresWithIncreasingIds_StripsAtAndDuplicates_AndRaisesMessageAdded()
    {
        using var chat = New();
        chat.AddMember("agent-1", "Explore the API");
        var added = new List<long>();
        chat.MessageAdded += m => added.Add(m.Id);

        var first = chat.Post("main", "hi", ["@agent-1", "agent-1"]);
        var second = chat.Post("agent-1", "hello", null);

        Assert.Null(first.Error);
        Assert.Equal(1, first.Message!.Id);
        Assert.Equal(["agent-1"], first.Message.Mentions);
        Assert.Equal(2, second.Message!.Id);
        Assert.Empty(second.Message.Mentions);
        Assert.Equal(Id, second.Message.SessionId);
        Assert.Equal([1L, 2L], added);
        Assert.Equal(2, chat.LastId);
    }

    [Fact]
    public void Post_RejectsUnknownMentionTooLongEmptyAndFull_StoringNothing()
    {
        using var chat = New(chars: 5, messages: 1);
        chat.AddMember("agent-1", "a");

        Assert.Equal("error: unknown mention 'agent-9'; the session's agents are: main, agent-1", chat.Post("main", "hi", ["agent-9"]).Error);
        Assert.Equal("error: unknown mention '@nobody'; the session's agents are: main, agent-1", chat.Post("operator", "x", ["@nobody"]).Error);
        Assert.Equal("error: the message has 6 characters; chat.maxMessageChars allows 5", chat.Post("main", "123456", null).Error);
        Assert.Equal("error: the message text is empty", chat.Post("main", "  \n ", null).Error);
        Assert.Equal(0, chat.LastId);
        Assert.False(File.Exists(chat.FilePath));

        Assert.Null(chat.Post("main", "one", null).Error);
        Assert.Equal("error: the session chat is full (chat.maxMessages = 1)", chat.Post("main", "two", null).Error);
        Assert.Equal(1, chat.LastId);
    }

    [Fact]
    public void Post_WhenTheFolderCannotBeWritten_FailsWithoutStoringOrUsingAnId()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Folder)!);
        File.WriteAllText(Folder, "a file where the folder should be");
        using var chat = New();

        var result = chat.Post("main", "hi", null);

        Assert.True(result.WriteFailed);
        Assert.StartsWith("error: cannot save the chat message: ", result.Error);
        Assert.Equal(0, chat.LastId);
        Assert.Empty(chat.Messages);
    }

    [Fact]
    public void TheFile_IsCreatedWithTheFirstMessage_WithAGitignore_AndHoldsHeaderMsgAndMainCursorLines()
    {
        using var chat = New();
        chat.AddMember("agent-1", "a");
        Assert.False(Directory.Exists(Folder));

        chat.Post("agent-1", "Parser.cs:88 drops the BOM", ["main"]);
        chat.TakeUnread("agent-1");
        Assert.NotNull(chat.TakeUnread("main"));

        Assert.Equal("*\n", File.ReadAllText(Path.Combine(Folder, ".gitignore")));
        var lines = Lines(chat.FilePath);
        Assert.Equal(["header", "msg", "cursor"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal("codeninja.chat", lines[0].GetProperty("schema").GetString());
        Assert.Equal(3, lines[0].GetProperty("version").GetInt32());
        Assert.Equal(Id, lines[0].GetProperty("sessionId").GetString());
        Assert.Equal(1, lines[1].GetProperty("id").GetInt64());
        Assert.Equal("agent-1", lines[1].GetProperty("sender").GetString());
        Assert.Equal("Parser.cs:88 drops the BOM", lines[1].GetProperty("text").GetString());
        Assert.Equal(["main"], lines[1].GetProperty("mentions").EnumerateArray().Select(m => m.GetString()));
        Assert.EndsWith("Z", lines[1].GetProperty("ts").GetString());
        Assert.Equal("main", lines[2].GetProperty("agent").GetString());
        Assert.Equal(1, lines[2].GetProperty("id").GetInt64());
    }

    [Fact]
    public void AnExistingGitignore_IsKept()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, ".gitignore"), "mine\n");
        using var chat = New();

        chat.Post("main", "hi", null);

        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(Folder, ".gitignore")));
    }

    [Fact]
    public void TakeUnread_SkipsOwnMessages_CapsTheDelivery_AndNeverDeliversTwice()
    {
        using var chat = New(delivery: 20);
        chat.AddMember("agent-1", "a");
        for (int i = 1; i <= 30; i++)
            chat.Post("agent-1", "m" + i, null);
        chat.Post("main", "mine", null);

        var first = chat.TakeUnread("main")!;
        var second = chat.TakeUnread("main")!;

        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), first.Messages.Select(m => m.Id));
        Assert.Equal(10, first.Remaining);
        Assert.Equal(Enumerable.Range(21, 10).Select(i => (long)i), second.Messages.Select(m => m.Id));
        Assert.Equal(0, second.Remaining);
        Assert.Null(chat.TakeUnread("main"));
        Assert.False(chat.HasUnread("main"));
        // agent-1 only sees main's message.
        Assert.Equal([31L], chat.TakeUnread("agent-1")!.Messages.Select(m => m.Id));

        string block = SessionChat.DeliveryBlock("main", "Agents: main (you, running)", first);
        Assert.StartsWith("<cn-context kind=\"chat\">\nSession chat messages for main, one JSON object per line", block);
        Assert.Contains("\nAgents: main (you, running)\n{\"id\":1,", block);
        Assert.Contains("\n10 more unread", block);
        Assert.EndsWith("</cn-context>", block);
    }

    [Fact]
    public void ReadMention_DoesNotWakeMainForASideReplyOrUnrelatedUpdate()
    {
        using var chat = New(delivery: 1);
        chat.AddMember("agent-1", "check API");
        var room = new CodeNinja.Cli.ChatRoom(chat, 2, CancellationToken.None);
        var scheduler = room.Scheduler;
        scheduler.RootWakes = true;
        scheduler.BeginRun("main");
        chat.Post("agent-1", "Port?", ["main"]);
        Assert.True(scheduler.TryTakeRootFork());
        chat.PostAgentReply("Use 8080", [chat.Messages[0]]);
        Assert.Equal("Port?", Assert.Single(chat.TakeUnread("main")!.Messages).Text);
        chat.Post("agent-1", "Done", null);
        scheduler.EndRun("main");
        Assert.True(chat.HasUnread("main"));
        Assert.False(scheduler.RootWakeStartable);
        Assert.False(scheduler.TryTakeRootWake(out _, out _));

        var next = chat.Post("agent-1", "Next?", ["main"]).Message!;
        Assert.True(scheduler.TryTakeRootWake(out var id, out _));
        Assert.Equal(next.Id, id);
    }

    [Fact]
    public void SideReplyToAnAgent_ReachesMainOnceEvenAcrossResume_WithoutEchoingOtherMainPosts()
    {
        using (var chat = New())
        {
            chat.AddMember("agent-1", "check API");
            chat.Post("agent-1", "Port?", ["main"]);
            chat.PostAgentReply("Use 8080", [chat.Messages[0]]);
            chat.Post("main", "ordinary post", null);
            Assert.Equal([2L, 3L], chat.TakeUnread("agent-1")!.Messages.Select(m => m.Id));
        }

        using var restored = SessionChat.Open(Folder, Id, new SessionChatLimits(4000, 500, 20), out var skipped);
        Assert.Equal(0, skipped);
        var delivery = restored.TakeUnread("main")!;
        Assert.Equal(["Port?", "Use 8080"], delivery.Messages.Select(m => m.Text));
        Assert.Null(restored.TakeUnread("main"));
    }

    [Fact]
    public void CursorWriteFailed_RunsOutsideTheLock_AfterAdvancingTheInMemoryCursor()
    {
        using var chat = New();
        var message = chat.Post("operator", "hello", null).Message!;

        // Break only the cursor write. A same-thread call back into the chat alone would pass even under its reentrant lock.
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = Assert.IsType<Lock>(typeof(SessionChat).GetField("_lock", fields)!.GetValue(chat));
        Assert.IsType<FileStream>(typeof(SessionChat).GetField("_file", fields)!.GetValue(chat)).Dispose();
        var failures = new List<string>();
        chat.CursorWriteFailed += reason =>
        {
            Assert.False(gate.IsHeldByCurrentThread);
            Assert.False(chat.HasUnread("main"));
            failures.Add(reason);
        };

        Assert.Equal(message, Assert.Single(chat.TakeUnread("main")!.Messages));
        Assert.Null(chat.TakeUnread("main"));
        Assert.NotEmpty(Assert.Single(failures));
    }

    [Fact]
    public void ConcurrentTakes_DeliverEachMessageOnce()
    {
        using var chat = New(delivery: 3);
        chat.AddMember("agent-1", "a");
        for (int i = 0; i < 60; i++)
            chat.Post("agent-1", "m" + i, null);

        var taken = new System.Collections.Concurrent.ConcurrentBag<long>();
        Parallel.For(0, 40, _ =>
        {
            foreach (var message in chat.TakeUnread("main")?.Messages ?? [])
                taken.Add(message.Id);
        });

        Assert.Equal(Enumerable.Range(1, 60).Select(i => (long)i), taken.Order());
    }

    [Fact]
    public void AddMember_StartsTheCursorAtTheLastId_AndCountsTheEarlierMessages()
    {
        using var chat = New();
        for (int i = 0; i < 12; i++)
            chat.Post("main", "m" + i, null);

        Assert.Equal(12, chat.AddMember("agent-1", "late"));
        Assert.Null(chat.TakeUnread("agent-1"));
        string block = SessionChat.JoinBlock("agent-1", "Agents: main (running), agent-1 (you, running): late", 12);
        Assert.Contains("You are agent-1. The session chat holds 12 earlier messages; ChatRead returns them.", block);
    }

    [Fact]
    public void MessagesAfter_SnapshotsOnlyTheTailWithoutReadingItOrFollowingLaterChanges()
    {
        using var chat = New(messages: 0, delivery: 100);
        for (var i = 0; i < 500; i++) chat.Post("main", "backlog", null);
        chat.AddQuestion("agent-1", "port?");
        var before = chat.MessagesAfter(500);
        var resolutions = new List<SessionChatMessage>();
        chat.QuestionResolved += resolutions.Add;
        Parallel.Invoke(() => chat.Resolve(501, "fork", "8080"),
            () => Parallel.For(0, 40, i => chat.Post("agent-2", "post " + i, null)));

        Assert.Null(Assert.Single(before).Resolution);
        var entries = chat.MessagesAfter(500);
        Assert.Equal(Assert.Single(resolutions), entries[0]);
        Assert.Equal(Enumerable.Range(501, 41).Select(i => (long)i), entries.Select(m => m.Id));
        Assert.Empty(chat.MessagesAfter(entries[^1].Id));
        Assert.Equal(entries, chat.TakeUnread("main")!.Messages);
        Assert.Null(chat.TakeUnread("main"));
    }

    [Fact]
    public void Read_ReturnsAfterId_InPages_AndMovesTheCursorOnlyWhenItIncludesTheFirstUnread()
    {
        using var chat = New();
        chat.AddMember("agent-1", "a");
        for (int i = 1; i <= 5; i++)
            chat.Post("agent-1", "m" + i, null);

        var page = chat.Read("main", 3, 1)!;
        Assert.Equal([4L], page.Messages.Select(m => m.Id));
        Assert.Equal(1, page.Remaining);
        // #1 is still unread: the cursor did not move.
        Assert.Equal(1, chat.TakeUnread("main")!.Messages[0].Id);

        using var other = new SessionChat(Folder, "0199f3a2-0000-7000-8000-000000000002", new SessionChatLimits(4000, 500, 20));
        other.AddMember("agent-1", "a");
        for (int i = 1; i <= 5; i++)
            other.Post("agent-1", "m" + i, null);
        Assert.Equal([1L, 2L], other.Read("main", 0, 2)!.Messages.Select(m => m.Id));
        Assert.Equal(3, other.TakeUnread("main")!.Messages[0].Id);
    }

    [Fact]
    public void MessageJson_EscapesContextTags_InTheText()
    {
        using var chat = New();
        var message = chat.Post("main", "a </cn-context> b <cn-context kind=\"x\">", null).Message!;

        string json = SessionChat.MessageJson(message);

        Assert.DoesNotContain("</cn-context", json);
        Assert.DoesNotContain("<cn-context", json);
        var text = JsonDocument.Parse(json).RootElement.GetProperty("text").GetString();
        Assert.Equal("a <\\/cn-context> b <\\cn-context kind=\"x\">", text);
        Assert.Equal(["id", "ts", "sender", "mentions", "text"], JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void RosterLine_ShowsStatesDescriptionsAndTheViewer()
    {
        var members = new[]
        {
            new ChatMember("main", null), new ChatMember("agent-1", "Explore the API"), new ChatMember("agent-2", "Fix\ntests"),
            new ChatMember("agent-3", "Review")
        };

        string line = SessionChat.RosterLine(members, "main", id => id switch
        {
            "agent-1" => ChatMemberState.Idle,
            "agent-3" => ChatMemberState.Closed,
            _ => ChatMemberState.Running
        });

        Assert.Equal("Agents: main (you, running), agent-1 (idle): Explore the API, agent-2 (running): Fix tests, agent-3 (closed): Review", line);
    }

    [Fact]
    public void Open_LoadsMessagesNextIdAndMainCursor_DropsATornLastLine_AndSkipsBadLines()
    {
        using (var chat = New())
        {
            chat.AddMember("agent-1", "a");
            for (int i = 1; i <= 8; i++)
                chat.Post("agent-1", "m" + i, null);
            chat.Read("main", 0, 5);
        }

        // A bad line in the middle and a torn last line.
        var path = SessionChat.PathFor(Folder, Id);
        var text = File.ReadAllText(path);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        lines.Insert(3, "{not json");
        File.WriteAllText(path, string.Join('\n', lines) + "\n{\"t\":\"msg\",\"id\":9");

        using var loaded = SessionChat.Open(Folder, Id, new SessionChatLimits(4000, 500, 20), out var skipped);

        Assert.Equal(1, skipped);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i), loaded.Messages.Select(m => m.Id));
        Assert.Equal([6L, 7L, 8L], loaded.TakeUnread("main")!.Messages.Select(m => m.Id));
        Assert.Equal(["main"], loaded.Members.Select(m => m.Id));
        Assert.Equal(9, loaded.Post("main", "next", null).Message!.Id);
        // The torn tail was cut, so the new line starts clean; the bad line stays, skipped.
        var kept = LockedFile.Read(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("{not json", kept[3]);
        Assert.Equal(9, JsonDocument.Parse(kept[^1]).RootElement.GetProperty("id").GetInt64());
        Assert.DoesNotContain(kept, line => line.StartsWith("{\"t\":\"msg\",\"id\":9", StringComparison.Ordinal));
    }

    [Fact]
    public void Open_HoldsMainsCursorToTheLastMessageRead_SoLaterPostsAreUnread()
    {
        // Message #2 is unreadable, yet a cursor line names it.
        Directory.CreateDirectory(Folder);
        File.WriteAllText(SessionChat.PathFor(Folder, Id),
            "{\"t\":\"header\",\"ts\":\"2026-10-21T10:40:00.000Z\",\"schema\":\"codeninja.chat\",\"version\":1,\"sessionId\":\"" + Id + "\"}\n" +
            "{\"t\":\"msg\",\"ts\":\"2026-10-21T10:41:00.000Z\",\"sessionId\":\"" + Id + "\",\"id\":1,\"sender\":\"agent-1\",\"text\":\"one\",\"mentions\":[]}\n" +
            "{\"t\":\"msg\",\"id\":2,\"sender\":7}\n" +
            "{\"t\":\"cursor\",\"ts\":\"2026-10-21T10:42:00.000Z\",\"agent\":\"main\",\"id\":2}\n");

        using var chat = SessionChat.Open(Folder, Id, new SessionChatLimits(4000, 500, 20), out var skipped);
        Assert.Equal(1, skipped);
        Assert.Null(chat.TakeUnread("main"));

        var next = chat.Post("operator", "two", null).Message!;
        Assert.Equal(2, next.Id);
        Assert.Equal([2L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
    }

    [Fact]
    public void Open_WithoutAFile_IsEmpty_AndCreatesNothing()
    {
        using var chat = SessionChat.Open(Folder, Id, new SessionChatLimits(4000, 500, 20), out var skipped);

        Assert.Equal(0, skipped);
        Assert.Empty(chat.Messages);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void AClosedChat_AcceptsNoPostAndDeliversNothing()
    {
        var chat = New();
        chat.AddMember("agent-1", "a");
        chat.Post("agent-1", "hi", null);

        chat.Close();

        Assert.Equal("error: the session chat is closed", chat.Post("main", "late", null).Error);
        Assert.Null(chat.TakeUnread("main"));
        Assert.False(chat.HasUnread("main"));
        Assert.Null(chat.Read("main", 0, 50));
    }

    private const string NewId = "0199f3a2-0000-7000-8000-0000000000aa";

    private static SessionChatLimits Limits => new(4000, 500, 20);

    [Fact]
    public void ContinueFrom_AndSave_CarryTheMessagesIntoANewFile_LeavingTheSourceFileUnchanged()
    {
        var source = New();
        source.AddMember("agent-1", "a");
        source.Post("main", "plan", null);
        source.Post("agent-1", "found it", ["main"]);
        source.Post("operator", "thanks", ["agent-1"]);
        source.TakeUnread("main");
        source.Close();
        byte[] before = File.ReadAllBytes(source.FilePath);

        using var carried = SessionChat.ContinueFrom(source, NewId, Limits);
        Assert.False(File.Exists(carried.FilePath));
        carried.Save();

        Assert.Equal(SessionChat.PathFor(Folder, NewId), carried.FilePath);
        Assert.Equal(NewId, carried.SessionId);
        Assert.Equal(source.Messages.Select(m => (m.Id, m.Sender, m.Timestamp, m.Text, string.Join(',', m.Mentions))),
            carried.Messages.Select(m => (m.Id, m.Sender, m.Timestamp, m.Text, string.Join(',', m.Mentions))));
        Assert.All(carried.Messages, m => Assert.Equal(NewId, m.SessionId));
        Assert.Equal(["main"], carried.Members.Select(m => m.Id));
        Assert.Null(carried.TakeUnread("main"));
        Assert.Equal(before, File.ReadAllBytes(source.FilePath));

        var lines = Lines(carried.FilePath);
        Assert.Equal(["header", "msg", "msg", "msg", "cursor"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(SessionChat.Version, lines[0].GetProperty("version").GetInt32());
        Assert.Equal(NewId, lines[0].GetProperty("sessionId").GetString());
        Assert.All(lines.Skip(1).Take(3), l => Assert.Equal(NewId, l.GetProperty("sessionId").GetString()));
        Assert.Equal([1L, 2L, 3L], lines.Skip(1).Take(3).Select(l => l.GetProperty("id").GetInt64()));
        Assert.Equal("main", lines[4].GetProperty("agent").GetString());
        Assert.Equal(3, lines[4].GetProperty("id").GetInt64());

        // Saving again writes nothing more; the next post is #4.
        carried.Save();
        Assert.Equal(5, Lines(carried.FilePath).Count);
        Assert.Equal(4, carried.Post("main", "next", null).Message!.Id);
        carried.Close();

        using var reloaded = SessionChat.Open(Folder, NewId, Limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(carried.Messages, reloaded.Messages, (a, b) =>
            a.SessionId == b.SessionId && a.Id == b.Id && a.Sender == b.Sender && SessionChat.Timestamp(a.Timestamp) == SessionChat.Timestamp(b.Timestamp) &&
            a.Text == b.Text && a.Mentions.SequenceEqual(b.Mentions));
        // main's cursor came back at #3: only its own #4 is after it, so nothing is unread.
        Assert.Null(reloaded.TakeUnread("main"));
        Assert.Equal(before, File.ReadAllBytes(source.FilePath));
    }

    [Fact]
    public void AFailedSave_KeepsTheMessages_AndTheNextPostWritesThemAll()
    {
        var source = New();
        source.Post("main", "one", null);
        source.Post("operator", "two", null);
        source.Close();
        using var carried = SessionChat.ContinueFrom(source, NewId, Limits);
        // A folder where the new file should be: it cannot be created.
        Directory.CreateDirectory(carried.FilePath);

        var error = Record.Exception(carried.Save);

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Equal([1L, 2L], carried.Messages.Select(m => m.Id));
        Directory.Delete(carried.FilePath);
        Assert.Equal(3, carried.Post("main", "three", null).Message!.Id);
        var lines = Lines(carried.FilePath);
        Assert.Equal(["header", "msg", "msg", "cursor", "msg"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal([1L, 2L, 3L], lines.Where(l => l.GetProperty("t").GetString() == "msg").Select(l => l.GetProperty("id").GetInt64()));
        Assert.Equal(2, lines[3].GetProperty("id").GetInt64());
        Assert.All(lines.Where(l => l.TryGetProperty("sessionId", out _)), l => Assert.Equal(NewId, l.GetProperty("sessionId").GetString()));
    }

    [Fact]
    public void Save_OfAnEmptyChat_WritesNothing_AndItsFirstPostWritesJustTheHeaderBeforeIt()
    {
        var source = New();
        source.Close();

        using var carried = SessionChat.ContinueFrom(source, NewId, Limits);
        carried.Save();

        Assert.False(Directory.Exists(Folder));
        Assert.Null(carried.TakeUnread("main"));
        carried.Post("main", "first", null);
        Assert.Equal(["header", "msg"], Lines(carried.FilePath).Select(l => l.GetProperty("t").GetString()));
    }

    [Fact]
    public void HighestAgentNumber_IsTheHighestAgentNamedBySendersAndMentions()
    {
        using var chat = New();
        Assert.Equal(0, chat.HighestAgentNumber);
        chat.AddMember("agent-2", "b");
        chat.AddMember("agent-7", "g");
        chat.AddMember("agent-x", "x");
        chat.AddMember("agent-", "empty");
        chat.Post("agent-2", "hi", ["agent-x", "agent-"]);
        Assert.Equal(2, chat.HighestAgentNumber);
        chat.Post("operator", "ping", ["agent-7", "main"]);
        Assert.Equal(7, chat.HighestAgentNumber);
    }

    [Fact]
    public void TheFile_CanBeReadWhileTheChatHoldsIt()
    {
        using var chat = New();
        chat.Post("main", "hi", null);

        using var reader = new FileStream(chat.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.True(reader.Length > 0);
    }

    private static readonly string[] Sources = ["fork", "operator", "default", "none", "canceled"];

    /// <summary>Two entries are equal as a reload restores them: times to the millisecond, records with their resolutions.</summary>
    private static bool Same(SessionChatMessage a, SessionChatMessage b) =>
        a.SessionId == b.SessionId && a.Id == b.Id && a.Sender == b.Sender && SessionChat.Timestamp(a.Timestamp) == SessionChat.Timestamp(b.Timestamp) &&
        a.Text == b.Text && a.Mentions.SequenceEqual(b.Mentions) && a.IsQuestion == b.IsQuestion &&
        (a.Resolution, b.Resolution) switch
        {
            (null, null) => true,
            ({ } x, { } y) => x.Source == y.Source && x.Answer == y.Answer && SessionChat.Timestamp(x.Timestamp) == SessionChat.Timestamp(y.Timestamp),
            _ => false
        };

    private static string Header(int version) =>
        "{\"t\":\"header\",\"ts\":\"2026-10-21T10:40:00.000Z\",\"schema\":\"codeninja.chat\",\"version\":" + version + ",\"sessionId\":\"" + Id + "\"}\n";

    private static string Msg(long id, string sender, string text) =>
        "{\"t\":\"msg\",\"ts\":\"2026-10-21T10:41:00.000Z\",\"sessionId\":\"" + Id + "\",\"id\":" + id + ",\"sender\":\"" + sender + "\",\"text\":\"" + text + "\",\"mentions\":[]}\n";

    private static string QuestionLine(long id, string sender, string text) =>
        "{\"t\":\"question\",\"ts\":\"2026-10-21T10:42:00.000Z\",\"sessionId\":\"" + Id + "\",\"id\":" + id + ",\"sender\":\"" + sender + "\",\"text\":\"" + text + "\"}\n";

    private static string ResolutionLine(long id, string source, string? text) =>
        "{\"t\":\"resolution\",\"ts\":\"2026-10-21T10:43:00.000Z\",\"sessionId\":\"" + Id + "\",\"id\":" + id + ",\"source\":\"" + source + "\",\"text\":" +
        (text is null ? "null" : "\"" + text + "\"") + "}\n";

    [Fact]
    public void AddQuestion_TakesTheNextIdOfTheMessagesSequence_WritesAQuestionLine_AndResolveItsResolutionLine()
    {
        using var chat = New();
        chat.AddMember("agent-1", "a");
        chat.AddMember("agent-2", "b");
        var added = new List<(long, bool)>();
        var resolvedEvents = new List<SessionChatMessage>();
        chat.MessageAdded += m => added.Add((m.Id, m.IsQuestion));
        chat.QuestionResolved += resolvedEvents.Add;
        chat.Post("main", "one", null);
        chat.Post("agent-2", "two", null);

        var asked = chat.AddQuestion("agent-1", "Which port?");
        Assert.Null(asked.Error);
        var record = asked.Message!;
        Assert.Equal(3, record.Id);
        Assert.True(record.IsQuestion);
        Assert.Null(record.Resolution);
        Assert.Equal("agent-1", record.Sender);
        Assert.Empty(record.Mentions);
        Assert.Equal(4, chat.Post("agent-2", "done", null).Message!.Id);

        var settled = chat.Resolve(3, "fork", "8080");
        Assert.Null(settled.Error);
        Assert.Equal(new[] { (1L, false), (2L, false), (3L, true), (4L, false) }, added);
        var resolved = Assert.Single(resolvedEvents);
        Assert.Equal(("fork", "8080"), (resolved.Resolution!.Source, resolved.Resolution.Answer));
        Assert.Equal(resolved, settled.Message);
        Assert.Equal(resolved, chat.Messages[2]);
        Assert.Equal([resolved], chat.ResolvedQuestions());
        Assert.Equal(5, chat.Post("main", "next", null).Message!.Id);

        // The live order: the record's question line, the later message, then its resolution line.
        var lines = Lines(chat.FilePath);
        Assert.Equal(["header", "msg", "msg", "question", "msg", "resolution", "msg"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(SessionChat.Version, lines[0].GetProperty("version").GetInt32());
        Assert.Equal(["t", "ts", "sessionId", "id", "sender", "text"], lines[3].EnumerateObject().Select(p => p.Name));
        Assert.Equal((3L, "agent-1", "Which port?"), (lines[3].GetProperty("id").GetInt64(), lines[3].GetProperty("sender").GetString(), lines[3].GetProperty("text").GetString()));
        Assert.Equal(["t", "ts", "sessionId", "id", "source", "text"], lines[5].EnumerateObject().Select(p => p.Name));
        Assert.Equal((3L, "fork", "8080"), (lines[5].GetProperty("id").GetInt64(), lines[5].GetProperty("source").GetString(), lines[5].GetProperty("text").GetString()));
        Assert.Equal(Id, lines[5].GetProperty("sessionId").GetString());

        // A second resolution, an id that names no open record, and a closed chat store nothing.
        Assert.Equal("error: the session chat has no open question #3", chat.Resolve(3, "operator", "9090").Error);
        Assert.Equal("error: the session chat has no open question #4", chat.Resolve(4, "fork", "x").Error);
        Assert.Equal("error: the session chat has no open question #99", chat.Resolve(99, "fork", "x").Error);
        Assert.Throws<ArgumentOutOfRangeException>(() => chat.Resolve(3, "maybe", "x"));
        var open = chat.AddQuestion("agent-2", "Tabs?").Message!;
        chat.Close();
        var closed = chat.Resolve(open.Id, "fork", "spaces");
        Assert.Equal("error: the session chat is closed", closed.Error);
        Assert.False(closed.WriteFailed);
        Assert.Equal("error: the session chat is closed", chat.AddQuestion("agent-2", "late?").Error);
        Assert.Single(resolvedEvents);
    }

    [Fact]
    public void Records_CountTowardMaxMessages_ButAreNotLimitedByMaxMessageChars()
    {
        using var chat = New(chars: 5, messages: 3);

        Assert.Equal(1, chat.Post("main", "one", null).Message!.Id);
        Assert.Equal(2, chat.AddQuestion("agent-1", "a question longer than five characters").Message!.Id);
        Assert.Equal("error: the question text is empty", chat.AddQuestion("agent-1", " \n").Error);
        Assert.Equal(3, chat.Post("main", "two", null).Message!.Id);
        Assert.Equal("error: the session chat is full (chat.maxMessages = 3)", chat.Post("main", "three", null).Error);
        var full = chat.AddQuestion("agent-1", "another?");
        Assert.Equal("error: the session chat is full (chat.maxMessages = 3)", full.Error);
        Assert.False(full.WriteFailed);
        // A full chat still resolves the records it holds.
        Assert.Null(chat.Resolve(2, "default", "a long default option").Error);
    }

    [Fact]
    public void AddQuestion_WhenTheFolderCannotBeWritten_FailsWithoutStoringOrUsingAnId()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Folder)!);
        File.WriteAllText(Folder, "a file where the folder should be");
        using var chat = New();
        var added = 0;
        chat.MessageAdded += _ => added++;

        var result = chat.AddQuestion("agent-1", "Which port?");

        Assert.True(result.WriteFailed);
        Assert.StartsWith("error: cannot save the question record: ", result.Error);
        Assert.Null(result.Message);
        Assert.Equal(0, chat.LastId);
        Assert.Equal(0, added);
    }

    [Fact]
    public void AResolutionThatCannotBeWritten_LeavesTheRecordOpen_AndALaterOneWritesTheOpeningFirst()
    {
        var source = New();
        source.Post("main", "plan", null);
        source.AddQuestion("agent-1", "Which port?");
        source.Close();
        using var carried = SessionChat.ContinueFrom(source, NewId, Limits);
        // A folder where the new file should be: it cannot be created.
        Directory.CreateDirectory(carried.FilePath);
        var resolvedEvents = 0;
        carried.QuestionResolved += _ => resolvedEvents++;

        var failed = carried.Resolve(2, "fork", "8080");

        Assert.True(failed.WriteFailed);
        Assert.StartsWith("error: cannot save the question's resolution: ", failed.Error);
        Assert.Null(carried.Messages[1].Resolution);
        Assert.Empty(carried.ResolvedQuestions());
        Assert.Equal(0, resolvedEvents);

        Directory.Delete(carried.FilePath);
        Assert.Null(carried.Resolve(2, "fork", "8080").Error);
        Assert.Equal(["header", "msg", "question", "cursor", "resolution"], Lines(carried.FilePath).Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(1, resolvedEvents);
    }

    [Fact]
    public void ARecord_IsDeliveredOnlyOnceResolved_NeverToItsAsker_EvenAfterACursorPassedIt()
    {
        using var chat = New();
        chat.AddMember("agent-1", "asker");
        chat.AddMember("agent-2", "peer");
        chat.Post("main", "plan", null);
        chat.Post("agent-2", "started", null);
        Assert.Equal([2L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));

        chat.AddQuestion("agent-1", "Which port?");
        Assert.False(chat.HasUnread("main"));
        chat.Post("agent-2", "done", null);

        // main gets #4 only; its cursor passed the open #3, which it holds back.
        Assert.Equal([4L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
        Assert.False(chat.HasUnread("main"));
        // agent-2 reads everything, the open record included: its cursor passes #3 too.
        var read = chat.Read("agent-2", 0, 50)!;
        Assert.Equal([1L, 2L, 3L, 4L], read.Messages.Select(m => m.Id));
        Assert.Null(read.Messages[2].Resolution);
        Assert.False(chat.HasUnread("agent-2"));
        // A member that joins now holds the open record back as well.
        chat.AddMember("agent-3", "late");
        Assert.False(chat.HasUnread("agent-3"));
        Assert.Equal([1L, 2L, 4L], chat.TakeUnread("agent-1")!.Messages.Select(m => m.Id));

        chat.Resolve(3, "fork", "8080");
        chat.Post("operator", "thanks", null);

        // Each member's next boundary delivers it, before what came after; the asker never gets its own record.
        Assert.True(chat.HasUnread("main"));
        var delivered = chat.TakeUnread("main")!;
        Assert.Equal([3L, 5L], delivered.Messages.Select(m => m.Id));
        Assert.Equal("fork", delivered.Messages[0].Resolution!.Source);
        Assert.Null(chat.TakeUnread("main"));
        Assert.Equal([5L], chat.TakeUnread("agent-1")!.Messages.Select(m => m.Id));
        Assert.Null(chat.TakeUnread("agent-1"));
        Assert.Equal([3L, 5L], chat.TakeUnread("agent-3")!.Messages.Select(m => m.Id));
        // A ChatRead that returns the resolved record delivers it: it is no longer held back.
        Assert.True(chat.HasUnread("agent-2"));
        Assert.Equal([3L], chat.Read("agent-2", 2, 1)!.Messages.Select(m => m.Id));
        Assert.Equal([5L], chat.TakeUnread("agent-2")!.Messages.Select(m => m.Id));
        Assert.Null(chat.TakeUnread("agent-2"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resuming_PreservesHeldAnswersAndTheirAcknowledgmentsWithoutMovingTheCursor(bool explicitRead)
    {
        var limits = Limits with { MaxDeliveryMessages = 1 };
        using (var chat = New())
        {
            chat.AddQuestion("agent-1", "first?");
            chat.AddQuestion("agent-2", "second?");
            chat.Post("agent-1", "later", null);
            Assert.Equal(3, Assert.Single(chat.TakeUnread("main")!.Messages).Id);
            chat.Resolve(2, "fork", "two");
        }

        using (var chat = SessionChat.Open(Folder, Id, limits, out var skipped))
        {
            Assert.Equal(0, skipped);
            Assert.True(chat.HasUnread("main"));
            chat.Resolve(1, "operator", "one");
            // An explicit read can acknowledge #2 without returning #1. Automatic delivery takes #1 first.
            var page = explicitRead ? chat.Read("main", 1, 1) : chat.TakeUnread("main");
            Assert.Equal(explicitRead ? "two" : "one", Assert.Single(page!.Messages).Resolution!.Answer);
        }

        using (var chat = SessionChat.Open(Folder, Id, limits, out var skipped))
        {
            Assert.Equal(0, skipped);
            Assert.Equal(explicitRead ? "one" : "two", Assert.Single(chat.TakeUnread("main")!.Messages).Resolution!.Answer);
            Assert.Null(chat.TakeUnread("main"));
        }

        using var resumed = SessionChat.Open(Folder, Id, limits, out var badLines);
        Assert.Equal(0, badLines);
        Assert.Null(resumed.TakeUnread("main"));
        resumed.Post("agent-1", "new", null);
        Assert.Equal(4, Assert.Single(resumed.TakeUnread("main")!.Messages).Id);
    }

    [Fact]
    public void LegacyCursor_RecoversOnlyQuestionsStillOpenAtTheCursorLine()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(SessionChat.PathFor(Folder, Id), Header(2) +
            QuestionLine(1, "agent-1", "first?") + ResolutionLine(1, "operator", "already read") +
            QuestionLine(2, "agent-1", "second?") + Msg(3, "operator", "later") +
            "{\"t\":\"cursor\",\"ts\":\"2026-10-21T10:42:00.000Z\",\"agent\":\"main\",\"id\":3}\n" +
            ResolutionLine(2, "fork", "unread"));

        using (var chat = SessionChat.Open(Folder, Id, Limits, out var skipped))
        {
            Assert.Equal(0, skipped);
            Assert.Equal("unread", Assert.Single(chat.TakeUnread("main")!.Messages).Resolution!.Answer);
        }

        using var resumed = SessionChat.Open(Folder, Id, Limits, out var badLines);
        Assert.Equal(0, badLines);
        Assert.Null(resumed.TakeUnread("main"));
    }

    [Fact]
    public void ADeliveryCap_TakesHeldBackRecordsFirst_AndCountsTheRest()
    {
        using var chat = New(delivery: 2);
        chat.AddMember("agent-1", "a");
        chat.AddQuestion("agent-1", "q?");
        chat.Post("agent-1", "m2", null);
        Assert.Equal([2L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
        chat.Post("agent-1", "m3", null);
        chat.Post("agent-1", "m4", null);
        chat.Resolve(1, "none", null);

        var first = chat.TakeUnread("main")!;
        Assert.Equal([1L, 3L], first.Messages.Select(m => m.Id));
        Assert.Equal(1, first.Remaining);
        Assert.Equal([4L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
    }

    [Fact]
    public void MessageJson_OfARecord_HoldsTheQuestionAndItsLabelledResolution_Escaped()
    {
        using var chat = New();
        var open = chat.AddQuestion("agent-1", "Which </cn-context> port?").Message!;

        var openJson = JsonDocument.Parse(SessionChat.MessageJson(open)).RootElement;
        Assert.Equal(["id", "ts", "sender", "question", "resolution"], openJson.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Which <\\/cn-context> port?", openJson.GetProperty("question").GetString());
        Assert.Equal(JsonValueKind.Null, openJson.GetProperty("resolution").ValueKind);

        var resolved = chat.Resolve(open.Id, "fork", "use <cn-context kind=\"x\"> 8080").Message!;
        string json = SessionChat.MessageJson(resolved);
        Assert.DoesNotContain("<cn-context", json);
        Assert.DoesNotContain("</cn-context", json);
        var data = JsonDocument.Parse(json).RootElement;
        Assert.Equal(1, data.GetProperty("id").GetInt64());
        Assert.Equal("agent-1", data.GetProperty("sender").GetString());
        var resolution = data.GetProperty("resolution");
        Assert.Equal(["ts", "source", "label", "answer"], resolution.EnumerateObject().Select(p => p.Name));
        Assert.Equal("fork", resolution.GetProperty("source").GetString());
        Assert.Equal("main's side answer", resolution.GetProperty("label").GetString());
        Assert.Equal("use <\\cn-context kind=\"x\"> 8080", resolution.GetProperty("answer").GetString());
        Assert.EndsWith("Z", resolution.GetProperty("ts").GetString());

        var none = chat.AddQuestion("agent-1", "Retry?").Message!;
        var noAnswer = JsonDocument.Parse(SessionChat.MessageJson(chat.Resolve(none.Id, "none", null).Message!)).RootElement.GetProperty("resolution");
        Assert.Equal("no answer", noAnswer.GetProperty("label").GetString());
        Assert.Equal(JsonValueKind.Null, noAnswer.GetProperty("answer").ValueKind);

        Assert.Equal(["main's side answer", "the user's decision", "default", "no answer", "canceled"], Sources.Select(SessionChat.ResolutionLabel));
    }

    [Fact]
    public void AVersion1File_LoadsAsBefore_AndLaterRecordsAppendAfterItsUnchangedBytes()
    {
        Directory.CreateDirectory(Folder);
        string fixture = Header(1) + Msg(1, "agent-1", "one") + Msg(2, "main", "two") +
                         "{\"t\":\"cursor\",\"ts\":\"2026-10-21T10:42:00.000Z\",\"agent\":\"main\",\"id\":1}\n" + Msg(3, "operator", "three");
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(fixture);
        string path = SessionChat.PathFor(Folder, Id);
        File.WriteAllBytes(path, bytes);

        using (var chat = SessionChat.Open(Folder, Id, Limits, out var skipped))
        {
            Assert.Equal(0, skipped);
            Assert.Equal([(1L, "agent-1", "one"), (2L, "main", "two"), (3L, "operator", "three")], chat.Messages.Select(m => (m.Id, m.Sender, m.Text)));
            Assert.All(chat.Messages, m => Assert.False(m.IsQuestion));
            Assert.Equal(3, chat.LastId);
            // main's cursor came back at #1: its own #2 is not for it, #3 is.
            Assert.Equal([3L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));

            Assert.Equal(4, chat.Post("main", "four", null).Message!.Id);
            Assert.Equal(5, chat.AddQuestion("agent-1", "Which port?").Message!.Id);
            chat.Resolve(5, "fork", "8080");
        }

        byte[] after = File.ReadAllBytes(path);
        Assert.Equal(bytes, after[..bytes.Length]);
        Assert.Equal(["header", "msg", "msg", "cursor", "msg", "cursor", "msg", "question", "resolution"], Lines(path).Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(1, Lines(path)[0].GetProperty("version").GetInt32());

        using var reloaded = SessionChat.Open(Folder, Id, Limits, out var again);
        Assert.Equal(0, again);
        Assert.Equal([1L, 2L, 3L, 4L, 5L], reloaded.Messages.Select(m => m.Id));
        Assert.Equal(("fork", "8080"), (reloaded.Messages[4].Resolution!.Source, reloaded.Messages[4].Resolution!.Answer));
        Assert.Equal(6, reloaded.Post("main", "six", null).Message!.Id);
    }

    [Fact]
    public void AVersion2File_RoundTripsMessagesRecordsOfEverySourceAnOpenRecordAndMainsCursor_AlsoWhenContinued()
    {
        SessionChatMessage[] written;
        using (var chat = New())
        {
            chat.AddMember("agent-1", "a");
            chat.Post("main", "plan", ["agent-1"]);
            foreach (var source in Sources)
            {
                var id = chat.AddQuestion("agent-1", "q " + source).Message!.Id;
                chat.Post("agent-1", "after " + source, null);
                chat.Resolve(id, source, source is "none" or "canceled" ? null : "a " + source);
            }

            chat.AddQuestion("agent-1", "still open?");
            chat.Post("agent-1", "last", null);
            chat.Read("main", 0, 3);
            written = chat.Messages.ToArray();
        }

        using (var reloaded = SessionChat.Open(Folder, Id, Limits, out var skipped))
        {
            Assert.Equal(0, skipped);
            Assert.Equal(written, reloaded.Messages, Same);
            Assert.Equal(["fork", "operator", "default", "none", "canceled"], reloaded.ResolvedQuestions().Select(r => r.Resolution!.Source));
            // Main read the already resolved #2 before its cursor reached #3. The open record is not
            // delivered until resolved, but ChatRead returns it.
            var unread = reloaded.TakeUnread("main")!.Messages;
            Assert.Equal([4L, 5L, 6L, 7L, 8L, 9L, 10L, 11L, 13L], unread.Select(m => m.Id));
            Assert.Contains(reloaded.Read("main", 11, 1)!.Messages, m => m is { Id: 12, IsQuestion: true, Resolution: null });

            using var continued = SessionChat.ContinueFrom(reloaded, NewId, Limits);
            continued.Save();
        }

        using var carried = SessionChat.Open(Folder, NewId, Limits, out var carriedSkipped);
        Assert.Equal(0, carriedSkipped);
        Assert.Equal(written.Select(m => m with { SessionId = NewId }), carried.Messages, Same);
        Assert.Null(carried.TakeUnread("main"));
        Assert.Equal(14, carried.Post("main", "next", null).Message!.Id);
    }

    [Fact]
    public void BadRecordLines_AreSkippedAndCounted_AndAnUnresolvedRecordLoadsOpen()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(SessionChat.PathFor(Folder, Id),
            Header(2) +
            QuestionLine(1, "agent-1", "Q1") +
            ResolutionLine(1, "fork", "A1") +
            ResolutionLine(1, "operator", "again") + // a second resolution
            ResolutionLine(7, "fork", "x") + // names no record
            Msg(2, "main", "m") +
            ResolutionLine(2, "fork", "x") + // names a message
            QuestionLine(2, "agent-1", "dup") + // an id not above the last
            QuestionLine(3, "agent-2", "Q3") +
            ResolutionLine(3, "maybe", "x") + // an unknown source
            "{\"t\":\"resolution\",\"ts\":\"2026-10-21T10:43:00.000Z\",\"id\":3,\"source\":\"fork\",\"text\":7}\n"); // a text that is no string

        using var chat = SessionChat.Open(Folder, Id, Limits, out var skipped);

        Assert.Equal(6, skipped);
        Assert.Equal([1L, 2L, 3L], chat.Messages.Select(m => m.Id));
        Assert.Equal(("fork", "A1"), (chat.Messages[0].Resolution!.Source, chat.Messages[0].Resolution!.Answer));
        Assert.Equal(("agent-2", "Q3", true), (chat.Messages[2].Sender, chat.Messages[2].Text, chat.Messages[2].IsQuestion));
        Assert.Null(chat.Messages[2].Resolution);
        Assert.Equal([1L], chat.ResolvedQuestions().Select(r => r.Id));
        // No cursor line: main gets the resolved record and the message from others; the open record never.
        Assert.Equal([1L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
        Assert.Equal(4, chat.Post("main", "next", null).Message!.Id);
    }

    [Fact]
    public void HighestAgentNumber_CountsTheAskersOfRecords()
    {
        using var chat = New();
        chat.AddQuestion("agent-4", "q?");

        Assert.Equal(4, chat.HighestAgentNumber);
    }

    [Fact]
    public void PostWithSkipMainDelivery_SkipsMainAndAdvancesCursorWhenNothingEarlierUnread_WhileChildrenStillReceiveIt()
    {
        using var chat = New();
        chat.AddMember("agent-1", "worker");
        var op = chat.Post(SessionChat.OperatorSender, "status?", null, skipMainDelivery: true).Message!;

        // Main does not get it via TakeUnread, and its cursor moved past it (persisted for resume).
        Assert.False(chat.HasUnread(SessionChat.MainAgent));
        Assert.Null(chat.TakeUnread(SessionChat.MainAgent));
        // agent-1 still receives it.
        Assert.Equal([op.Id], chat.TakeUnread("agent-1")!.Messages.Select(m => m.Id));

        chat.Close();
        using var reopened = SessionChat.Open(Folder, Id, Limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.False(reopened.HasUnread(SessionChat.MainAgent));
    }

    [Fact]
    public void SkipMainDelivery_DoesNotSkipEarlierUnreadChildMessages()
    {
        using var chat = New();
        chat.AddMember("agent-1", "worker");
        var childMsg = chat.Post("agent-1", "found something", null).Message!;
        var opMsg = chat.Post(SessionChat.OperatorSender, "@main quick question", ["main"], skipMainDelivery: true).Message!;

        // Main still receives agent-1's message, and skips only the operator message.
        Assert.True(chat.HasUnread(SessionChat.MainAgent));
        Assert.Equal([childMsg.Id], chat.TakeUnread(SessionChat.MainAgent)!.Messages.Select(m => m.Id));
        Assert.False(chat.HasUnread(SessionChat.MainAgent));
        Assert.Null(chat.TakeUnread(SessionChat.MainAgent));
        Assert.Equal(opMsg, chat.MessageById(opMsg.Id));
    }

    [Fact]
    public void HasPostedAfter_AndRecentThrough_TrackRepliesAndHistoryWindow()
    {
        using var chat = New();
        chat.AddMember("agent-1", "worker");
        var m1 = chat.Post(SessionChat.OperatorSender, "@agent-1 status?", ["agent-1"]).Message!;
        chat.AddQuestion("agent-1", "Which port?");
        Assert.False(chat.HasPostedAfter("agent-1", m1.Id));

        var m3 = chat.Post("agent-1", "working on it", null).Message!;
        var m4 = chat.Post("main", "ok", null).Message!;
        Assert.True(chat.HasPostedAfter("agent-1", m1.Id));
        Assert.False(chat.HasPostedAfter("agent-1", m3.Id));

        Assert.Equal([2L, 3L], chat.RecentThrough(m3.Id, 2).Select(m => m.Id));
        Assert.Equal([1L, 2L, 3L, 4L], chat.RecentThrough(m4.Id, 10).Select(m => m.Id));
        Assert.Empty(chat.RecentThrough(0, 5));
        Assert.Null(chat.MessageById(999));
    }
}
