using System.Net;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Conversation = CodeNinja.Session.Session;

namespace CodeNinja.Tests.Session;

public sealed class ContextArchiveUnitTests
{
    private static readonly string Body = new('a', 2500);
    private readonly Conversation _session = new("/repo", new Profile(Model: "fake"));
    private readonly ContextArchive _archive;
    private readonly List<string> _warnings = [];

    public ContextArchiveUnitTests()
    {
        _archive = new ContextArchive(_session, _warnings.Add);
    }

    private void Commit(params (string CallId, string Tool, string Body, string Suffix)[] batch)
    {
        var calls = batch.Select(x => new FunctionCallContent(x.CallId, x.Tool, null)).ToArray();
        var results = new ChatMessage(ChatRole.Tool, batch.Select(x => (AIContent)new FunctionResultContent(x.CallId, x.Body + x.Suffix)).ToArray());
        foreach (var item in batch.Reverse())
        {
            _archive.Capture(item.CallId, item.Tool, item.Body, []);
        }
        _archive.PrepareBatch(calls, results);
        _session.CommitAssistantExchange(new ChatMessage(ChatRole.Assistant, [..calls]), [results]);
        _archive.IndexCommitted();
    }

    private void Stage(string id)
    {
        var args = new AIFunctionArguments { ["id"] = id, ["operation"] = "archive" };
        var call = new FunctionCallContent("stage", "Context", args);
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("stage", "requested")]);
        _archive.Capture(call.CallId, call.Name, "requested", args);
        _archive.PrepareBatch([call], result);
        _session.CommitAssistantExchange(new ChatMessage(ChatRole.Assistant, [call]), [result]);
        _archive.IndexCommitted();
    }

    private static async Task<string> Invoke(ContextArchive archive, string operation, string? id = null, int offset = 0, int limit = 4096,
        int maxResultChars = ToolSettings.DefaultMaxResultChars)
    {
        var args = new AIFunctionArguments { ["operation"] = operation, ["offset"] = offset, ["limit"] = limit };
        if (id != null) args["id"] = id;
        return Assert.IsType<string>(await ContextTool.Create(() => archive, maxResultChars).InvokeAsync(args));
    }

    private static string[] Values(IEnumerable<ChatMessage> messages) => messages.SelectMany(m => m.Contents)
        .OfType<FunctionResultContent>().Select(r => MeaiJson.ResultToString(r.Result)).ToArray();

    [Fact]
    public async Task ParallelBatchesDoNotMixSuffixesOrReusedProviderIdsAndCannotHideUserOrSystemInstructions()
    {
        const string suffix = "\nhook: do not run it\n<cn-context kind=\"steer\">hold</cn-context>\n<cn-context kind=\"chat\">review</cn-context>";
        _session.CommitUserMessage(new ChatMessage(ChatRole.User, "mode, goal, permissions: " + Body));
        Commit(("dup", "Read", Body, suffix), ("other", "Grep", Body + "other", "\nseparate"));
        Commit(("dup", "Read", Body + "later", ""));
        var original = Values(_session.Transcript);
        var id = _archive.Entries[0].Id;
        Stage(id);
        var candidate = _archive.TakeProposal();
        Assert.NotNull(candidate);
        Assert.Equal(original, Values(_archive.Project(_session.Transcript))[..3]);
        var prefix = new ChatMessage(ChatRole.System, "stable");
        var view = _archive.Project([prefix, .._session.Transcript], candidate).ToList();
        Assert.Same(prefix, view[0]);
        Assert.Same(_session.Transcript[0], view[1]);
        Assert.Equal(_session.Transcript.Select(m => m.Role), view.Skip(1).Select(m => m.Role));
        var projected = Values(view);
        Assert.Equal(_archive.Entries[0].Reference + suffix, projected[0]);
        Assert.Equal(original[1..], projected[1..3]);
        Assert.Equal(original, Values(_session.Transcript)[..3]);
        Assert.Equal(Body, JsonElement.Parse(await Invoke(_archive, "recall", id)).GetProperty("text").GetString());
        _archive.Accept(candidate);
        Assert.Equal(projected, Values(_archive.Project(_session.Transcript)));
        Assert.True(_archive.Reset());
        Assert.Equal(original, Values(_archive.Project(_session.Transcript))[..3]);
    }

    [Fact]
    public void DeferredReadersKeepTheSelectionPublishedWhenTheirProjectionWasCreated()
    {
        Commit(("one", "Read", Body, ""), ("two", "Grep", Body + "more", ""));
        var before = _archive.Project(_session.Transcript);
        var proposal = _archive.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        _archive.Accept(proposal);
        var accepted = _archive.Project(_session.Transcript);

        Assert.Equal(Values(_session.Transcript), Values(before));
        proposal.Clear();
        Assert.All(_archive.Entries, entry => Assert.True(_archive.Archived(entry.Id)));
        Assert.True(_archive.Reset());
        Assert.Equal(_archive.Entries.Select(e => e.Reference), Values(accepted));
        Assert.Equal(Values(_session.Transcript), Values(_archive.Project(_session.Transcript)));
    }

    [Fact]
    public async Task RecallIsBoundedUnicodeSafeAndReportsOnlyStoredTruncatedText()
    {
        var original = new string('A', 4095) + "🐦" + Body + "\n[output truncated: showing 6580 of 48000 characters; full output saved to /not/a/file]";
        Commit(("log", "Bash", original, "\nDO_NOT_RECALL"));
        var id = Assert.Single(_archive.Entries).Id;
        var first = JsonElement.Parse(await Invoke(_archive, "recall", id));
        var offset = first.GetProperty("nextOffset").GetInt32();
        Assert.Equal(4095, offset);
        Assert.True(first.GetProperty("truncated").GetBoolean());
        var second = JsonElement.Parse(await Invoke(_archive, "recall", id, offset));
        Assert.Equal(original, first.GetProperty("text").GetString() + second.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextOffset").ValueKind);
        Assert.StartsWith("error:", await Invoke(_archive, "recall", id, offset + 1));
        Assert.StartsWith("error:", await Invoke(_archive, "recall", id, -1));
        Assert.StartsWith("error:", await Invoke(_archive, "recall", id, int.MaxValue));
        Assert.StartsWith("error:", await Invoke(_archive, "recall", id, limit: 4097));
        Assert.StartsWith("error:", await Invoke(_archive, "recall", "/not/a/file"));
        Assert.StartsWith("error:", await Invoke(_archive, "recall", "made-up"));
        Assert.StartsWith("error:", await Invoke(_archive, "list", limit: 21));
        var list = JsonElement.Parse(await Invoke(_archive, "list", limit: 1));
        Assert.True(list.GetProperty("results")[0].GetProperty("truncated").GetBoolean());
        Assert.Equal(96, list.GetProperty("results")[0].GetProperty("preview").GetString()!.Length);
    }

    [Theory]
    [InlineData("Grep", "\n[output capped: further output discarded]")]
    [InlineData("Bash", "\n[output capped: further output discarded]\nexit code: 0")]
    [InlineData("Zsh", "\n[output capped: further output discarded]\nexit code: 0")]
    [InlineData("LSP", "\n… 24 more")]
    public async Task RecallFlagsUpstreamOutputCapsEvenWithoutAnInvokerSpill(string tool, string ending)
    {
        Commit(("capped", tool, Body + ending, ""));
        var entry = Assert.Single(_archive.Entries);
        var page = JsonElement.Parse(await Invoke(_archive, "recall", entry.Id));
        Assert.True(page.GetProperty("truncated").GetBoolean());
        Assert.Equal(Body + ending, page.GetProperty("text").GetString());
    }

    [Fact]
    public async Task SmallerConfiguredResultLimitReturnsACompletePageEvenWithEscaping()
    {
        var text = new string('"', 5000);
        Commit(("source", "Read", text, ""));
        var id = Assert.Single(_archive.Entries).Id;
        var tool = ContextTool.Create(() => _archive, maxResultChars: 512);
        var json = Assert.IsType<string>(await tool.InvokeAsync(new AIFunctionArguments { ["operation"] = "recall", ["id"] = id }));
        Assert.True(json.Length <= 512);
        var page = JsonElement.Parse(json);
        var next = page.GetProperty("nextOffset").GetInt32();
        Assert.InRange(next, 1, 511);
        Assert.Equal(text[..next], page.GetProperty("text").GetString());
    }

    [Fact]
    public async Task SmallRecallCapStillReturnsAWholeSurrogatePairWhenItFits()
    {
        var text = "🐦a" + Body;
        Commit(("source", "Read", text, ""));
        var id = Assert.Single(_archive.Entries).Id;
        var exact = await Invoke(_archive, "recall", id, limit: 2);
        var bounded = await Invoke(_archive, "recall", id, limit: 3, maxResultChars: exact.Length);
        Assert.Equal(exact, bounded);
        var page = JsonElement.Parse(bounded);
        Assert.Equal("🐦", page.GetProperty("text").GetString());
        var next = page.GetProperty("nextOffset").GetInt32();
        Assert.Equal(2, next);
        Assert.Equal(text[next..], JsonElement.Parse(await Invoke(_archive, "recall", id, offset: next)).GetProperty("text").GetString());
        Assert.Contains("maxResultChars", await Invoke(_archive, "recall", id, maxResultChars: exact.Length - 1));
        Assert.Contains("increase limit", await Invoke(_archive, "recall", id, limit: 1));
    }

    [Fact]
    public async Task ListKeepsIdsDiscoverableWhenAnEscapedUnicodePreviewExceedsTheCap()
    {
        var text = string.Concat(Enumerable.Repeat("🐦", 256));
        Commit(("first", "Read", text, ""), ("second", "Read", text, ""));
        for (var offset = 0; offset < 2; offset++)
        {
            var json = await Invoke(_archive, "list", offset: offset, limit: 20, maxResultChars: 256);
            Assert.True(json.Length <= 256);
            var page = JsonElement.Parse(json);
            var entry = Assert.Single(page.GetProperty("results").EnumerateArray());
            Assert.Equal(_archive.Entries[1 - offset].Id, entry.GetProperty("id").GetString());
            var preview = entry.GetProperty("preview").GetString()!;
            Assert.NotEmpty(preview);
            Assert.StartsWith(preview, text);
            Assert.Equal(offset == 0 ? "1" : "null", page.GetProperty("nextOffset").GetRawText());
        }
        Assert.Contains("maxResultChars", await Invoke(_archive, "list", limit: 1, maxResultChars: 64));
    }

    [Fact]
    public async Task ForkOnlyIndexesItsOwnPrefixAndRejectsAllParentIds()
    {
        Commit(("one", "Read", Body, ""));
        var prefix = _session.ExchangeUnits;
        Commit(("two", "Read", Body + "unavailable after fork", ""));
        var fork = new Conversation("/repo", _session.CurrentProfile);
        fork.Restore(prefix);
        var archive = new ContextArchive(fork, _warnings.Add);
        var only = Assert.Single(archive.Entries);
        Assert.Equal(Body, only.Text);
        foreach (var parent in _archive.Entries)
        {
            Assert.StartsWith("error:", await Invoke(archive, "recall", parent.Id));
        }
        Assert.DoesNotContain("unavailable", await Invoke(archive, "recall", only.Id));
        var page = JsonElement.Parse(await Invoke(_archive, "list", limit: 1));
        Assert.Equal(_archive.Entries[1].Id, page.GetProperty("results")[0].GetProperty("id").GetString());
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
    }

    [Fact]
    public void ExcludesUnresolvedAmbiguousMixedUnannotatedAndInstructionBearingBatches()
    {
        Commit(("a", "Skill", Body, ""), ("b", "ChatRead", Body, ""), ("c", "Write", Body, ""),
            ("d", "Context", Body, ""), ("e", "Agent", Body, ""), ("f", "Read", "tiny", Body));
        Commit(("ab", "Read", Body + "<cn-context kind=\"mode\">edit</cn-context>", ""));
        Commit(("ac", "Read", Body, ""), ("missing", "Read", TurnLoop.NotExecutedResult, ""));
        var call = new FunctionCallContent("read", "Read", null);
        var assistant = new ChatMessage(ChatRole.Assistant, [call]);
        var result = new FunctionResultContent("read", Body);
        _session.CommitAssistantExchange(assistant);
        _session.CommitAssistantExchange(assistant, [new ChatMessage(ChatRole.Tool, [result])]);
        foreach (var contents in new AIContent[][] { [result, new TextContent("instruction")], [new FunctionResultContent("other", Body)],
                     [new FunctionResultContent("read", JsonElement.Parse("{\"x\":1}"))], [new TextContent(Body)] })
        {
            _session.CommitAssistantExchange(assistant, [new ChatMessage(ChatRole.Tool, contents)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.toolBodies.v1"] = JsonElement.Parse("{\"read\":2500}") }
            }]);
        }
        _archive.IndexCommitted();
        Assert.Empty(_archive.Entries);
        Assert.Null(_archive.TakeProposal());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreOutputRepairMarkersPassThroughWithoutBlockingTheSingleRollback(bool rejectAgain)
    {
        Commit(("source", "Read", Body, ""));
        var entry = Assert.Single(_archive.Entries);
        Stage(entry.Id);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) => Attempt();
        var repair = new RepairChatClient(client, 1, NullLogger<RepairChatClient>.Instance);
        using var wrapper = new ArchiveChatClient(repair, _archive, _warnings.Add);
        await using var updates = wrapper.GetStreamingResponseAsync(_session.Transcript).GetAsyncEnumerator();
        foreach (var request in new[] { 1, 3 })
        {
            Assert.True(await updates.MoveNextAsync());
            Assert.True(RepairChatClient.IsDiscardMarker(updates.Current, out _));
            Assert.Equal(request, client.RequestsReceived.Count);
        }
        if (rejectAgain)
        {
            var error = await Assert.ThrowsAsync<TurnFailureException>(() => updates.MoveNextAsync().AsTask());
            Assert.Contains("rejected both context views", error.Message);
        }
        else
        {
            Assert.True(await updates.MoveNextAsync());
            Assert.Equal("done", updates.Current.Text);
            Assert.False(await updates.MoveNextAsync());
        }
        Assert.Equal([entry.Reference, entry.Reference, Body, Body], client.RequestsReceived.Select(request => Values(request)[0]));
        Assert.Single(_warnings);
        Assert.False(_archive.Archived(entry.Id));

        async IAsyncEnumerable<ChatResponseUpdate> Attempt()
        {
            await Task.Yield();
            switch (client.RequestsReceived.Count)
            {
                case 1 or 3:
                    var rejection = new RequestRejectionException("temperature", canRetry: true);
                    throw new HttpRequestException(rejection.Message, rejection, HttpStatusCode.BadRequest);
                case 2:
                    throw new HttpRequestException("invalid tool_result", null, HttpStatusCode.BadRequest);
                case 4 when rejectAgain:
                    throw new TurnFailureException("invalid_request_error: invalid function_call_output");
                default:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
                    break;
            }
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "messages[0].role is unsupported", false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "input[2].name is invalid", false)]
    [InlineData(HttpStatusCode.BadRequest, "messages[0].role is unsupported", true)]
    public async Task UnrelatedHistoryErrorsAreNotRetriedOrMasked(HttpStatusCode status, string reason, bool afterRollback)
    {
        Commit(("source", "Read", Body, ""));
        var entry = Assert.Single(_archive.Entries);
        Stage(entry.Id);
        var error = new HttpRequestException(reason, null, status);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) => afterRollback && client.RequestsReceived.Count == 1
            ? throw new HttpRequestException("messages[2].content: invalid tool_result", null, HttpStatusCode.UnprocessableEntity)
            : throw error;
        using var wrapper = new ArchiveChatClient(client, _archive, _warnings.Add);
        await using var updates = wrapper.GetStreamingResponseAsync(_session.Transcript).GetAsyncEnumerator();

        Assert.Same(error, await Assert.ThrowsAsync<HttpRequestException>(() => updates.MoveNextAsync().AsTask()));
        Assert.Equal(afterRollback ? 2 : 1, client.RequestsReceived.Count);
        Assert.Equal(entry.Reference, Values(client.RequestsReceived[0])[0]);
        if (afterRollback) Assert.Equal(Body, Values(client.RequestsReceived[1])[0]);
        Assert.Equal(afterRollback ? 1 : 0, _warnings.Count);
        Assert.False(_archive.Archived(entry.Id));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData(null)]
    public async Task ADiscardMarkerAfterAProviderUpdateDoesNotReopenRollback(string? text)
    {
        Commit(("source", "Read", Body, ""));
        var entry = Assert.Single(_archive.Entries);
        Stage(entry.Id);
        var output = text == null ? new ChatResponseUpdate() : new ChatResponseUpdate(ChatRole.Assistant, text);
        var malformed = new ChatResponseUpdate { Contents = [new FunctionCallContent("call", "MissingTool", null)] };
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) => client.RequestsReceived.Count == 1
            ? new[] { output, malformed }.ToAsyncEnumerable()
            : throw new HttpRequestException("invalid tool_result", null, HttpStatusCode.BadRequest);
        var repair = new RepairChatClient(client, 1, NullLogger<RepairChatClient>.Instance);
        using var wrapper = new ArchiveChatClient(repair, _archive, _warnings.Add);
        await using var updates = wrapper.GetStreamingResponseAsync(_session.Transcript).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        Assert.Same(output, updates.Current);
        Assert.True(await updates.MoveNextAsync());
        Assert.True(RepairChatClient.IsDiscardMarker(updates.Current, out _));
        await Assert.ThrowsAsync<HttpRequestException>(() => updates.MoveNextAsync().AsTask());
        Assert.Equal(2, client.RequestsReceived.Count);
        Assert.Empty(_warnings);
        Assert.False(_archive.Archived(entry.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialStreamAndCancellationRetainPriorViewWithoutRetry(bool cancel)
    {
        Commit(("old", "Read", Body, ""));
        Stage(_archive.Entries[0].Id);
        _archive.Accept(_archive.TakeProposal()!);
        Commit(("new", "Read", Body + "later", ""));
        Stage(_archive.Entries[1].Id);
        using var cts = new CancellationTokenSource();
        var client = new ScriptedChatClient { OnGetStreamingResponse = (_, _) => Partial() };
        using var wrapper = new ArchiveChatClient(client, _archive, _warnings.Add);
        var stream = wrapper.GetStreamingResponseAsync(_session.Transcript, cancellationToken: cts.Token);
        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var update in stream)
            {
                Assert.Equal("partial", update.Text);
            }
        });
        Assert.True(cancel ? error is OperationCanceledException : error is HttpRequestException);
        var proposed = Values(Assert.Single(client.RequestsReceived));
        Assert.StartsWith("[archived ", proposed[0]);
        Assert.StartsWith("[archived ", proposed[2]);
        var after = Values(_archive.Project(_session.Transcript));
        Assert.Equal(proposed[0], after[0]);
        Assert.Equal(Body + "later", after[2]);
        Assert.Null(_archive.TakeProposal());
        Assert.Empty(_warnings);

        async IAsyncEnumerable<ChatResponseUpdate> Partial()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            if (cancel)
            {
                cts.Cancel();
                yield break;
            }
            throw new HttpRequestException("invalid tool_result", null, HttpStatusCode.BadRequest);
        }
    }
}
