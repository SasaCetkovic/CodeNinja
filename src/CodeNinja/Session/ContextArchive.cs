using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

internal sealed record ArchiveState(int Version, string SessionId, string[] Archived);

/// <summary>Index only committed, complete batches. No lookup by path or provider call ID.</summary>
internal sealed class ContextArchive
{
    private const string _BodyLengths = "cn.toolBodies.v1";
    private const int _Minimum = 512;
    private readonly Session _session;
    private readonly string? _path;
    private readonly Action<string> _warn;
    private readonly ConcurrentDictionary<string, (string Tool, string Body, string? Archive)> _round = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    // /context estimates and side requests may read this concurrently with publication of the next batch.
    private readonly ConcurrentDictionary<FunctionResultContent, Entry> _byResult = new(ReferenceEqualityComparer.Instance);
    private readonly List<Entry> _ordered = [];
    // Only the root loop publishes. Readers may retain a selection across subsequent saves or resets.
    private volatile FrozenSet<string> _accepted = FrozenSet<string>.Empty;
    private HashSet<string>? _proposal;
    private int _indexed;

    internal sealed record Entry(string Id, string Tool, string Text, int Length, bool Truncated)
    {
        public string Reference => $"[archived {Id}; {Length} chars{(Truncated ? "; already truncated" : "")}; use Context recall]";
    }

    public ContextArchive(Session session, Action<string> warn)
    {
        _session = session;
        _warn = warn;
        _path = Path.ChangeExtension(session.Store?.FilePath, ".context");
        IndexCommitted();
        if (session.Store?.IsResumed == true && _path != null)
        {
            Restore(_path);
        }
    }

    public IReadOnlyList<Entry> Entries => _ordered;
    public Entry? Find(string id) => _entries.GetValueOrDefault(id);
    public bool Archived(string id) => _accepted.Contains(id);

    // Hand a proposal to exactly one request. Abandonment, cancellation and errors then need no rollback write.
    public HashSet<string>? TakeProposal()
    {
        var next = _proposal;
        _proposal = null;
        return next;
    }

    private static bool Eligible(string name) => name is ReadTool.Name or GrepTool.Name or GlobTool.Name or
        SearchTool.Name or SymbolsTool.Name or LspTool.Name or BashTool.Name or PowerShellTool.Name;

    // Invocations can finish concurrently. A cancellation or a failed session append must not leave
    // an archive command to apply on a later turn. Replayed tool messages never issue commands.
    public void Capture(string callId, string name, string body, AIFunctionArguments args)
    {
        if (name == ContextTool.Name && ToolArgs.GetString(args, "operation") == "archive")
        {
            _round[callId] = (name, body, ToolArgs.GetString(args, "id"));
        }
        else if (Eligible(name) && body.Length >= _Minimum)
        {
            _round[callId] = (name, body, null);
        }
    }

    public void PrepareBatch(IReadOnlyList<FunctionCallContent> calls, ChatMessage message)
    {
        if (_round.IsEmpty || CompleteResults(calls, message) is not { } results)
        {
            _round.Clear();
            return;
        }

        var lengths = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            if (!_round.TryRemove(call.CallId, out var output) || output.Tool != call.Name ||
                !results[i].StartsWith(output.Body, StringComparison.Ordinal))
            {
                continue;
            }

            if (output.Archive is { } id && _entries.ContainsKey(id) && !_accepted.Contains(id))
            {
                (_proposal ??= new HashSet<string>(_accepted, StringComparer.Ordinal)).Add(id);
            }
            else if (Eligible(call.Name))
            {
                lengths[call.CallId] = output.Body.Length;
            }
        }

