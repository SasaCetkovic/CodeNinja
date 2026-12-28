using CodeNinja.Cli;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

public sealed class SessionChatRequestTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-requests-").FullName;
    private readonly SessionChatLimits _limits = new(4000, 500, 2);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ReadAndDeliverySnapshotOpenIdsBeforeLaterPostsAndNeverReturnAClosedPage()
    {
        using var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "docs");
        chat.Post("agent-1", "docs", null, request: true);
        var delivery = chat.TakeUnread("main")!;
        var page = chat.Read("main", 0, 5)!;
        chat.Post("agent-1", "done", null, resolves: 1);
        chat.Post("agent-1", "other", null, request: true);
        Assert.Equal([1L], delivery.OpenRequestIds);
        Assert.Equal([1L], page.OpenRequestIds);
        Assert.Single(page.Messages);
        Assert.Equal([3L], chat.Read("main", 0, 5)!.OpenRequestIds);
        Assert.Equal(3, Assert.Single(chat.Read("main", 0, 0, requestsOnly: true)!.Messages).Id);
        chat.Close();
        Assert.Null(chat.Read("main", 0, 5, requestsOnly: true));
        Assert.Null(chat.TakeUnread("main", startOfTurn: true));
    }

    [Fact]
    public void UnlimitedDefaultStillBoundsEachPageAndReminderAndAllowsLateQuestionsAndResolutions()
    {
        var settings = new CodeNinja.Config.ChatSettings();
        var limits = new SessionChatLimits(settings.EffectiveMaxMessageChars, settings.EffectiveMaxMessages, settings.EffectiveMaxDeliveryMessages);
        using var chat = new SessionChat(_root, "root", limits);
        chat.AddMember("agent-1", "docs");
        for (var i = 1; i <= 501; i++)
        {
            Assert.Null(chat.Post("agent-1", "update", null, request: i <= 25).Error);
        }
        Assert.Equal(502, chat.AddQuestion("agent-1", "which test?").Message!.Id);
        Assert.Equal(503, chat.Post("main", "done", null, resolves: 1).Message!.Id);
        var delivery = chat.TakeUnread("main")!;
        Assert.Equal(20, delivery.Messages.Count);
        Assert.Equal(481, delivery.Remaining);
        var room = new ChatRoom(chat, 0, CancellationToken.None);
        Assert.Contains("#21, …", room.Read("main", 500, 2));
        var requestPage = chat.Read("main", 20, 2, requestsOnly: true)!;
        Assert.Equal([21L, 22L], requestPage.Messages.Select(m => m.Id));
        Assert.Equal(3, requestPage.Remaining);
    }

    [Fact]
    public void PendingRequestsSurviveReadingPagingResumeAndHandoffWithoutBecomingUnreadAgain()
    {
        using (var chat = new SessionChat(_root, "root", _limits))
        {
            chat.AddMember("agent-1", "test");
            var room = new ChatRoom(chat, 0, CancellationToken.None);
            chat.Post("agent-1", "update", ["main"]);
            chat.Post("agent-1", "fix docs", ["@main"], request: true);
            chat.Post("agent-1", "another update", null);
            chat.Post("agent-1", "check build", null, request: true);
            var first = room.Read("main", 0, 1, requestsOnly: true);
            Assert.Contains("fix docs", first);
            Assert.Contains("after_id 2 and requests_only=true", first);
            Assert.DoesNotContain("update", first);
            Assert.Contains("check build", room.Read("main", 2, 1, requestsOnly: true));
            Assert.Equal([1L, 2L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
            Assert.Contains("Open requests for main: #2, #4.", room.TakeDeliveryBlock("main"));
            Assert.Null(room.TakeDeliveryBlock("main"));
            Assert.Null(chat.Post("agent-1", "docs already fixed", null, resolves: 2).Error);
            Assert.Contains("Open requests for main: #4.", room.TakeDeliveryBlock("main"));
        }

        using var restored = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Null(restored.TakeUnread("main"));
        Assert.Equal(4, Assert.Single(restored.OpenRequests()).Id);
        using (var carried = SessionChat.ContinueFrom(restored, "next", _limits)) carried.Save();
        using var next = SessionChat.Open(_root, "next", _limits, out skipped);
        Assert.Equal(0, skipped);
        var nextRoom = new ChatRoom(next, 0, CancellationToken.None);
        Assert.Contains("Open requests for main: #4.", nextRoom.TakeDeliveryBlock("main", startOfTurn: true));
        Assert.False(next.HasUnread("main"));
        Assert.Null(next.Post("main", "verified", null, resolves: 4).Error);
        Assert.Null(nextRoom.TakeDeliveryBlock("main", startOfTurn: true));
        Assert.Empty(next.OpenRequests());
    }

    [Fact]
    public void OnlyMainAndTheAskerCanCloseAnOpenRequestAndExactlyOneWins()
    {
        using var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "test");
        chat.AddMember("agent-2", "docs");
        Assert.NotNull(chat.Post("main", "invalid", null, request: true).Error);
        Assert.NotNull(chat.Post("agent-1", "missing", null, resolves: 1).Error);
        chat.Post("agent-1", "status", ["main"]);
        chat.Post("agent-1", "need docs", null, request: true);
        Assert.NotNull(chat.Post("main", "not a request", null, resolves: 1).Error);
        Assert.NotNull(chat.Post("agent-2", "invalid", null, resolves: 2).Error);
        Assert.NotNull(chat.Post("agent-1", "ambiguous", null, request: true, resolves: 2).Error);
        Assert.NotNull(chat.Post("main", "", null, resolves: 2).Error);
        Assert.Equal(2, Assert.Single(chat.OpenRequests()).Id);
        Parallel.Invoke(() => chat.Post("main", "done", null, resolves: 2), () => chat.Post("agent-1", "withdrawn", null, resolves: 2));
        Assert.Empty(chat.OpenRequests());
        Assert.Equal(3, chat.LastId);
        Assert.Equal(2, chat.Messages[^1].Resolves);
    }

    [Fact]
    public void ForkTargetsAreStructuredNotGuessedAndDoNotWakeOrCloseRequests()
    {
        using (var chat = new SessionChat(_root, "root", _limits))
        {
            var room = new ChatRoom(chat, 1, CancellationToken.None);
            foreach (var id in new[] { "agent-1", "agent-2" })
            {
                chat.AddMember(id, "task");
                room.Scheduler.AddChild(id, (_, _) => Task.CompletedTask);
                room.Scheduler.EndRun(id);
            }
            var first = chat.Post("agent-1", "docs", null, request: true).Message!;
            var second = chat.Post("agent-2", "build", ["main"]).Message!;
            var third = chat.Post("agent-1", "more", ["main"]).Message!;
            var reply = chat.PostAgentReply("@agent-99: try this", [first, second, third]).Message!;
            Assert.Equal(["agent-1", "agent-2"], reply.Mentions);
            Assert.Equal([1L, 2L, 3L], reply.ReplyToIds);
            Assert.Single(chat.OpenRequests());
            // No second wake slot was needed for the reply, even for an idle child.
            room.Scheduler.RootWakes = true;
            room.Scheduler.BeginRun("main");
            chat.Post("agent-1", "next", ["main"]);
            Assert.True(room.Scheduler.TryTakeRootFork());
        }
        using var restored = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        var saved = restored.MessageById(4)!;
        Assert.Equal(["agent-1", "agent-2"], saved.Mentions);
        Assert.Contains("\"replyToIds\":[1,2,3]", SessionChat.MessageJson(saved));
        Assert.Single(restored.OpenRequests());
    }
}
