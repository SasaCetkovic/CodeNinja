using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tools;
using Json.Schema;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyToolsTests
{
    private const string _unavailable = "error: Verification is unavailable in this session.";

    [Fact]
    public void OmittedSettingsUseUnchangedLiveCapabilities()
    {
        var legacy = VerifyTools.Create("main", () => null);
        var configured = VerifyTools.Create("main", () => null, new(VerifyToolSettings.Live, "Sample.slnx"));
        Assert.Equal(legacy.Description, configured.Description);
        Assert.Equal(legacy.JsonSchema.GetRawText(), configured.JsonSchema.GetRawText());
        Assert.Equal(ToolAccess.Exec, ToolFunction.GetAccess(legacy));
        Assert.Equal(new[] { "action", "filters", "follow_edits" }, legacy.JsonSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name));
        Assert.Contains("live .NET solution", legacy.Description);
    }

    [Theory]
    [InlineData("solution", "{\"action\":\"build\"}", true)]
    [InlineData("solution", "{\"action\":\"test\"}", true)]
    [InlineData("solution", "{\"action\":\"test\",\"filters\":[\"FullyQualifiedName~Some.Suite\",\"FullyQualifiedName=Some.Suite.Test\"]}", true)]
    [InlineData("solution", "{\"action\":\"build\",\"filters\":[\"FullyQualifiedName~Some.Suite\"]}", false)]
    [InlineData("solution", "{\"action\":\"test\",\"filters\":[\"Category=Smoke\"]}", false)]
    [InlineData("solution", "{\"action\":\"test\",\"filters\":[\"FullyQualifiedName~Some.Suite\",\"FullyQualifiedName~Some.Suite\"]}", false)]
    [InlineData("solution", "{\"action\":\"test\",\"filters\":[]}", false)]
    [InlineData("solution", "{\"action\":\"test\",\"filters\":null}", false)]
    [InlineData("solution", "{\"action\":\"build\",\"follow_edits\":false}", false)]
    [InlineData("build", "{\"action\":\"build\"}", true)]
    [InlineData("build", "{\"action\":\"test\"}", false)]
    [InlineData("build", "{\"action\":\"build\",\"command\":\"dotnet\"}", false)]
    [InlineData("build", "{\"action\":\"build\",\"follow_edits\":false}", false)]
    [InlineData("test", "{\"action\":\"build\"}", true)]
    [InlineData("test", "{\"action\":\"test\"}", true)]
    [InlineData("test", "{\"action\":\"test\",\"filters\":[\"FullyQualifiedName~Some.Suite\"]}", false)]
    [InlineData("test", "{\"action\":\"test\",\"follow_edits\":null}", false)]
    [InlineData("test", "{\"action\":\"TEST\"}", false)]
    [InlineData("test", "{\"action\":[\"test\"]}", false)]
    [InlineData("test", "{}", false)]
    [InlineData("test-only", "{\"action\":\"test\"}", true)]
    [InlineData("test-only", "{\"action\":\"build\"}", false)]
    [InlineData("test-only", "{\"action\":\"test\",\"filters\":[\"FullyQualifiedName~Some.Suite\"]}", false)]
    [InlineData("test-only", "{\"action\":\"test\",\"follow_edits\":true}", false)]
    [InlineData("test-only", "{}", false)]
    [InlineData("filtered", "{\"action\":\"build\"}", true)]
    [InlineData("filtered", "{\"action\":\"build\",\"filters\":[\"smoke\"]}", false)]
    [InlineData("filtered", "{\"action\":\"test\"}", true)]
    [InlineData("filtered", "{\"action\":\"test\",\"filters\":[\"smoke\",\"tests/demo.py::test_case\"]}", true)]
    [InlineData("filtered", "{\"action\":\"test\",\"filters\":[\"smoke\",\"smoke\"]}", false)]
    [InlineData("filtered", "{\"action\":\"test\",\"filters\":[\"--help\"]}", false)]
    [InlineData("filtered", "{\"action\":\"test\",\"filters\":[]}", false)]
    [InlineData("filtered", "{\"action\":\"test\",\"filters\":[42]}", false)]
    [InlineData("filtered-only", "{\"action\":\"test\"}", true)]
    [InlineData("filtered-only", "{\"action\":\"test\",\"filters\":[\"smoke\"]}", true)]
    [InlineData("filtered-only", "{\"action\":\"build\"}", false)]
    [InlineData("filtered-only", "{\"action\":\"test\",\"filters\":[\"../outside\"]}", false)]
    [InlineData("filtered-only", "{\"action\":\"test\",\"filters\":[\"a\",\"b\",\"c\",\"d\",\"e\",\"f\",\"g\",\"h\",\"i\"]}", false)]
    [InlineData("filtered-only", "{\"action\":\"test\",\"filterArgs\":[\"smoke\"]}", false)]
    public Task SnapshotSchemaAndDirectInvocationEnforceCapabilities(string capability, string json, bool valid) => AssertInvocationAsync(capability, json, valid);

    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public Task RecipeSelectorLengthIsBounded(int length, bool valid) =>
        AssertInvocationAsync("filtered", "{\"action\":\"test\",\"filters\":[\"" + new string('a', length) + "\"]}", valid);

    private static async Task AssertInvocationAsync(string capability, string json, bool valid)
    {
        int roomLookups = 0;
        var tool = VerifyTools.Create("main", () => { roomLookups++; return null; }, SnapshotSettings(capability));
        var input = JsonElement.Parse(json);
        Assert.Equal(valid, JsonSchema.Build(tool.JsonSchema).Evaluate(input, new EvaluationOptions()).IsValid);
        var arguments = new AIFunctionArguments();
        foreach (var property in input.EnumerateObject()) arguments.Add(property.Name, property.Value);

        var result = Assert.IsType<string>(await tool.InvokeAsync(arguments, CancellationToken.None));

        Assert.Equal(valid ? 1 : 0, roomLookups);
        if (valid) Assert.Equal(_unavailable, result);
        else Assert.StartsWith("error:", result);
    }

    private static VerifyToolSettings SnapshotSettings(string capability) => capability switch
    {
        "solution" => new(VerifyToolSettings.Snapshot, "Sample.slnx"),
        "test-only" or "filtered-only" => new(VerifyToolSettings.Snapshot, Recipe: new()
        {
            Inputs = ["src"], Test = ["example-test"],
            FilterArgs = capability == "filtered-only" ? ["{filter}"] : null
        }),
        _ => new(VerifyToolSettings.Snapshot, Recipe: new()
        {
            Inputs = ["src"], Outputs = ["build"], Build = ["example-build"],
            Test = capability is "test" or "filtered" ? ["example-test"] : null,
            FilterArgs = capability == "filtered" ? ["--select", "{filter}"] : null
        })
    };
}
