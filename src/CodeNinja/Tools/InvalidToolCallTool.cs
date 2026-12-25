namespace CodeNinja.Tools;

/// <summary>Keep this fallback in FICC's <c>AdditionalTools</c> so the model can't select it as a regular tool.</summary>
public static class InvalidToolCallTool
{
    public const string Name = "InvalidToolCall";

    private const string _Description = "Reports a malformed tool call back to the model as an error.";

    private const string _Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "name": { "type": "string", "description": "The tool name the model used" },
                                      "raw": { "type": "string", "description": "The raw arguments or markup of the malformed call" }
                                    },
                                    "required": ["name", "raw"],
                                    "additionalProperties": false
                                  }
                                  """;

    public static ToolFunction Create(IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        var known = toolNames.ToList();

        return Create(() => known);
    }

    // Interactive sessions can add MCP tools after startup, so look up names at call time.
    public static ToolFunction Create(Func<IEnumerable<string>> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Read, (args, _) =>
        {
            var known = toolNames().Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var name = ToolArgs.GetString(args, "name") ?? string.Empty;
            var raw = ToolArgs.GetString(args, "raw") ?? string.Empty;

            string result;
            if (string.IsNullOrWhiteSpace(name))
            {
                result = $"error: malformed tool call with no tool name; raw: {raw}";
            }
            else if (known.Contains(name, StringComparer.Ordinal))
            {
                result = $"error: arguments for {name} are not a valid JSON object: {raw}";
            }
            else
            {
                result = $"error: unknown tool '{name}'; available tools: {string.Join(", ", known)}";
            }

            return Task.FromResult(result);
        });
    }
}