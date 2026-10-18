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

    private async Task<string> InvokeAsync(string name, string raw)
    {
        var tool = InvalidToolCallTool.Create(["Read", "Grep", "Glob"]);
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
}
