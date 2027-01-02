using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    // The bridge reads this off the REPL thread. Never estimate from a mutable transcript here,
    // and discard the whole frame if a session switch overlapped any part of the read.
    internal JsonObject HerdrPanelSnapshot()
    {
        var state = _chat;
        var session = Session;
        var id = session.SessionId;
        if (state.Room.Chat.SessionId != id || _lifetime.IsCancellationRequested) return new();

        HerdrState activity;
        long? estimate;
        lock (_herdrLock)
        {
            if (_herdrSession is not null && !ReferenceEquals(session, _herdrSession)) return new();
            activity = _herdrQuestions.Count > 0 ? HerdrState.Blocked : _herdrState;
            estimate = _herdrEstimatedContext;
        }

        var profile = session.CurrentProfile;
        var usage = session.Usage.Report().Total;
        var reported = _promptTokens.Last;
        var context = (reported ?? estimate) is long tokens ? new ContextFill(tokens, reported is null, profile.ContextWindow) : null;
        var metadata = HerdrMetadata.Create(id, CurrentProfileName, profile.Model, usage, context, string.Empty, StatusEffort(profile));
        var snapshot = HerdrPanelChat(state.Room);
        snapshot["session"] = id;
        snapshot["autoChat"] = HerdrAutoChat;
        snapshot["agentGroup"] = state.HerdrAgentGroup;
        snapshot["profile"] = metadata.ProfileName ?? "-";
        snapshot["model"] = metadata.Model ?? "-";
        snapshot["effort"] = metadata.Effort ?? "-";
        snapshot["mode"] = Mode.ToWire();
        snapshot["state"] = activity.ToString().ToLowerInvariant();
        snapshot["elapsedMs"] = (long)Stopwatch.GetElapsedTime(Volatile.Read(ref _statusStarted)).TotalMilliseconds;
        snapshot["turns"] = session.ExchangeUnits.Count(unit => unit is UserExchangeUnit);
        snapshot["activeAgents"] = Volatile.Read(ref _statusAgents);
        snapshot["context"] = metadata.Context ?? "?";
        if (context is not null) snapshot["contextFill"] = StatusLines.Context(context);
        if (Volatile.Read(ref _statusGit) is { } git)
        {
            snapshot["git"] = new JsonObject
            {
                ["files"] = git.Changes, ["added"] = git.Added, ["deleted"] = git.Deleted,
                ["branch"] = PanelText(git.Branch, 256)
            };
        }
        snapshot["input"] = metadata.Input ?? (usage.Calls == 0 ? "-" : "?");
        snapshot["output"] = metadata.Output ?? (usage.Calls == 0 ? "-" : "?");
        snapshot["cost"] = HerdrPanelCost(usage);
        snapshot["goal"] = _goal is { } goal ? PanelText(goal.Condition, 2000) : null;
        snapshot["questions"] = HerdrPanelQuestions();
        // This is a working directory for a new tab, not a display label. Never change its meaning.
        snapshot["project"] = _projectRoot.Length <= 4096 && Path.IsPathFullyQualified(_projectRoot) && DisplayText.Safe(_projectRoot) == _projectRoot ? _projectRoot : "";
        snapshot["sessions"] = HerdrPanelSessions(id);
        return ReferenceEquals(state, _chat) && ReferenceEquals(session, Session) ? snapshot : new();
    }

    private static string HerdrPanelCost(UsageSnapshot usage)
    {
        if (usage.Cost.Known == 0) return usage.Calls == 0 ? "-" : "?";
        var subtotal = usage.Cost.Known < usage.Calls || usage.MissingHistory;
        return "$" + usage.Cost.Value.ToString("0.00##########################", CultureInfo.InvariantCulture) + (subtotal ? "*" : "");
    }

    // Reserve room in the 1 MiB snapshot for questions and coordination data. Count the
    // fully escaped JSON, newest first, so only the oldest messages can be omitted.
    private static JsonArray HerdrPanelMessages(SessionChat chat, out bool truncated)
    {
        const int budget = 384 * 1024;
        var records = chat.Messages;
        var rows = new List<JsonNode>();
        using var size = new Utf8JsonWriter(Stream.Null);
        size.WriteStartArray();
        truncated = false;
        for (var i = records.Count - 1; i >= 0; i--)
        {
            var message = records[i];
            if (message.IsQuestion && message.Resolution is null) continue; // Only the separate question list accepts answers.
            var text = message.Resolution is { } resolution
                ? $"Asked: {PanelText(message.Text, 1900)} · {SessionChat.ResolutionLabel(resolution.Source)}" +
                  (resolution.Answer is { Length: > 0 } answer ? ": " + PanelText(answer, 2000) : "")
                : PanelText(message.Text, 4000);
            var row = new JsonObject
            {
                ["id"] = message.Id, ["from"] = PanelText(message.Sender, 32), ["text"] = text,
                ["time"] = PanelTime(message.Timestamp)
            };
            // A Review reference can exceed JavaScript's safe integer range; keep Chat addressable too.
            if (message.Id > 9_007_199_254_740_991L) row["idText"] = message.Id.ToString(CultureInfo.InvariantCulture);
            if (PanelMessageTag(message) is { } tag) row["tag"] = tag;
            row.WriteTo(size);
            size.Flush();
            if (size.BytesCommitted + 1 > budget) // Include the closing bracket.
            {
                truncated = true;
                break;
            }
            rows.Add(row);
        }
        rows.Reverse();
        return new JsonArray([.. rows]);
    }

    // Keep routing and coordination labels out of the text copied to the clipboard.
    private static string? PanelMessageTag(SessionChatMessage message)
    {
        var tag = message.Request ? "[request]" : message.Resolves is long resolved ? FormattableString.Invariant($"[resolves #{resolved}]") : "";
        if (message.Issue is { } issue)
        {
            var assignee = issue.Assignee is null ? "" : " @" + issue.Assignee;
            tag = FormattableString.Invariant($"[issue #{issue.IssueId ?? message.Id} {issue.Action}{assignee}]");
        }
        if (message.Mentions.Count > 0)
        {
            tag += (tag.Length == 0 ? "" : " ") + "→ " + string.Join(' ', message.Mentions.Select(id => "@" + id));
        }
        return tag.Length == 0 ? null : PanelText(tag, 512);
    }

    // Unlike ChatRead, none of these reads advances an agent's delivery cursor.
    internal static JsonObject HerdrPanelChat(ChatRoom room)
    {
        var chat = room.Chat;
        var agents = new JsonArray();
        foreach (var member in chat.Members.Take(32))
        {
            agents.Add((JsonNode)new JsonObject
            {
                ["id"] = PanelText(member.Id, 32), ["name"] = PanelText(member.Description ?? member.Id, 160),
                ["state"] = room.State(member.Id).ToString().ToLowerInvariant()
            });
        }

        var messages = HerdrPanelMessages(chat, out var truncated);
        var snapshot = HerdrPanelReview(room);
        snapshot["agents"] = agents;
        snapshot["messages"] = messages;
        snapshot["messagesTruncated"] = truncated;
        snapshot["maxMessageChars"] = chat.MaxMessageChars;
        return snapshot;
    }

    private static string PanelTime(DateTime utc) => utc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static JsonObject HerdrPanelReview(ChatRoom room)
    {
        var review = room.Chat.ReadReview();
        var claims = room.Claims.ReadReview();
        static string? Owner(string? owner) => owner is null ? null : PanelText(owner, 32);
        JsonObject Finding(SessionChat.ReviewIssue row)
        {
            var (opening, latest, status, assignee) = row.Issue;
            return new JsonObject
            {
                ["id"] = opening.Id, ["idText"] = opening.Id.ToString(CultureInfo.InvariantCulture),
                ["from"] = PanelText(opening.Sender, 32), ["text"] = PanelText(opening.Text, 512),
                ["status"] = status, ["assignee"] = Owner(assignee),
                ["assigneeAvailable"] = assignee is null ? null : row.AssigneeInRoster && room.State(assignee) != ChatMemberState.Closed,
                ["latestUpdateId"] = latest.Id.ToString(CultureInfo.InvariantCulture), ["author"] = PanelText(latest.Sender, 32),
                ["time"] = PanelTime(latest.Timestamp), ["evidence"] = PanelText(latest.Text, 512)
            };
        }
        static JsonObject Verification(SessionChat.Verification entry) => new()
        {
            ["idText"] = entry.Message.Id.ToString(CultureInfo.InvariantCulture), ["from"] = PanelText(entry.Message.Sender, 32),
            ["time"] = PanelTime(entry.Message.Timestamp), ["status"] = entry.Status, ["text"] = PanelText(entry.Message.Text, 1200)
        };

        // 112 KiB for the six independent sections; the remaining 16 KiB cover keys, counts
        // and the legacy latest report (at most 2,000 UTF-16 units, six bytes each escaped).
        return new JsonObject
        {
            ["issues"] = ReviewRows(review.Issues.Rows.Select(Finding), 24),
            ["closedIssues"] = ReviewRows(review.ClosedIssues.Rows.Select(Finding), 24),
            ["verificationReports"] = ReviewRows(review.VerificationReports.Rows.Select(Verification), 16),
            ["buildNotices"] = ReviewRows(review.BuildNotices.Rows.Select(Verification), 16),
            ["claims"] = ReviewRows(claims.Active.Select(pair => new JsonObject
            {
                ["path"] = PanelText(pair.Key, 256), ["owner"] = Owner(pair.Value)
            }), 16),
            ["claimHistory"] = ReviewRows(claims.Recent.Select(change => new JsonObject
            {
                ["seq"] = change.Sequence.ToString(CultureInfo.InvariantCulture), ["action"] = change.Action,
                ["path"] = PanelText(change.Path, 256), ["previousOwner"] = Owner(change.PreviousOwner),
                ["newOwner"] = Owner(change.NewOwner), ["time"] = PanelTime(change.Timestamp)
            }), 16),
            ["reviewCounts"] = new JsonObject
            {
                ["issues"] = review.Issues.Total, ["closedIssues"] = review.ClosedIssues.Total,
                ["verificationReports"] = review.VerificationReports.Total, ["buildNotices"] = review.BuildNotices.Total,
                ["claims"] = claims.Total, ["claimHistory"] = claims.Changes
            },
            ["verification"] = review.LatestVerification is { } report
                ? new JsonObject { ["status"] = report.Status, ["text"] = PanelText(report.Text, 2000) } : null
        };
    }

    private static JsonArray ReviewRows(IEnumerable<JsonObject> rows, int budgetKiB)
    {
        var result = new JsonArray();
        using var size = new Utf8JsonWriter(Stream.Null);
        size.WriteStartArray();
        foreach (var row in rows)
        {
            row.WriteTo(size);
            size.Flush();
            if (size.BytesCommitted + 1 > budgetKiB * 1024) break;
            result.Add((JsonNode)row);
        }
        return result;
    }

    private static string PanelText(string text, int limit)
    {
        if (text.Length <= limit) return DisplayText.Safe(text);
        var end = char.IsHighSurrogate(text[limit - 2]) ? limit - 2 : limit - 1;
        return DisplayText.Safe(text[..end]) + "…";
    }

    // A long-running project can have thousands of transcripts. Cache just file names and dates,
    // never open transcripts or include their prompts. A session switch refreshes immediately.
    private sealed record PanelHistory(string ActiveId, long CheckedAt, IReadOnlyList<SessionFileInfo> Files);
    private PanelHistory? _panelHistory;

    private JsonArray HerdrPanelSessions(string activeId)
    {
        var history = Volatile.Read(ref _panelHistory);
        if (history is null || history.ActiveId != activeId || Stopwatch.GetElapsedTime(history.CheckedAt) >= TimeSpan.FromSeconds(15))
        {
            history = new PanelHistory(activeId, Stopwatch.GetTimestamp(), HerdrAppSessions.Recent(_sessionFolder, activeId));
            Volatile.Write(ref _panelHistory, history);
        }

        return HerdrAppSessions.ToJson(history.Files);
    }

    internal Task<string?> HandleHerdrPanelAsync(JsonObject request, CancellationToken cancellationToken)
    {
        return Task.FromResult(DispatchPanelAction(request, cancellationToken));
    }

    private string? DispatchPanelAction(JsonObject request, CancellationToken cancellationToken)
    {
        static string? Field(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var state = _chat;
        var session = Field(request["session"]);
        var text = Field(request["text"]);
        if (string.IsNullOrWhiteSpace(text)) return "Enter a message or answer.";
        if (DisplayText.Safe(text) != text) return "Enter a single line without control characters.";
        if (!HerdrPanelConnected) return "The panel is disconnected.";

        // Serialize admission with StopMainForksAsync, which always precedes a session switch.
        // The only actionable questions are the pending RequestInput records, never terminal prompts.
        lock (state.Lock)
        {
            if (cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested) return "Canceled.";
            if (session is null || state.Stopping || state.Closed || state != _chat || session != state.Room.Chat.SessionId || session != Session.SessionId)
            {
                return "The session changed.";
            }

            return Field(request["action"]) switch
            {
                "chat" when !request.ContainsKey("question") => PostOperatorLine(state, text) is { } error ? PanelText(error, 512) : null,
                "answer" when Field(request["question"]) is { Length: > 0 } question => AnswerHerdrPanelQuestion(session, question, text),
                _ => "Invalid panel action."
            };
        }
    }
}
