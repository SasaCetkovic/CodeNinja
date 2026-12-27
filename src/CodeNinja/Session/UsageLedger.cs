using System.Text.Json;
using CodeNinja.Providers;

namespace CodeNinja.Session;

/// <summary>One ledger per root session, shared by its children. The session store owns the exclusive writer lock.</summary>
internal sealed class UsageLedger
{
    // Even nullable counters have a field in v1. Missing and duplicate fields aren't reliable evidence of usage.
    private static readonly SessionJsonContext _reader = new(new JsonSerializerOptions(SessionJsonContext.Default.Options)
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    });

    private readonly Lock _lock = new();
    private readonly string _sessionId;
    private readonly string? _path;
    private readonly Dictionary<string, UsageTotals> _agents = new(StringComparer.Ordinal);
    private readonly UsageTotals _children = new();
    private readonly UsageTotals _total = new();
    private readonly HashSet<string>? _incompleteAgents;
    private bool _missingHistory;
    private bool _writeFailed;
    private long? _savedLength = 0;

    public UsageLedger(string sessionId, string? transcriptPath = null, bool resume = false, bool expectUsage = true)
    {
        _sessionId = sessionId;
        _path = Path.ChangeExtension(transcriptPath, ".usage");
        if (resume && _path != null)
        {
            Restore(_path, expectUsage);
            if (_missingHistory)
            {
                // A missing root history cannot include a child allocated after this resume.
                _incompleteAgents = new HashSet<string>(_agents.Keys, StringComparer.Ordinal) { sessionId };
            }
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
                    record = Append(_path, record);
                }
                catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
                {
                    // There may never be another successful record on which to persist the gap.
                    _writeFailed = true;
                    try
                    {
                        AtomicFile.WriteNew(_path + ".incomplete", [], ownerOnly: true);
                    }
                    catch (Exception markerError) when (AtomicFile.IsFileSystemFailure(markerError))
                    {
                        // Already marked or storage unavailable. Keep live totals and the JSONL event either way.
                    }
                }
            }

            return record;
        }
    }

    private UsageRecord Append(string path, UsageRecord record)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        RefuseLink(path);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        var length = stream.Length;
        if (_savedLength.HasValue && length != _savedLength)
        {
            // A write was interrupted or the file disappeared/changed under the session lock.
            _writeFailed = true;
            record = record with { MissingHistory = true };
        }

        // Inspect the actual tail, even if restore or the previous append failed before reading it.
        if (length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }

        JsonSerializer.Serialize(stream, record, SessionJsonContext.Default.UsageRecord);
        stream.WriteByte((byte)'\n');
        stream.Flush();
        _savedLength = stream.Position;
        return record;
    }

    // Includes no other agent's input, even during concurrent tool rounds or question forks.
    public UsageSnapshot ForAgent(string sessionId)
    {
        lock (_lock)
        {
            var totals = _agents.GetValueOrDefault(sessionId) ?? new UsageTotals();
            return totals.Snapshot(_incompleteAgents?.Contains(sessionId) == true);
        }
    }

    public UsageReport Report()
    {
        lock (_lock)
        {
            return new UsageReport(ForAgent(_sessionId), _children.Snapshot(_missingHistory), _total.Snapshot(_missingHistory), _writeFailed);
        }
    }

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

    private void Restore(string path, bool expectUsage)
    {
        _missingHistory = File.Exists(path + ".incomplete");
        var seen = new HashSet<Guid>();
        try
        {
            RefuseLink(path);
            using var stream = File.OpenRead(path);
            _savedLength = stream.Length;
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    var record = JsonSerializer.Deserialize(line, _reader.UsageRecord);
                    if (record == null || !record.IsValidFor(_sessionId))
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

            _missingHistory |= seen.Count == 0;
        }
        catch (FileNotFoundException) when (!expectUsage)
        {
            // Empty roots and pending copies have no local charges yet. Never ignore a damaged file.
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            _savedLength = null;
            _missingHistory = true;
        }
    }
}
