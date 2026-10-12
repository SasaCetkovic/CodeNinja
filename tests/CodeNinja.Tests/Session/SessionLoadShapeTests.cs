using System.Text.Json;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>
///     A15: session lines are read with a reader and a <c>msg</c> value is deserialized straight from its bytes. Loading
///     keeps the document parse's results: the same units, the last of repeated keys, and the same error texts.
/// </summary>
public sealed class SessionLoadShapeTests : IDisposable
{
    private static readonly PrefixHashes Hashes = PrefixHashes.Compute([], "variant", "instructions");

    private readonly string _folder = Directory.CreateTempSubdirectory("cn-load-shape-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string WriteSession(params string[] extraLines)
    {
        string path;
        using (var store = SessionStore.Create(_folder, Guid.CreateVersion7().ToString(),
                   () => new SessionHeader("s", "/repo", "p", Hashes)))
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "first")));
            path = store.FilePath;
        }

        File.AppendAllLines(path, extraLines);

        return path;
    }

    private static readonly JsonSerializerOptions Compact = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    private static string Msg(ChatMessage message) => JsonSerializer.Serialize(message, Compact);

    [Fact]
    public void RepeatedKeys_TheLastTypeAndMessageWin_AndKeyOrderDoesNotMatter()
    {
        var path = WriteSession(
            "{\"msg\":" + Msg(new ChatMessage(ChatRole.User, "ignored")) + ",\"t\":\"event\",\"t\":\"msg\",\"msg\":" +
            Msg(new ChatMessage(ChatRole.User, "second")) + ",\"ts\":\"x\"}",
            "  {\"ts\":\"x\",\"msg\":" + Msg(new ChatMessage(ChatRole.User, "third")) + ",\"t\":\"msg\"}\r");

        var (store, loaded) = SessionStore.Open(path);
        store.Dispose();

        Assert.Equal(["first", "second", "third"], loaded.Units.Select(u => u.Messages[0].Text));
    }

    [Theory]
    [InlineData("{\"t\":\"msg\",\"msg\":{\"role\":\"user\"}} {}", "unparseable JSON")]
    [InlineData("[1,2", "unparseable JSON")]
    [InlineData("[1,2]", "unknown line type ''")]
    [InlineData("{\"t\":5}", "unknown line type ''")]
    [InlineData("{\"t\":\"msg\"}", "unreadable message: The given key was not present in the dictionary.")]
    public void MalformedMiddleLines_KeepTheirErrorTexts(string line, string reason)
    {
        var path = WriteSession(line, "{\"t\":\"msg\",\"msg\":" + Msg(new ChatMessage(ChatRole.User, "after")) + "}");

        var ex = Assert.Throws<SessionCorruptException>(() => SessionStore.Open(path));

        Assert.Equal($"session file corrupt: {path}: line 3: {reason}", ex.Message);
    }

    [Theory]
    [InlineData("{\"role\":\"user\",\"contents\":[{\"$type\":\"nope\"}]}")]
    [InlineData("{\"role\":5}")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public void UnreadableMessage_HasTheSameTextAsDeserializingTheElement(string msg)
    {
        var path = WriteSession("{\"t\":\"msg\",\"ts\":\"x\",\"msg\":" + msg + "}",
            "{\"t\":\"msg\",\"msg\":" + Msg(new ChatMessage(ChatRole.User, "after")) + "}");
        string expected;
        try
        {
            using var doc = JsonDocument.Parse("{\"msg\":" + msg + "}");
            expected = (doc.RootElement.GetProperty("msg").Deserialize<ChatMessage>(AIJsonUtilities.DefaultOptions)
                        ?? throw new JsonException("null message")).ToString();
        }
        catch (Exception ex)
        {
            expected = ex.Message;
        }

        var thrown = Assert.Throws<SessionCorruptException>(() => SessionStore.Open(path));

        Assert.EndsWith(": line 3: unreadable message: " + CodeNinja.Config.DisplayText.Safe(expected), thrown.Message);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef01234567", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF0123456789abcdef01234567", false)]
    [InlineData("0123456789abcdeg0123456789abcdef01234567", false)]
    [InlineData("0123456789abcdef0123456789abcdef0123456", false)]
    [InlineData("", false)]
    public void BaselineTree_AcceptsOnly40Or64LowercaseHex(string tree, bool valid)
    {
        SessionStore Create() => SessionStore.Create(_folder, Guid.CreateVersion7().ToString(),
            () => new SessionHeader("s", "/repo", "p", Hashes), tree);

        if (valid) Create().Dispose();
        else Assert.Throws<ArgumentException>(Create);
    }
}
