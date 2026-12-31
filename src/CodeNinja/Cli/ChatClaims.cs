using System.Globalization;
using System.Text.Json;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>Advisory only. Claims live with the room, not an individual agent run.</summary>
internal sealed class ChatClaims
{
    private readonly SortedDictionary<string, string> _owners = new(ProjectPaths.Comparer);

    public string Change(string agent, string action, string path, string? to, SessionChat chat)
    {
        // The roster only grows. Never enter SessionChat under the claims lock.
        if (chat.IsClosed)
        {
            return "error: the session chat is closed";
        }

        if (!chat.IsMember(agent))
        {
            return "error: only a session agent can change a file claim";
        }

        if (action is not ("claim" or "release" or "transfer"))
        {
            return "error: action must be claim, release or transfer";
        }

        if (Normalize(path) is not { } file)
        {
            return "error: path must name one project-relative file, without globs or control characters";
        }

        if (action == "transfer")
        {
            if (to?.StartsWith('@') == true)
            {
                to = to[1..];
            }

            if (to is null || to == agent || !chat.IsMember(to))
            {
                return "error: transfer requires another agent from the ChatRead roster in 'to'";
            }
        }
        else if (to is not null)
        {
            return "error: 'to' is only valid for transfer";
        }

        var label = JsonText.Quote(file);
        lock (_owners)
        {
            if (_owners.TryGetValue(file, out var owner) && owner != agent)
            {
                return $"error: {label} is claimed by {owner}; only {owner} can release or transfer it";
            }

            if (action == "claim")
            {
                _owners[file] = agent;
                return $"claimed {label} as {agent}";
            }

            if (owner is null)
            {
                return $"error: {label} is not claimed";
            }

            if (action == "release")
            {
                _owners.Remove(file);
                return $"released {label} as {agent}";
            }

            _owners[file] = to!;
            return $"transferred {label} from {agent} to {to}";
        }
    }

    internal IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_owners) return new Dictionary<string, string>(_owners, ProjectPaths.Comparer);
    }

    public string? Owner(string projectRelativePath)
    {
        if (Normalize(projectRelativePath) is not { Length: > 0 } file) return null;
        lock (_owners) return _owners.GetValueOrDefault(file);
    }

    // Without an explicit offset, leave room for the messages even when paths are very long.
    public string Summary(int? offset = null, int limit = ChatTools.DefaultReadLimit)
    {
        var start = offset ?? 0;
        var take = offset is null ? 10 : Math.Clamp(limit, 1, 200);
        var page = new SortedDictionary<string, string>(ProjectPaths.Comparer);
        int total;
        lock (_owners)
        {
            total = _owners.Count;
            if (start >= total)
            {
                return offset is null ? string.Empty : "No file claims on this page.";
            }

            var previewChars = 1024;
            foreach (var (path, owner) in _owners.Skip(start).Take(take))
            {
                if (offset is null && (previewChars -= path.Length) < 0)
                {
                    break;
                }

                page.Add(path, owner);
            }
        }

        var summary = "File claims (advisory): " + JsonSerializer.Serialize(page, CommonJsonContext.Default.SortedDictionaryStringString);
        var next = start + page.Count;
        return next == total ? summary : summary +
            string.Create(CultureInfo.InvariantCulture, $"\n… {total - next} more file claims; call ChatRead with claims_offset {next}");
    }

    // Lexical identity also works for files that haven't been created yet. A final separator, . or .. names a directory.
    private static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.AsSpan().ContainsAny(":*?[]{}") || DisplayText.Safe(path) != path)
        {
            return null;
        }

        var parts = path.Split(['/', '\\']);
        if (parts[0] == "" || parts[^1] is "" or "." or "..")
        {
            return null;
        }

        var names = new List<string>();
        foreach (var part in parts)
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (names.Count == 0)
                {
                    return null;
                }

                names.RemoveAt(names.Count - 1);
            }
            else if (string.IsNullOrWhiteSpace(part) || (names.Count == 0 && part == "~"))
            {
                return null;
            }
            else
            {
                names.Add(part);
            }
        }

        return string.Join('/', names);
    }
}
