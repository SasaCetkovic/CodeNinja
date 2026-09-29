using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class InvalidToolCallToolTests : IDisposable
{
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-invalid-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    private async Task<string> InvokeAsync(string name, string raw)
    {
        var tool = InvalidToolCallTool.Create(["Read", "Grep", "Glob"]);
        var args = new Dictionary<string, object?> { ["name"] = name, ["raw"] = raw };
        var context = new FunctionInvocationContext
        {
            Function = tool,
            Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent("c1", InvalidToolCallTool.Name, args)
        };

        var invoker = new ToolInvoker(_sessionFolder, "sess", new ToolSettings());
        return Assert.IsType<string>(await invoker.InvokeAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task UnknownName_ListsSortedAvailableTools()
    {
        Assert.Equal("error: unknown tool 'Foo'; available tools: Glob, Grep, Read", await InvokeAsync("Foo", "{}"));
    }

    [Fact]
    public async Task KnownName_ReportsInvalidJsonArguments()
    {
        Assert.Equal("error: arguments for Read are not a valid JSON object: {\"file_path\":", await InvokeAsync("Read", "{\"file_path\":"));
    }

    [Fact]
    public async Task BlankName_ReportsMalformedCallWithRaw()
    {
        Assert.Equal("error: malformed tool call with no tool name; raw: <tool_call>x", await InvokeAsync("", "<tool_call>x"));
    }

    [Fact]
    public void Tool_HasSchemaAndReadAccess()
    {
        var tool = InvalidToolCallTool.Create(["Read"]);
        Assert.Equal("InvalidToolCall", tool.Name);
        Assert.Equal("read", tool.AdditionalProperties["cn.access"]);
        Assert.Equal(["name", "raw"], tool.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }
}
