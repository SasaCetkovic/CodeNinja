using System.Text.Json;
using System.Text.Json.Nodes;
using static CodeNinja.Cli.InteractiveRelayProtocol;

namespace CodeNinja.Cli;

internal static class AgyHooks
{
    // Agy ignores hooks in --settings. Mount one private workspace per child with --add-dir.
    public static string CreateFolder(IReadOnlyList<string> ownCommand, string socketPath, string token)
    {
        var command = ShellQuote.Join([.. ownCommand, InteractiveRelayCommand.Name, InteractiveRelayCommand.HookName, "--socket", socketPath, "--token", token]);
        JsonObject Handler(int timeout) => new() { ["type"] = "command", ["command"] = command, ["timeout"] = timeout };
        JsonArray Tools(string matcher) => new(new JsonObject { ["matcher"] = matcher, ["hooks"] = new JsonArray(Handler(InteractiveRelayCommand.TimeoutSeconds)) });
        var hooks = new JsonObject
        {
            // Agy merges hooks by name across workspaces. Keep this key independent of the private relay token.
            [$"codeninja-{Guid.NewGuid():N}"] = new JsonObject
            {
                ["PreInvocation"] = new JsonArray(Handler(InteractiveRelayCommand.TimeoutSeconds)),
                ["PreToolUse"] = Tools("^run_command$"),
                ["PostToolUse"] = Tools(".*"),
                ["Stop"] = new JsonArray(Handler(InteractiveRelayCommand.StopTimeoutSeconds))
            }
        };
        var folder = PrivateRuntimeFolder.Create();
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(folder, ".agents"));
            File.WriteAllText(Path.Combine(directory.FullName, "hooks.json"), hooks.ToJsonString());

            return folder;
        }
        catch
        {
            PrivateRuntimeFolder.TryDelete(folder);
            throw;
        }
    }

    public static string Context(string message)
    {
        var step = new JsonObject { ["systemMessage"] = new JsonObject { ["systemMessage"] = message } };

        return new JsonObject { ["injectSteps"] = new JsonArray(step) }.ToJsonString();
    }

    public static string Decision(string decision, string reason)
    {
        return new JsonObject { ["decision"] = decision, ["reason"] = reason }.ToJsonString();
    }

    public static string? Command(JsonElement hook)
    {
        return hook.TryGetProperty("toolCall", out var tool) && StringProperty(tool, "name") == "run_command" && tool.TryGetProperty("args", out var args)
            ? StringProperty(args, "CommandLine")
            : null;
    }

    // Stop supplies a transcript path, not the answer. Only read this conversation's log and
    // never fall back to a previous turn or to tool output when the current turn has no answer.
    public static string? ReadAnswer(string? path, string conversation, int firstStep)
    {
        if (firstStep < 0 || TranscriptPath(path, conversation) is not { } transcript)
        {
            return null;
        }

        string? answer = null;
        foreach (var line in File.ReadLines(transcript))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var step = document.RootElement;
            if (StringProperty(step, "type") == "PLANNER_RESPONSE" && StringProperty(step, "source") == "MODEL" &&
                step.TryGetProperty("step_index", out var index) && index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var number) && number >= firstStep)
            {
                // A truncated final response supersedes any earlier progress message, too.
                var truncated = step.TryGetProperty("truncated_fields", out var fields) && fields.ValueKind == JsonValueKind.Array &&
                    fields.EnumerateArray().Any(field => field.ValueKind == JsonValueKind.String && field.ValueEquals("content"));
                answer = !truncated && StringProperty(step, "status") == "DONE" ? StringProperty(step, "content") : null;
            }
        }

        return answer;
    }

    private static string? TranscriptPath(string? path, string conversation)
    {
        if (path is null || !Path.IsPathFullyQualified(path) || !Guid.TryParseExact(conversation, "D", out _))
        {
            return null;
        }

        var file = new FileInfo(path);
        if (file.FullName != path || file.Name is not ("transcript.jsonl" or "transcript_full.jsonl") ||
            file.Directory is not { Name: "logs" } logs || logs.Parent is not { Name: ".system_generated" } system || system.Parent is not { } root ||
            root.Name != conversation || root.LinkTarget is not null || system.LinkTarget is not null || logs.LinkTarget is not null)
        {
            return null;
        }

        // The Stop hook can point at the compact log even when Agy wrote a complete copy beside it.
        if (file.Name == "transcript.jsonl")
        {
            var full = new FileInfo(Path.Combine(logs.FullName, "transcript_full.jsonl"));
            if (full.Exists)
            {
                file = full;
            }
        }

        return file.LinkTarget is null ? file.FullName : null;
    }
}
