using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

public sealed class SkillToolFactoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-skill-tool-factory-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private string WriteSkill(string name, string body, string newline = "\n")
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, ".agents", "skills", name)).FullName;
        string path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, $"---{newline}name: {name}{newline}description: Test skill {name}{newline}---{newline}" + body);
        return path;
    }

    private SkillCatalog CreateCatalog() => SkillCatalog.Discover(_root, userHomeOverride: Path.Combine(_root, "home"));

    [Fact]
    public void Create_NullCatalogProvider_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => SkillToolFactory.Create(null!));
    }

    [Fact]
    public void Create_DefaultProperties_MatchCanonicalMetadata()
    {
        var catalog = SkillCatalog.Empty;
        var tool = SkillToolFactory.Create(() => catalog);

        Assert.Equal(SkillActivation.Name, tool.Name);
        Assert.Equal(SkillToolFactory.DefaultDescription, tool.Description);
        Assert.Equal(ToolFunction.Canonicalize(SkillActivation.Schema).GetRawText(), tool.JsonSchema.GetRawText());
        Assert.Equal("read", ToolFunction.ToolAccess(tool));
    }

    [Fact]
    public void Description_NamesTheSessionShellTool()
    {
        Assert.Equal(SkillToolFactory.DefaultDescription, SkillToolFactory.Description("Bash"));
        Assert.Equal(
            "Activate a skill from the available skills catalog. Returns its complete instructions and base directory. Read resources with Read and execute scripts with PowerShell when needed.",
            SkillToolFactory.Description("PowerShell"));
    }

    [Fact]
    public void Create_CustomDescription_PreservesProvidedDescription()
    {
        var catalog = SkillCatalog.Empty;
        const string custom = "Custom description for skill tool";
        var tool = SkillToolFactory.Create(() => catalog, description: custom);

        Assert.Equal(custom, tool.Description);
    }

    [Fact]
    public async Task Create_InvokeAsync_ActivatesSkillFromCatalog()
    {
        string body = "This is the body of the test skill.";
        string path = WriteSkill("my-skill", body);
        var catalog = CreateCatalog();
        var tool = SkillToolFactory.Create(() => catalog);

        var args = new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "my-skill" });
        var result = await tool.InvokeAsync(args);

        string text = Assert.IsType<string>(result);
        Assert.StartsWith("Skill activated: \"my-skill\"\nBase directory: " + JsonSerializer.Serialize(Path.GetDirectoryName(path)) + "\n\n", text);
        Assert.EndsWith(body, text);
    }

    [Fact]
    public async Task Create_InvokeAsync_UnknownSkill_ReturnsErrorMessage()
    {
        var catalog = SkillCatalog.Empty;
        var tool = SkillToolFactory.Create(() => catalog);

        var args = new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "non-existent" });
        var result = await tool.InvokeAsync(args);

        string text = Assert.IsType<string>(result);
        Assert.StartsWith("error: unknown skill \"non-existent\"", text);
    }

    [Fact]
    public async Task Create_InvokeAsync_ExceedingMaxResultChars_TriggersWarning()
    {
        string body = "A long body that exceeds the limit";
        WriteSkill("long-skill", body);
        var catalog = CreateCatalog();
        var warnings = new List<string>();

        var tool = SkillToolFactory.Create(
            () => catalog,
            () => 5,
            warningAction: warnings.Add);

        var args = new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "long-skill" });
        var result = await tool.InvokeAsync(args);

        string text = Assert.IsType<string>(result);
        Assert.Contains(body, text);
        var warning = Assert.Single(warnings);
        Assert.Contains("long-skill", warning);
        Assert.Contains("tools.maxResultChars", warning);
    }

    [Fact]
    public async Task Create_InvokeAsync_AlreadyLoadedInTranscriptProvider_ReturnsAlreadyLoaded()
    {
        WriteSkill("cached-skill", "body");
        var catalog = CreateCatalog();

        List<ChatMessage> transcript =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Skill", new Dictionary<string, object?> { ["name"] = "cached-skill" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Skill activated: \"cached-skill\"\nBase directory: \"dir\"\n\nbody")])
        ];

        var tool = SkillToolFactory.Create(
            () => catalog,
            transcriptProvider: () => transcript);

        var args = new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "cached-skill" });
        var result = await tool.InvokeAsync(args);

        string text = Assert.IsType<string>(result);
        Assert.Equal("Skill already loaded: \"cached-skill\"", text);
    }

    [Fact]
    public void Create_PreserveSuccessfulResult_IsTrue()
    {
        var tool = SkillToolFactory.Create(() => SkillCatalog.Empty);
        Assert.True(tool.PreserveSuccessfulResult);
    }

    [Fact]
    public void Create_InvocationCompleted_IsNotNullAndInvokable()
    {
        var tool = SkillToolFactory.Create(() => SkillCatalog.Empty);
        Assert.NotNull(tool.InvocationCompleted);

        var call = new FunctionCallContent("call1", "Skill", new Dictionary<string, object?> { ["name"] = "test-skill" });
        var context = new FunctionInvocationContext { CallContent = call, Messages = [] };
        tool.InvocationCompleted(context, "Skill activated: \"test-skill\"");
    }

    [Fact]
    public async Task Create_InvokeAsync_ToolArgs_GetString_EdgeCases()
    {
        WriteSkill("skill-1", "body-1");
        var catalog = CreateCatalog();
        var tool = SkillToolFactory.Create(() => catalog);

        // 1. Empty arguments -> name resolves to "" -> unknown skill ""
        var emptyResult = await tool.InvokeAsync(new AIFunctionArguments());
        var emptyText = Assert.IsType<string>(emptyResult);
        Assert.StartsWith("error: unknown skill \"\"", emptyText);

        // 2. JsonElement string
        using var jsonDoc = JsonDocument.Parse("\"skill-1\"");
        var jsonArgs = new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = jsonDoc.RootElement.Clone() });
        var jsonResult = await tool.InvokeAsync(jsonArgs);
        var jsonText = Assert.IsType<string>(jsonResult);
        Assert.StartsWith("Skill activated: \"skill-1\"", jsonText);

        // 3. Non-string integer argument -> name resolves to "123" -> unknown skill "123"
        var intArgs = new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = 123 });
        var intResult = await tool.InvokeAsync(intArgs);
        var intText = Assert.IsType<string>(intResult);
        Assert.StartsWith("error: unknown skill \"123\"", intText);
    }

    [Fact]
    public async Task Create_InvokeAsync_CurrentContextMessages_TakesPrecedenceOverTranscriptProvider()
    {
        WriteSkill("context-skill", "body");
        WriteSkill("transcript-skill", "body");
        var catalog = CreateCatalog();

        List<ChatMessage> transcriptMessages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("t1", "Skill", new Dictionary<string, object?> { ["name"] = "transcript-skill" })]),
            new(ChatRole.Tool, [new FunctionResultContent("t1", "Skill activated: \"transcript-skill\"\nBase directory: \"dir\"\n\nbody")])
        ];

        List<ChatMessage> contextMessages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Skill", new Dictionary<string, object?> { ["name"] = "context-skill" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Skill activated: \"context-skill\"\nBase directory: \"dir\"\n\nbody")])
        ];

        var tool = SkillToolFactory.Create(
            () => catalog,
            transcriptProvider: () => transcriptMessages);

        var property = typeof(FunctionInvokingChatClient).GetProperty("CurrentContext", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        var prevContext = property?.GetValue(null);
        try
        {
            var testContext = new FunctionInvocationContext
            {
                Messages = contextMessages
            };
            if (property?.GetSetMethod(true) != null)
            {
                property.SetValue(null, testContext);
            }
            else
            {
                var field = typeof(FunctionInvokingChatClient).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                    .FirstOrDefault(f => f.FieldType == typeof(System.Threading.AsyncLocal<FunctionInvocationContext>));
                var asyncLocal = (System.Threading.AsyncLocal<FunctionInvocationContext>?)field?.GetValue(null);
                Assert.NotNull(asyncLocal);
                asyncLocal.Value = testContext;
            }

            // "context-skill" is in CurrentContext.Messages, so it should report already loaded
            var result1 = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "context-skill" }));
            Assert.Equal("Skill already loaded: \"context-skill\"", Assert.IsType<string>(result1));

            // "transcript-skill" is ONLY in transcriptProvider, but CurrentContext has non-null Messages, so transcriptProvider is ignored
            var result2 = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "transcript-skill" }));
            Assert.StartsWith("Skill activated: \"transcript-skill\"", Assert.IsType<string>(result2));
        }
        finally
        {
            if (property?.GetSetMethod(true) != null)
            {
                property.SetValue(null, prevContext);
            }
            else
            {
                var field = typeof(FunctionInvokingChatClient).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                    .FirstOrDefault(f => f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(System.Threading.AsyncLocal<>));
                var asyncLocal = field?.GetValue(null) as dynamic;
                if (asyncLocal != null)
                {
                    asyncLocal.Value = prevContext;
                }
            }
        }
    }
}
