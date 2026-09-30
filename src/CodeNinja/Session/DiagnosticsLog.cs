using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;

namespace CodeNinja.Session;

/// <summary>
/// Appends diagnostic events to <c>&lt;sessionFolder&gt;/&lt;sessionId&gt;.log.jsonl</c>, one camelCase JSON line each:
/// <c>{ts, session, kind, ...fields}</c>. IO failures are swallowed; diagnostics never break a turn.
/// </summary>
public sealed class DiagnosticsLog : IHookDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _sessionFolder;
    private readonly string _sessionId;
    private readonly object _lock = new();

    public DiagnosticsLog(string sessionFolder, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionFolder = sessionFolder;
        _sessionId = sessionId;
    }

    public string FilePath => Path.Combine(_sessionFolder, _sessionId + ".log.jsonl");

    public void Write(string kind, object fields)
    {
        try
        {
            var line = new JsonObject
            {
                ["ts"] = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["session"] = _sessionId,
                ["kind"] = kind
            };

            if (JsonSerializer.SerializeToNode(fields, fields?.GetType() ?? typeof(object), JsonOptions) is JsonObject extra)
            {
                foreach (var (key, value) in extra.ToList())
                {
                    if (!line.ContainsKey(key))
                    {
                        extra.Remove(key);
                        line[key] = value;
                    }
                }
            }

            string json = line.ToJsonString(JsonOptions) + "\n";
            lock (_lock)
            {
                Directory.CreateDirectory(_sessionFolder);
                File.AppendAllText(FilePath, json);
            }
        }
        catch
        {
            // Diagnostics never break a turn.
        }
    }
}
