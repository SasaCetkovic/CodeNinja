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
        JsonArray Tools(string matcher) => [new JsonObject { ["matcher"] = matcher, ["hooks"] = new JsonArray(Handler(InteractiveRelayCommand.TimeoutSeconds)) }];
        var hooks = new JsonObject
        {
            ["codeninja"] = new JsonObject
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
        if (path is null || !Path.IsPathFullyQualified(path) || Path.GetFileName(path) is not ("transcript.jsonl" or "transcript_full.jsonl") ||
            !path.EndsWith(Path.DirectorySeparatorChar + Path.Combine(conversation, ".system_generated", "logs", Path.GetFileName(path)), StringComparison.Ordinal))
        {
            return null;
        }

        string? answer = null;
        foreach (var line in File.ReadLines(path))
        {
            using var document = JsonDocument.Parse(line);
            var step = document.RootElement;
            if (StringProperty(step, "type") == "PLANNER_RESPONSE" && StringProperty(step, "source") == "MODEL" && StringProperty(step, "status") == "DONE" &&
                step.TryGetProperty("step_index", out var index) && index.TryGetInt32(out var number) && number >= firstStep)
            {
                answer = StringProperty(step, "content");
            }
        }

        return answer;
    }
}
