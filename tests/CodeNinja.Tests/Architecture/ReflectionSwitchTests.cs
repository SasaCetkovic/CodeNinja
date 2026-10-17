using System.Text.Json;

namespace CodeNinja.Tests.Architecture;

/// <summary>
/// The product's runtimeconfig turns reflection-based System.Text.Json off, so the tool build has the native binary's
/// JSON behaviour (docs/native-aot.md); the test bin holds it next to the test host's own. The test host runs with it off
/// too, so every test sees that behaviour.
/// </summary>
public sealed class ReflectionSwitchTests
{
    [Fact]
    public void ProductRuntimeConfig_TurnsReflectionBasedJsonOff()
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CodeNinja.runtimeconfig.json")));

        var value = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties")
            .GetProperty("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault");
        Assert.Equal(JsonValueKind.False, value.ValueKind);
    }

    [Fact]
    public void TestHost_RunsWithReflectionBasedJsonOff()
    {
        Assert.False(JsonSerializer.IsReflectionEnabledByDefault);
    }
}
