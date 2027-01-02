using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ChatClaimsTests : IDisposable
{
    private readonly SessionChat _chat = new(Directory.CreateTempSubdirectory("cn-claims-").FullName, "root", new SessionChatLimits(100, 10, 5));
    private readonly ChatClaims _claims = new();

    public ChatClaimsTests()
    {
        _chat.AddMember("agent-1", "first");
        _chat.AddMember("agent-2", "second");
    }

    public void Dispose()
    {
        _chat.Dispose();
        Directory.Delete(_chat.Folder, recursive: true);
    }

    private string Change(string agent, string action, string path = "src/file.cs", string? to = null) =>
        _claims.Change(agent, action, path, to, _chat);

    [Fact]
    public void OnlyTheOwnerCanReleaseOrTransfer_EvenWhenMainIsTheContender()
    {
        Assert.Empty(_claims.Summary());
        Assert.StartsWith("error:", Change("agent-1", "release"));
        Assert.StartsWith("error:", Change("agent-1", "transfer", to: "main"));
        Assert.StartsWith("claimed", Change("agent-1", "claim", @".\src//old\.././file.cs"));
        Assert.StartsWith("claimed", Change("agent-1", "claim"));
        Assert.Equal("File claims (advisory): {\"src/file.cs\":\"agent-1\"}", _claims.Summary());

        var conflict = Change("main", "claim");
        Assert.StartsWith("error:", conflict);
        Assert.Contains("agent-1", conflict);
        Assert.StartsWith("error:", Change("main", "release"));
        Assert.StartsWith("error:", Change("main", "transfer", to: "agent-2"));
        Assert.StartsWith("transferred", Change("agent-1", "transfer", to: "@main"));
        Assert.StartsWith("error:", Change("agent-1", "release"));
        Assert.StartsWith("released", Change("main", "release", @"src\file.cs"));
        Assert.Empty(_claims.Summary());
        Assert.StartsWith("claimed", Change("agent-2", "claim"));
        Assert.Empty(_chat.Messages);
        Assert.False(File.Exists(_chat.FilePath));
    }

    [Theory]
    [InlineData("transfer", null)]
    [InlineData("transfer", "operator")]
    [InlineData("transfer", "agent-999")]
    [InlineData("transfer", "main")]
    [InlineData("release", "agent-1")]
    [InlineData("claim", "agent-1")]
    [InlineData("assign", "agent-1")]
    public void BadArgumentsDoNotChangeOwnership(string action, string? to)
    {
        Change("main", "claim");
        var before = _claims.Summary();
        Assert.StartsWith("error:", Change("main", action, to: to));
        Assert.Equal(before, _claims.Summary());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("src/")]
    [InlineData(@"src\.")]
    [InlineData("src/sub/..")]
    [InlineData("../outside")]
    [InlineData(@"src\..\..\outside")]
    [InlineData("/absolute")]
    [InlineData(@"\absolute")]
    [InlineData(@"\\host\share\file")]
    [InlineData(@"C:\absolute")]
    [InlineData("C:relative")]
    [InlineData("~/file")]
    [InlineData("src/**/*.cs")]
    [InlineData("src/a?.cs")]
    [InlineData("src/[ac].cs")]
    [InlineData("src/{a,c}.cs")]
    [InlineData("file\nagent-1")]
    [InlineData("file\u001b[0m")]
    [InlineData("file\u202e.cs")]
    [InlineData("file\u2028.cs")]
    public void RequiresOneConcreteProjectRelativeFile(string path)
    {
        Assert.StartsWith("error:", Change("main", "claim", path));
        Assert.Empty(_claims.Summary());
    }

    [Fact]
    public void SummaryQuotesPathsAndUsesProjectCaseRules()
    {
        const string file = "a, \"b\".txt";
        Change("main", "claim", file);
        var differentCase = Change("agent-1", "claim", file.ToUpperInvariant());
        Assert.StartsWith(ProjectPaths.IgnoreCase ? "error:" : "claimed", differentCase);
        var summary = _claims.Summary();
        using var owners = JsonDocument.Parse(summary[summary.IndexOf('{')..]);
        Assert.Equal("main", owners.RootElement.GetProperty(file).GetString());
    }

    [Fact]
    public async Task ChatReadPagesClaimsInPathOrderWithoutRepeatingMessagesOrChangingTheCursor()
    {
        var room = new ChatRoom(_chat, 0, CancellationToken.None);
        var read = ChatTools.Read("main", () => room);
        Assert.Equal(0, read.JsonSchema.GetProperty("properties").GetProperty("claims_offset").GetProperty("minimum").GetInt32());
        Assert.StartsWith("posted", room.Post("agent-1", "check build", null, request: true));
        Assert.StartsWith("posted", room.Post("agent-1", "second", null));
        foreach (var n in Enumerable.Range(0, 205).Reverse())
        {
            Assert.StartsWith("claimed", room.Claims.Change("main", "claim", $"f{n:D3}", null, _chat));
        }

        var first = Assert.IsType<string>(await read.InvokeAsync(new AIFunctionArguments { ["claims_offset"] = 0 }));
        Assert.StartsWith("File claims (advisory): {\"f000\":\"main\"", first);
        Assert.Contains("f049", first);
        Assert.DoesNotContain("f050", first);
        Assert.Contains("claims_offset 50", first);
        Assert.DoesNotContain("Agents:", first);
        Assert.DoesNotContain("Open requests", first);
        Assert.DoesNotContain("check build", first);
        var page = Assert.IsType<string>(await read.InvokeAsync(new AIFunctionArguments
        {
            ["claims_offset"] = JsonElement.Parse("5e1"), ["after_id"] = 1, ["limit"] = 2
        }));
        Assert.Equal("File claims (advisory): {\"f050\":\"main\",\"f051\":\"main\"}\n… 153 more file claims; call ChatRead with claims_offset 52", page);
        Assert.Contains("claims_offset 200", room.Read("main", 0, int.MaxValue, claimsOffset: 0));
        Assert.Equal("File claims (advisory): {\"f204\":\"main\"}", room.Read("main", 0, 50, claimsOffset: 204));
        Assert.Equal("No file claims on this page.", room.Read("main", 0, 50, claimsOffset: int.MaxValue));
        Assert.Equal([1L, 2L], _chat.TakeUnread("main")!.Messages.Select(m => m.Id));

        var preview = room.Read("main", 0, 1);
        Assert.Contains("f009", preview);
        Assert.DoesNotContain("f010", preview);
        Assert.Contains("claims_offset 10", preview);
        Assert.Contains("check build", preview);
        Assert.Contains("after_id 1", preview);
        Assert.DoesNotContain("File claims", room.Read("main", 1, 1));
        Assert.DoesNotContain("File claims", room.Read("main", 1, 1, requestsOnly: true));
        _chat.Close();
        Assert.Contains("closed", room.Read("main", 0, 1, claimsOffset: 0));
    }

    [Fact]
    public async Task InvalidClaimPagesNeverFallBackToReadingMessages()
    {
        var room = new ChatRoom(_chat, 0, CancellationToken.None);
        var read = ChatTools.Read("main", () => room);
        Assert.StartsWith("posted", room.Post("agent-1", "unread", null));
        foreach (var value in new object?[] { null, -1, 1.5, "x", 2147483648L })
        {
            var args = new AIFunctionArguments { ["claims_offset"] = value };
            Assert.StartsWith("error: claims_offset", Assert.IsType<string>(await read.InvokeAsync(args)));
        }

        var conflict = new AIFunctionArguments { ["claims_offset"] = 0, ["requests_only"] = true };
        Assert.StartsWith("error: claims_offset", Assert.IsType<string>(await read.InvokeAsync(conflict)));
        Assert.True(_chat.HasUnread("main"));
    }

    [Fact]
    public void OversizePathsStayOutOfThePreviewButAreAvailableOnTheClaimsPage()
    {
        var path = new string('a', 2000);
        Assert.StartsWith("claimed", Change("main", "claim", path));
        Assert.DoesNotContain(path, _claims.Summary());
        Assert.Contains("claims_offset 0", _claims.Summary());
        Assert.Contains(path, _claims.Summary(0));
    }

    [Fact]
    public void OnlyTransitionsRefreshAndEnterRoomLocalHistory()
    {
        var changes = new List<long>();
        _claims.Changed += () => changes.Add(_claims.ReadReview().Changes);
        var receipt = Change("agent-1", "claim", @".\src//old\.././file.cs");
        Assert.Equal(receipt, Change("agent-1", "claim"));
        Assert.StartsWith("error:", Change("main", "claim"));
        Assert.StartsWith("transferred", Change("agent-1", "transfer", to: "@main"));
        Assert.StartsWith("released", Change("main", "release"));
        Assert.StartsWith("error:", Change("main", "release"));
        Assert.Equal([1L, 2L, 3L], changes);
        var snapshot = _claims.ReadReview();
        Assert.Empty(snapshot.Active);
        Assert.Equal(["release", "transfer", "claim"], snapshot.Recent.Select(r => r.Action));
        Assert.All(snapshot.Recent, r => Assert.Equal("src/file.cs", r.Path));
        Assert.Equal(["main", "agent-1", null], snapshot.Recent.Select(r => r.PreviousOwner));
        Assert.Equal([null, "main", "agent-1"], snapshot.Recent.Select(r => r.NewOwner));
        Assert.Empty(_chat.Messages);
        Assert.False(File.Exists(_chat.FilePath));
    }

    [Fact]
    public void CountsIncludeEvictedHistoryButOnlyActiveOwnersKeepFullPaths()
    {
        var prefix = new string('a', 254) + "🌞";
        for (var i = 1; i <= 80; i++) Change("main", "claim", $"{prefix}/{i:D2}");
        var snapshot = _claims.ReadReview();
        Assert.Equal(80, snapshot.Total);
        Assert.Equal(32, snapshot.Active.Count);
        Assert.Equal(80, snapshot.Changes);
        Assert.Equal(Enumerable.Range(61, 20).Reverse().Select(i => (long)i), snapshot.Recent.Select(r => r.Sequence));
        Assert.All(snapshot.Recent, r => Assert.Equal(new string('a', 254) + "…", r.Path));
        Assert.Equal("main", _claims.Owner(prefix + "/01"));
        Assert.Empty(new ChatRoom(_chat, 0, default).Claims.ReadReview().Recent);
    }

    [Fact]
    public void ClaimsBelongToOneLiveRoom()
    {
        Assert.StartsWith("error:", Change("operator", "claim"));
        Assert.StartsWith("claimed", Change("main", "claim"));
        _chat.Close();
        Assert.StartsWith("error:", Change("main", "release"));
        Assert.Empty(new ChatClaims().Summary());
    }

    [Fact]
    public async Task SimultaneousClaimsOnTheSameFileHaveOneWinner()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agents = Enumerable.Range(1, 24).Select(i => $"agent-{i}").ToArray();
        foreach (var agent in agents)
            _chat.AddMember(agent, "contender");

        var attempts = agents.Select(async agent =>
        {
            await start.Task;
            return (agent, result: Change(agent, "claim", $"src/{agent}/../file.cs"));
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts);

        var winner = Assert.Single(results, attempt => attempt.result.StartsWith("claimed", StringComparison.Ordinal));
        foreach (var loser in results.Where(attempt => attempt.agent != winner.agent))
        {
            Assert.StartsWith("error:", loser.result);
            Assert.Contains($"by {winner.agent};", loser.result);
        }
        Assert.StartsWith("released", Change(winner.agent, "release"));
        Assert.Empty(_claims.Summary());
    }
}
