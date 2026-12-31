using System.Text.Json;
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

    private const string _snapshotSolutionSchema = """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["build","test"]},
          "filters":{"type":"array","minItems":1,"maxItems":8,"uniqueItems":true,
            "items":{"type":"string","maxLength":256,"pattern":"^FullyQualifiedName[~=][A-Za-z_][A-Za-z_0-9]*(\\.[A-Za-z_][A-Za-z_0-9]*)*$"},
            "description":"Test only. Each FullyQualifiedName~Dotted.Name or FullyQualifiedName=Dotted.Name filter runs separately; omit for all tests."}
        },"required":["action"],"additionalProperties":false,
        "anyOf":[{"not":{"required":["filters"]}},{"properties":{"action":{"enum":["test"]}}}]}
        """;
    private const string _snapshotRecipeBuildSchema = """
        {"type":"object","properties":{"action":{"type":"string","enum":["build"]}},"required":["action"],"additionalProperties":false}
        """;
    private const string _snapshotRecipeTestSchema = """
        {"type":"object","properties":{"action":{"type":"string","enum":["build","test"]}},"required":["action"],"additionalProperties":false}
        """;
    private const string _snapshotRecipeTestOnlySchema = """
        {"type":"object","properties":{"action":{"type":"string","enum":["test"]}},"required":["action"],"additionalProperties":false}
        """;
    private const string _unavailable = "error: Verification is unavailable in this session.";
    private const string _invalidFilters = "error: Only test accepts filters. Use 1–8 distinct FullyQualifiedName~Dotted.Name or FullyQualifiedName=Dotted.Name filters.";

    private static string FilteredRecipeSchema(bool testOnly)
    {
        var actions = testOnly ? "[\"test\"]" : "[\"build\",\"test\"]";
        return $$$$"""
            {"type":"object","properties":{
              "action":{"type":"string","enum":{{{{actions}}}}},
              "filters":{"type":"array","minItems":1,"maxItems":8,"uniqueItems":true,
                "items":{"type":"string","maxLength":{{{{VerifyRecipeSettings.MaxTestFilterLength}}}},"pattern":"{{{{JsonEncodedText.Encode(VerifyRecipeSettings.TestFilterPattern)}}}}"},
                "description":"Test only. Each test selector runs separately; omit for all tests. Do not pass command-line options."}
            },"required":["action"],"additionalProperties":false,
            "anyOf":[{"not":{"required":["filters"]}},{"properties":{"action":{"enum":["test"]}}}]}
            """;
    }

    [GeneratedRegex(@"\AFullyQualifiedName[~=][A-Za-z_][A-Za-z_0-9]*(?:\.[A-Za-z_][A-Za-z_0-9]*)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Filter();

    internal static ToolFunction Create(string agent, Func<ChatRoom?> room, VerifyToolSettings? settings = null)
    {
        var (schema, description) = settings switch
        {
            null or { Mode: VerifyToolSettings.Live } => (_schema,
                "Build the configured live .NET solution or build then test it in edit mode. Nearby agents share compilation. " +
                "Combine filters in one request. If blocked, resubmit after repair; do not poll or run a competing shell build."),
            { Mode: VerifyToolSettings.Snapshot, Solution: not null, Recipe: null } => (_snapshotSolutionSchema,
                "In edit mode, build or build then test the configured .NET solution on a private snapshot. Combine optional test filters in one request."),
            { Mode: VerifyToolSettings.Snapshot, Solution: null, Recipe: { Test: not null, FilterArgs: not null } recipe } => (FilteredRecipeSchema(recipe.TestOnly),
                recipe.TestOnly ? "In edit mode, run the configured tests on a private snapshot. Only action test is available, with optional filters."
                    : "In edit mode, build or build then test on a private snapshot. Only action test accepts optional filters."),
            { Mode: VerifyToolSettings.Snapshot, Solution: null, Recipe.TestOnly: true } => (_snapshotRecipeTestOnlySchema,
                "In edit mode, run the configured tests on a private snapshot. Only action test is available, without filters."),
            { Mode: VerifyToolSettings.Snapshot, Solution: null, Recipe.Test: not null } => (_snapshotRecipeTestSchema,
                "In edit mode, run the configured build or build then run the configured tests on a private snapshot. Pass only action."),
            { Mode: VerifyToolSettings.Snapshot, Solution: null, Recipe: not null } => (_snapshotRecipeBuildSchema,
                "In edit mode, run the configured build on a private snapshot. Only the build action is available."),
            _ => throw new ArgumentException("Expected effective settings for enabled verification.", nameof(settings))
        };
        return new ToolFunction(
            VerifyToolSettings.ToolName,
            description,
            schema,
            ToolAccess.Exec,
            (args, token) => settings is { Mode: VerifyToolSettings.Snapshot }
                ? RunSnapshotAsync(settings.Recipe, agent, room, args, token)
                : RunLiveAsync(agent, room(), args, token),
            managesOwnTimeout: true,
            truncation: ToolTruncation.HeadAndTail)
        {
            SequencingBudget = VerifyCoordinator.TotalLimit + VerifyCoordinator.CleanupGrace + TimeSpan.FromMinutes(2)
        };
    }

    private static Task<string> RunLiveAsync(string agent, ChatRoom? room, AIFunctionArguments args, CancellationToken token)
    {
        if (room?.Verification is not { } verification || room.Chat.IsClosed)
            return Task.FromResult(_unavailable);

        var action = ToolArgs.GetString(args, "action");
        var follow = ToolArgs.GetBool(args, "follow_edits");
        if (action is not ("build" or "test") || (args.ContainsKey("follow_edits") && follow is null))
            return Task.FromResult("error: Expected action build or test and an optional boolean follow_edits.");
        if (!TryReadFilters(args, action == "test", out var filters))
            return Task.FromResult(_invalidFilters);

        return verification.SubmitAsync(new VerifyRequest(agent, action == "test", filters, follow == true), token);
    }

    private static Task<string> RunSnapshotAsync(
        VerifyRecipeSettings? recipe,
        string agent,
        Func<ChatRoom?> room,
        AIFunctionArguments args,
        CancellationToken token)
    {
        var acceptsFilters = recipe is null or { Test: not null, FilterArgs: not null };
        if (args.Keys.Any(key => key != "action" && !(acceptsFilters && key == "filters")))
            return Task.FromResult(acceptsFilters ? "error: Snapshot Verify accepts only action and optional test filters." : "error: This Verify recipe accepts only action.");

        args.TryGetValue("action", out var rawAction);
        var action = rawAction switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
        var expected = recipe switch
        {
            { Test: null } => action == "build" ? null : "build",
            { TestOnly: true } => action == "test" ? null : "test",
            _ => action is "build" or "test" ? null : "build or test"
        };
        if (expected is not null)
            return Task.FromResult($"error: Expected action {expected}.");
        if (!TryReadFilters(args, action == "test", out var filters, recipeFilters: recipe is not null))
            return Task.FromResult(recipe is null ? _invalidFilters : "error: Only test accepts filters. Use 1–8 distinct test selectors of up to 256 characters, not command-line options.");

        var current = room();
        return current?.Verification is { } verification && !current.Chat.IsClosed
            ? verification.SubmitAsync(new VerifyRequest(agent, action == "test", filters, false), token)
            : Task.FromResult(_unavailable);
    }

    private static bool TryReadFilters(AIFunctionArguments args, bool test, out string[] filters, bool recipeFilters = false)
    {
        filters = [];
        if (!args.TryGetValue("filters", out var raw)) return true;
        if (!test || !ToolArgs.TryGetStringArray(raw, out var supplied) || supplied.Length is < 1 or > 8 ||
            supplied.Any(f => recipeFilters ? !VerifyRecipeSettings.IsTestFilter(f) : f.Length > 256 || !Filter().IsMatch(f)) ||
            supplied.Distinct(StringComparer.Ordinal).Count() != supplied.Length)
            return false;

        filters = supplied;
        return true;
    }
}
