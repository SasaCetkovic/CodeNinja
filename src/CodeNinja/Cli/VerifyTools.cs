using System.Text.RegularExpressions;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

internal static partial class VerifyTools
{
    private const string _schema = """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["build","test"]},
          "filters":{"type":"array","minItems":1,"maxItems":8,"uniqueItems":true,
            "items":{"type":"string","maxLength":256},
            "description":"Test only. Each FullyQualifiedName~Dotted.Name or FullyQualifiedName=Dotted.Name filter runs separately; omit for all tests."},
          "follow_edits":{"type":"boolean","description":"Allow one fresh compilation if inputs change during the build."}
        },"required":["action"],"additionalProperties":false}
        """;

    [GeneratedRegex(@"\AFullyQualifiedName[~=][A-Za-z_][A-Za-z_0-9]*(?:\.[A-Za-z_][A-Za-z_0-9]*)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Filter();

    internal static ToolFunction Create(string agent, Func<ChatRoom?> room) => new(
        VerifyToolSettings.ToolName,
        "Build the configured live .NET solution or build then test it in edit mode. Nearby agents share compilation. " +
        "Combine filters in one request. If blocked, resubmit after repair; do not poll or run a competing shell build.",
        _schema,
        ToolAccess.Exec,
        (args, token) => RunAsync(agent, room(), args, token),
        managesOwnTimeout: true,
        truncation: ToolTruncation.HeadAndTail)
    {
        SequencingBudget = VerifyCoordinator.TotalLimit + VerifyCoordinator.CleanupGrace + TimeSpan.FromMinutes(2)
    };

    private static Task<string> RunAsync(string agent, ChatRoom? room, AIFunctionArguments args, CancellationToken token)
    {
        if (room?.Verification is not { } verification || room.Chat.IsClosed)
            return Task.FromResult("error: Verification is unavailable in this session.");

        var action = ToolArgs.GetString(args, "action");
        var follow = ToolArgs.GetBool(args, "follow_edits");
        if (action is not ("build" or "test") || (args.ContainsKey("follow_edits") && follow is null))
            return Task.FromResult("error: Expected action build or test and an optional boolean follow_edits.");

        string[] filters = [];
        if (args.TryGetValue("filters", out var raw))
        {
            if (action != "test" || !ToolArgs.TryGetStringArray(raw, out var supplied) || supplied.Length is < 1 or > 8 ||
                supplied.Any(f => f.Length > 256 || !Filter().IsMatch(f)) || supplied.Distinct(StringComparer.Ordinal).Count() != supplied.Length)
                return Task.FromResult("error: Only test accepts filters. Use 1–8 distinct FullyQualifiedName~Dotted.Name or FullyQualifiedName=Dotted.Name filters.");
            filters = supplied;
        }

        return verification.SubmitAsync(new VerifyRequest(agent, action == "test", filters, follow == true), token);
    }
}