        if (lengths.Count > 0)
        {
            (message.AdditionalProperties ??= new AdditionalPropertiesDictionary())[_BodyLengths] = MeaiJson.ToElement(lengths);
        }
    }

    public void DiscardPending()
    {
        _round.Clear();
        _proposal = null;
    }

    // A turn can save synthetic results for unresolved calls. Those batches are never candidates,
    // even if another call in the same batch really completed. Reject ambiguous pairings as a unit.
    private static string[]? CompleteResults(IReadOnlyList<FunctionCallContent> calls, ChatMessage message)
    {
        if (message.Role != ChatRole.Tool || calls.Count != message.Contents.Count)
        {
            return null;
        }

        var texts = new string[calls.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < calls.Count; i++)
        {
            if (message.Contents[i] is not FunctionResultContent { Exception: null } result ||
                result.CallId != calls[i].CallId || !seen.Add(result.CallId) ||
                result.Result is not (string or JsonElement { ValueKind: JsonValueKind.String }))
            {
                return null;
            }
            var text = MeaiJson.ResultToString(result.Result);
            if (text is TurnLoop.NotExecutedResult or "error: canceled")
            {
                return null;
            }
            texts[i] = text;
        }
        return texts;
    }

    private static bool SafeBoundary(string text, int length)
    {
        if (length > text.Length || char.IsHighSurrogate(text[length - 1]) ||
            (length < text.Length && text[length - 1] != '\n' && text[length] != '\n'))
        {
            return false;
        }
        var firstInstruction = text.IndexOf("<cn-context", StringComparison.Ordinal);
        return firstInstruction < 0 || firstInstruction >= length;
    }

    // Only the root loop publishes batches. During a tool batch the index is read-only.
    public void IndexCommitted()
    {
        var units = _session.ExchangeUnits;
        for (; _indexed < units.Count; _indexed++)
        {
            if (units[_indexed] is not AssistantExchangeUnit { FunctionResults: [var message] } unit ||
                message.Role != ChatRole.Tool || message.AdditionalProperties?.TryGetValue(_BodyLengths, out var metadata) != true ||
                metadata is not JsonElement { ValueKind: JsonValueKind.Object } lengths)
            {
                continue;
            }

            var calls = unit.AssistantMessage.Contents.OfType<FunctionCallContent>().ToArray();
            if (CompleteResults(calls, message) is not { } results)
            {
                continue;
            }

            for (var i = 0; i < calls.Length; i++)
            {
                var call = calls[i];
                var result = (FunctionResultContent)message.Contents[i];
                var text = results[i];
                if (!Eligible(call.Name) || !lengths.TryGetProperty(call.CallId, out var value) ||
                    value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var length) || length < _Minimum ||
                    !SafeBoundary(text, length))
                {
                    continue;
                }

                var source = FormattableString.Invariant($"{_session.SessionId}:{_indexed}:{i}:{call.Name}:{call.CallId.Length}:{call.CallId}:{length}:{text}");
                var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)).AsSpan(0, 16));
                var body = text.AsSpan(0, length);
                var truncated = body.Contains("[output truncated:", StringComparison.Ordinal) ||
                    body.Contains(GrepTool.CappedMarker, StringComparison.Ordinal) || // Also emitted by shell commands.
                    (call.Name == LspTool.Name && body.Contains("\n… ", StringComparison.Ordinal) && body.EndsWith(" more", StringComparison.Ordinal)) ||
                    body.Contains("more characters on this line; Read with full:", StringComparison.Ordinal) ||
                    body.Contains("[... omitted end of long line]", StringComparison.Ordinal) ||
                    body.Contains("(file continues:", StringComparison.Ordinal);
                var entry = new Entry(id, call.Name, text, length, truncated);
                _entries.Add(id, entry);
                _byResult[result] = entry;
                _ordered.Add(entry);
            }
        }
    }

    // FICC reuses the result instances yielded to TurnLoop, but not the enclosing ChatMessage.
    // Match by identity to avoid replacing another exchange if a provider reused a call id.
    public IEnumerable<ChatMessage> Project(IEnumerable<ChatMessage> messages, IReadOnlySet<string>? proposal = null) =>
        ProjectSnapshot(messages, proposal ?? _accepted);

    // Capture the selection before returning the iterator: the provider may enumerate later or more than once.
    private IEnumerable<ChatMessage> ProjectSnapshot(IEnumerable<ChatMessage> messages, IReadOnlySet<string> ids)
    {
        foreach (var message in messages)
        {
            ChatMessage? copy = null;
            if (ids.Count != 0 && message.Role == ChatRole.Tool)
            {
                for (var i = 0; i < message.Contents.Count; i++)
                {
                    if (message.Contents[i] is not FunctionResultContent result || !_byResult.TryGetValue(result, out var entry) || !ids.Contains(entry.Id))
                    {
                        continue;
                    }

                    copy ??= new ChatMessage(message.Role, message.Contents.ToList())
                    {
                        MessageId = message.MessageId,
                        AuthorName = message.AuthorName,
                        CreatedAt = message.CreatedAt,
                        AdditionalProperties = message.AdditionalProperties
                    };
                    var suffix = entry.Text[entry.Length..];
                    var separator = suffix.Length > 0 && !suffix.StartsWith('\n') ? "\n" : "";
                    copy.Contents[i] = new FunctionResultContent(result.CallId, entry.Reference + separator + suffix);
                }
            }

            yield return copy ?? message;
        }
    }

    public void Accept(HashSet<string> proposal) => Save(proposal.ToFrozenSet(StringComparer.Ordinal));

    public bool Reset()
    {
        DiscardPending();
        return _session.Store?.IsCreated == false || Save(FrozenSet<string>.Empty);
    }

    private static void RefuseLink(string path)
    {
        if (new FileInfo(path).LinkTarget != null)
        {
            throw new IOException("Context metadata cannot be a symbolic link.");
        }
    }

    private void Restore(string path)
    {
        try
        {
            RefuseLink(path);
            if (!File.Exists(path))
            {
                return;
            }
            using var stream = File.OpenRead(path);
            if (stream.Length <= 1024L + (40L * _entries.Count) &&
                JsonSerializer.Deserialize(stream, SessionJsonContext.Default.ArchiveState) is { Version: 1, Archived: not null } state &&
                state.SessionId == _session.SessionId && state.Archived.All(id => id != null && _entries.ContainsKey(id)))
            {
                _accepted = state.Archived.ToFrozenSet(StringComparer.Ordinal);
                return;
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is JsonException)
        {
        }

        _warn("Ignoring invalid context archive metadata; using full history.");
    }

    private bool Save(FrozenSet<string> ids)
    {
        if (_path != null)
        {
            var temp = AtomicFile.TempPathBeside(_path);
            try
            {
                RefuseLink(_path);
                var state = new ArchiveState(1, _session.SessionId, ids.Order(StringComparer.Ordinal).ToArray());
                AtomicFile.WriteNew(temp, JsonSerializer.SerializeToUtf8Bytes(state, SessionJsonContext.Default.ArchiveState), ownerOnly: true);
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
            {
                _warn("Cannot save context archive metadata; keeping the previous view. Check the session directory or disable context.archive.");
                return false;
            }
            finally
            {
                AtomicFile.TryDelete(temp);
            }
        }

        _accepted = ids;
        return true;
    }
}
