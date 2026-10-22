using System.Text.Json;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>
/// The session chat store: posts and every rejected post, ids, roster and mentions, cursors and unread delivery with its
/// cap, reads, escaping, the file (lazy creation, its .gitignore, header, msg and cursor lines), loading (torn and bad
/// lines, the main cursor) and the closed chat.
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
        Assert.Equal(1, lines[0].GetProperty("version").GetInt32());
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

    [Fact]
    public void TheFile_CanBeReadWhileTheChatHoldsIt()
    {
        using var chat = New();
        chat.Post("main", "hi", null);

        using var reader = new FileStream(chat.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.True(reader.Length > 0);
    }
}
