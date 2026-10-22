using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Tools;

public sealed class InvalidToolCallToolTests : IDisposable
{
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-invalid-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    private async Task<string> InvokeAsync(string name, string raw, AIFunction? tool = null)
    {
        tool ??= InvalidToolCallTool.Create(["Read", "Grep", "Glob"]);
        var args = new Dictionary<string, object?> { ["name"] = name, ["raw"] = raw };
        var context = new FunctionInvocationContext
        {
            Function = tool,
            Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent("c1", tool.Name, args)
        };

        var invoker = new ToolInvoker(_sessionFolder, "sess", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);
        return Assert.IsType<string>(await invoker.InvokeAsync(context, CancellationToken.None));
    }

    /// <summary>
    /// Each malformed call is an <c>error:</c> result naming what went wrong: the sorted known tools for an unknown name,
    /// the tool for arguments that are not JSON, the raw markup for a call without a name.
    /// </summary>
    [Theory]
    [InlineData("Foo", "{}", "Glob, Grep, Read")]
    [InlineData("Read", "{\"file_path\":", "Read")]
    [InlineData("", "<tool_call>x", "<tool_call>x")]
    public async Task MalformedCall_IsAnErrorResult_NamingTheProblem(string name, string raw, string named)
    {
        string result = await InvokeAsync(name, raw);

        Assert.StartsWith("error:", result);
        Assert.Contains(named, result);
    }

    /// <summary>
    /// Over a function of the session's names, a tool added after the tool was made (an interactive start's MCP tools) is
    /// known at the next call.
    /// </summary>
    [Fact]
    public async Task OverTheSessionsNames_AToolAddedAfterwards_IsKnown()
    {
        List<string> names = ["Read"];
        var tool = InvalidToolCallTool.Create(() => names);
        Assert.Equal("error: unknown tool 'mcp__srv__echo'; available tools: Read", await InvokeAsync("mcp__srv__echo", "{", tool));

        names.Add("mcp__srv__echo");

        Assert.Equal("error: arguments for mcp__srv__echo are not a valid JSON object: {", await InvokeAsync("mcp__srv__echo", "{", tool));
    }
}
