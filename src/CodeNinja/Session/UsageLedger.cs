using System.Text.Json;
using CodeNinja.Providers;

namespace CodeNinja.Session;

/// <summary>One ledger per root session, shared by its children. The session store owns the exclusive writer lock.</summary>
internal sealed class UsageLedger
{
    private readonly Lock _lock = new();
    private readonly string _sessionId;
    private readonly string? _path;
    private readonly Dictionary<string, UsageTotals> _agents = new(StringComparer.Ordinal);
    private readonly UsageTotals _children = new();
    private readonly UsageTotals _total = new();
    private bool _missingHistory;
    private bool _writeFailed;
    private bool _needsNewline;

    public UsageLedger(string sessionId, string? transcriptPath = null, bool resume = false)
    {
        _sessionId = sessionId;
        _path = Path.ChangeExtension(transcriptPath, ".usage");
        if (resume && _path != null)
        {
            Restore(_path);
        }
    }

    public UsageRecord Record(Profile profile, ProviderCallRecord call, string purpose = "turn", string? agentId = null)
    {
        lock (_lock)
        {
            var record = UsageRecord.FromCall(_sessionId, agentId, profile, call, purpose, _missingHistory || _writeFailed);
            Add(record);
            if (_path != null)
            {
                try
                {
                    RefuseLink(_path);
                    var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
                    if (!OperatingSystem.IsWindows())
                    {
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    using var stream = new FileStream(_path, options);
                    if (_needsNewline && stream.Length > 0)
                    {
                        stream.WriteByte((byte)'\n');
                    }

                    JsonSerializer.Serialize(stream, record, SessionJsonContext.Default.UsageRecord);
                    stream.WriteByte((byte)'\n');
                    _needsNewline = false;
                }
                catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
                {
                    // A sidecar failure must not lose JSONL events or interrupt a model request.
                    _writeFailed = true;
                    _needsNewline = true;
                }
            }

            return record;
        }
    }

    // Includes no other agent's input, even during concurrent tool rounds or question forks.
    public UsageSnapshot ForAgent(string sessionId)
    {
        lock (_lock)
        {
            return Snapshot(_agents.GetValueOrDefault(sessionId) ?? new UsageTotals());
        }
    }

    public UsageReport Report()
    {
        lock (_lock)
        {
            return new UsageReport(ForAgent(_sessionId), Snapshot(_children), Snapshot(_total), _writeFailed);
        }
    }

    private UsageSnapshot Snapshot(UsageTotals totals) => totals.Snapshot(_missingHistory);

    private void Add(UsageRecord record)
    {
        var id = record.AgentId ?? _sessionId;
        if (!_agents.TryGetValue(id, out var agent))
        {
            _agents[id] = agent = new UsageTotals();
        }

        agent.Add(record);
        if (record.AgentId != null)
        {
            _children.Add(record);
        }

        _total.Add(record);
    }

    private static void RefuseLink(string path)
    {
        if (new FileInfo(path).LinkTarget != null)
        {
            throw new IOException("A usage file cannot be a symbolic link.");
        }
    }

    private void Restore(string path)
    {
        var seen = new HashSet<Guid>();
        try
        {
            RefuseLink(path);
            using var stream = File.OpenRead(path);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    var record = JsonSerializer.Deserialize(line, SessionJsonContext.Default.UsageRecord);
                    if (record is not { Version: 1 } || record.SessionId != _sessionId || record.RequestId == Guid.Empty ||
                        record.InputTokens < 0 || record.OutputTokens < 0 || record.CachedInputTokens < 0 || record.CacheWriteTokens < 0 || record.CostUsd < 0)
                    {
                        _missingHistory = true;
                        continue;
                    }

                    _missingHistory |= record.MissingHistory;
                    if (seen.Add(record.RequestId))
                    {
                        Add(record);
                    }
                }
                catch (JsonException)
                {
                    _missingHistory = true;
                }
            }

            // Separate the next record even if the last write was interrupted before the newline.
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                _needsNewline = stream.ReadByte() != '\n';
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            _missingHistory = true;
        }

        _missingHistory |= seen.Count == 0;
    }
}
