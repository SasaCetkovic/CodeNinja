using CodeNinja.Config;
using CodeNinja.Exceptions;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Strict settings validation: one invalid file per error class fails naming the file and the dotted key path, and a
/// valid file with hooks and an MCP server loads as written.
/// </summary>
public class SettingsValidationTests
{
    private static Settings LoadFile(string json)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, json);
            return SettingsLoader.LoadAndValidateSettingsFile(tempFile);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void ZshSettings_MergePerKey_IndependentlyOfBash()
    {
        var user = LoadFile("""{"tools":{"shell":"zsh","bash":{"timeout":8},"zsh":{"timeout":17,"readOnlyPrefixes":["ls"]}}}""");
        var project = LoadFile("""{"tools":{"zsh":{"readOnlyPrefixes":["git status"]}}}""");
        var tools = SettingsLoader.MergeSettings(user, project).Tools!;
        Assert.Equal(Shells.Zsh, tools.Shell);
        Assert.Equal(17, tools.Zsh!.Timeout);
        Assert.Equal(["git status"], tools.Zsh.ReadOnlyPrefixes);
        Assert.Equal(8, tools.Bash!.Timeout);
        Assert.Null(tools.Bash.ReadOnlyPrefixes);
    }

    [Theory]
    // Syntax error.
    [InlineData("""{ "tools": { """, "syntax")]
    // Unknown key at the root and in a nested object.
    [InlineData("""{ "unrecognizedKey": "someValue" }""", "unrecognizedKey")]
    [InlineData("""{ "tools": { "unexpectedSetting": 42 } }""", "tools.unexpectedSetting")]
    // Wrong value type, and null for a key.
    [InlineData("""{ "search": { "respectIgnore": "not_a_boolean" } }""", "search.respectIgnore")]
    [InlineData("""{ "tools": null }""", "tools")]
    // Out of range: a percentage, a positive integer and a non-negative integer.
    [InlineData("""{ "context": { "warnPercent": 101 } }""", "context.warnPercent")]
    [InlineData("""{ "context": { "archive": "true" } }""", "context.archive")]
    [InlineData("""{ "tools": { "maxResultChars": 0 } }""", "tools.maxResultChars")]
    [InlineData("""{ "tools": { "shell": "Zsh" } }""", "tools.shell")]
    [InlineData("""{ "tools": { "zsh": { "timeout": 0 } } }""", "tools.zsh.timeout")]
    [InlineData("""{ "tools": { "zsh": { "readOnlyPrefixes": [""] } } }""", "tools.zsh.readOnlyPrefixes")]
    [InlineData("""{ "tools": { "maxRepairs": -1 } }""", "tools.maxRepairs")]
    [InlineData("""{ "tools": { "read": { "maxFullChars": 0 } } }""", "tools.read.maxFullChars")]
    [InlineData("""{ "tools": { "read": { "maxFullChars": "x" } } }""", "tools.read.maxFullChars")]
    [InlineData("""{ "tools": { "read": { "maxChars": 1 } } }""", "tools.read.maxChars")]
    // A list of commands holding an empty one.
    [InlineData("""{ "handoff": { "testCommands": [""] } }""", "handoff.testCommands")]
    // Not one of the allowed values, also as an entry of a named map.
    [InlineData("""{ "hooks": { "askDefault": "block" } }""", "hooks.askDefault")]
    [InlineData("""{ "agents": { "runners": { "reviewer": "claude", "*": "gemini" } } }""", "agents.runners.*")]
    [InlineData("""{ "agents": { "routing": { "policy": "cheapest" } } }""", "agents.routing.policy")]
    [InlineData("""{ "agents": { "routing": { "deniedProviders": [""] } } }""", "agents.routing.deniedProviders")]
    [InlineData("""{ "agents": { "routing": { "ceiling": 1 } } }""", "agents.routing.ceiling")]
    // Both interactive runners accept a boolean, a positive integer, and nothing else.
    [InlineData("""{ "agents": { "agy": true } }""", "agents.agy")]
    [InlineData("""{ "agents": { "agy": { "interactive": "yes" } } }""", "agents.agy.interactive")]
    [InlineData("""{ "agents": { "agy": { "idleMinutes": 0 } } }""", "agents.agy.idleMinutes")]
    [InlineData("""{ "agents": { "agy": { "idleMinutes": -1 } } }""", "agents.agy.idleMinutes")]
    [InlineData("""{ "agents": { "agy": { "idleMinutes": 1.5 } } }""", "agents.agy.idleMinutes")]
    [InlineData("""{ "agents": { "agy": { "panes": true } } }""", "agents.agy.panes")]
    [InlineData("""{ "agents": { "claude": { "interactive": "yes" } } }""", "agents.claude.interactive")]
    [InlineData("""{ "agents": { "claude": { "idleMinutes": 0 } } }""", "agents.claude.idleMinutes")]
    [InlineData("""{ "agents": { "claude": { "idleMinutes": 1.5 } } }""", "agents.claude.idleMinutes")]
    [InlineData("""{ "agents": { "claude": { "panes": true } } }""", "agents.claude.panes")]
    // The question keys: a positive integer, an integer from 0 to 1000, and nothing else.
    [InlineData("""{ "agents": { "questions": { "timeoutMinutes": 0 } } }""", "agents.questions.timeoutMinutes")]
    [InlineData("""{ "agents": { "questions": { "timeoutMinutes": 1.5 } } }""", "agents.questions.timeoutMinutes")]
    [InlineData("""{ "agents": { "questions": { "maxPerWindow": -1 } } }""", "agents.questions.maxPerWindow")]
    [InlineData("""{ "agents": { "questions": { "maxPerWindow": 1001 } } }""", "agents.questions.maxPerWindow")]
    [InlineData("""{ "agents": { "questions": { "maxPerWindow": 1.5 } } }""", "agents.questions.maxPerWindow")]
    [InlineData("""{ "agents": { "questions": { "timeout": 7 } } }""", "agents.questions.timeout")]
    [InlineData("""{ "jev": { "claude": { "dialog": { "threshold": 2 } } } }""", "jev.claude.dialog.threshold")]
    [InlineData("""{ "jev": { "claude": { "prompt": {} } } }""", "jev.claude.prompt")]
    [InlineData("""{ "jev": { "agy": { "dialog": { "threshold": 2 } } } }""", "jev.agy.dialog.threshold")]
    [InlineData("""{ "jev": { "agy": { "dialog": { "enabled": "true" } } } }""", "jev.agy.dialog.enabled")]
    [InlineData("""{ "jev": { "agy": { "prompt": {} } } }""", "jev.agy.prompt")]
    // jev.input holds exactly the two question points.
    [InlineData("""{ "jev": { "input": { "escalate": { "threshold": -0.1 } } } }""", "jev.input.escalate.threshold")]
    [InlineData("""{ "jev": { "input": { "reply": { "enabled": "yes" } } } }""", "jev.input.reply.enabled")]
    [InlineData("""{ "jev": { "input": { "reply": { "timeout": 2 } } } }""", "jev.input.reply.timeout")]
    [InlineData("""{ "jev": { "input": { "dialog": {} } } }""", "jev.input.dialog")]
    [InlineData("""{ "jev": { "input": true } }""", "jev.input")]
    [InlineData("""{ "editor": { "variable": "visual" } }""", "editor.variable")]
    [InlineData("""{ "tmux": { "enabled": "yes" } }""", "tmux.enabled")]
    [InlineData("""{ "tmux": { "statusPane": 1 } }""", "tmux.statusPane")]
    [InlineData("""{ "tmux": { "panes": true } }""", "tmux.panes")]
    [InlineData("""{ "herdr": { "enabled": "no" } }""", "herdr.enabled")]
    [InlineData("""{ "herdr": { "metadata": "yes" } }""", "herdr.metadata")]
    [InlineData("""{ "herdr": { "panes": 1 } }""", "herdr.panes")]
    [InlineData("""{ "herdr": { "pane": "w1:p1" } }""", "herdr.pane")]
    // The chat limits: positive integers, and a wake budget from 0 to 1000.
    [InlineData("""{ "chat": { "maxMessageChars": 0 } }""", "chat.maxMessageChars")]
    [InlineData("""{ "chat": { "maxMessages": -1 } }""", "chat.maxMessages")]
    [InlineData("""{ "chat": { "maxDeliveryMessages": "20" } }""", "chat.maxDeliveryMessages")]
    [InlineData("""{ "chat": { "maxWakeRuns": 1001 } }""", "chat.maxWakeRuns")]
    [InlineData("""{ "chat": { "maxWakeRuns": -1 } }""", "chat.maxWakeRuns")]
    [InlineData("""{ "chat": { "wakeRuns": 1 } }""", "chat.wakeRuns")]
    // A path through an array names the index.
    [InlineData("""{ "hooks": { "preToolUse": [ { "matcher": "bash", "hooks": [ { "type": "command", "command": "x", "timout": 5 } ] } ] } }""",
        "hooks.preToolUse[0].hooks[0].timout")]
    // A typo in an MCP server definition.
    [InlineData("""{ "mcp": { "servers": { "fs": { "comand": "npx" } } } }""", "mcp.servers.fs.comand")]
    // Only built-ins can omit the extension map. Explicit mappings must be unambiguous.
    [InlineData("""{ "lsp": { "servers": { "cobol": { "command": "cobol-ls" } } } }""", "lsp.servers.cobol.languageIds")]
    [InlineData("""{ "lsp": { "servers": { " ": { "command": "x", "languageIds": { ".x": "x" } } } } }""", "lsp.servers. ")]
    [InlineData("""{ "lsp": { "servers": { "x": { "languageIds": { ".x": "x" } } } } }""", "lsp.servers.x.command")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": {} } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": [".x"] } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": { "x": "x" } } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": { ".a.b": "x" } } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": { ".x": "  " } } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": { ".x": 1 } } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": { ".x": "x", ".X": "y" } } } } }""", "lsp.servers.x.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "x": { "command": "x", "languageIds": { ".x": "x" } }, "y": { "command": "y", "languageIds": { ".X": "y" } } } } }""", "lsp.servers.y.languageIds")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "a", "rootMarkers": [" "] } } } }""", "lsp.servers.go.rootMarkers")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "a", "rootMarkers": ["../go.mod"] } } } }""", "lsp.servers.go.rootMarkers")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "a", "rootMarkers": ["go.*"] } } } }""", "lsp.servers.go.rootMarkers")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "a" }, "go": { "command": "b" } } } }""", "lsp.servers.go")]
    [InlineData("""{ "lsp": { "servers": { "go": { "args": ["serve"] } } } }""", "lsp.servers.go.command")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": " " } } } }""", "lsp.servers.go.command")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "gopls", "env": {} } } } }""", "lsp.servers.go.env")]
    [InlineData("""{ "lsp": { "servers": { "go": { "command": "a" }, "Go": { "command": "b" } } } }""", "lsp.servers.Go")]
    [InlineData("""{ "lsp": { "timeout": 0 } }""", "lsp.timeout")]
    // A combination of provider keys that cannot work: the ChatGPT sign-in needs the Responses protocol.
    [InlineData("""{ "providers": { "sub": { "endpoint": "https://e", "protocol": "chat-completions", "auth": "chatgpt" } } }""",
        "providers.sub.protocol")]
    public void LoadAndValidateSettingsFile_EachErrorClass_ThrowsNamingFileAndKey(string json, string expectedKey)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, json);

            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(tempFile));

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal(expectedKey, ex.Key);
            Assert.Contains(tempFile, ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    /// <summary>
    /// The I/O matrix's invalid-element row: each broken <c>profiles</c> element fails naming the file and
    /// <c>profiles[&lt;i&gt;].&lt;key&gt;</c>, and the keys of the old object form get a hint.
    /// </summary>
    [Theory]
    [InlineData("""{ "type": "main", "provider": "zhipu", "model": "m" }""", "profiles[1].name", "Missing required key 'profiles[1].name'")]
    [InlineData("""{ "name": " ", "type": "main", "provider": "zhipu", "model": "m" }""", "profiles[1].name", "non-blank")]
    [InlineData("""{ "name": "x", "provider": "zhipu", "model": "m" }""", "profiles[1].type", "Missing required key")]
    [InlineData("""{ "name": "x", "type": "Main", "provider": "zhipu", "model": "m" }""", "profiles[1].type", "Expected 'main' or 'sub'")]
    [InlineData("""{ "name": "x", "type": "main", "model": "m" }""", "profiles[1].provider", "Missing required key")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu" }""", "profiles[1].model", "Missing required key")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "codex" }""", "profiles[1].type", "type must be 'sub'")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "claude", "promptVariant": "glm" }""", "profiles[1].promptVariant", "not allowed")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "agy", "model": "m", "loopLimit": 3 }""", "profiles[1].loopLimit", "not allowed")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "opencode", "effort": "high" }""", "profiles[1].model", "variant")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "codex", "model": " " }""", "profiles[1].model", "non-blank")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "claude", "effort": "" }""", "profiles[1].effort", "non-blank")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "opencode", "model": "", "effort": "high" }""", "profiles[1].model", "non-blank")]
    // endpoint, apiKey and protocol belong to the provider definition now.
    [InlineData("""{ "name": "x", "type": "main", "provider": "acme", "model": "m", "endpoint": "https://e" }""", "profiles[1].endpoint",
        "'endpoint' is no longer a profile key; define the provider under providers.<name>")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "apiKey": "${K}" }""", "profiles[1].apiKey",
        "'apiKey' is no longer a profile key; define the provider under providers.<name>")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "protocol": "responses" }""", "profiles[1].protocol",
        "'protocol' is no longer a profile key; define the provider under providers.<name>")]
    [InlineData("""{ "name": "x", "type": "sub", "provider": "codex", "endpoint": "https://e" }""", "profiles[1].endpoint", "no longer a profile key")]
    [InlineData("""{ "name": "A", "type": "main", "provider": "zhipu", "model": "m" }""", "profiles[1].name", "already used by profiles[0]")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "cost": "cheap" }""", "profiles[1].cost",
        "Expected 'subscription', 'economy', 'standard' or 'premium'")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "modelId": "m" }""", "profiles[1].modelId", "'modelId' is now 'model'")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "reasoningEffort": "high" }""", "profiles[1].reasoningEffort",
        "'reasoningEffort' is now 'effort'")]
    [InlineData("""{ "name": "x", "type": "main", "provider": { "endpoint": "https://e" }, "model": "m" }""", "profiles[1].provider",
        "'provider' is now the name of a provider definition")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "zhipu", "model": "m", "mode": "edit" }""", "profiles[1].mode", "Unknown key 'mode'")]
    [InlineData("""[]""", "profiles[1]", "Expected Object value")]
    public void AnInvalidProfileElement_FailsNamingItsIndexedKey(string element, string key, string reason)
    {
        var ex = Assert.Throws<SettingsValidationException>(() =>
            LoadFile($$"""{ "profiles": [ { "name": "a", "type": "main", "provider": "zhipu", "model": "m" }, {{element}} ] }"""));

        Assert.Equal(key, ex.Key);
        Assert.Contains(reason, ex.Reason);
    }

    [Theory]
    [InlineData("""{ "effort": " " }""")]
    [InlineData("""{ "effort": "low|high" }""")]
    [InlineData("""{ "effort": ["low"] }""")]
    public void TopLevelEffort_RequiresASingleNonblankString(string json)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile(json));
        Assert.Equal("effort", ex.Key);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("|low")]
    [InlineData("high|")]
    [InlineData("high|  |low")]
    [InlineData("high | low | HIGH")]
    public void ProfileEfforts_RequireDistinctNonblankOptions(string value)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""
            { "profiles": [ { "name": "x", "type": "main", "provider": "zhipu", "model": "m", "effort": "{{value}}" } ] }
            """));
        Assert.Equal("profiles[0].effort", ex.Key);
    }

    [Fact]
    public void Effort_DefaultIsReservedForTheResetCommand()
    {
        var preference = Assert.Throws<SettingsValidationException>(() => LoadFile("""{ "effort": " DeFaUlT " }"""));
        Assert.Equal("effort", preference.Key);
        Assert.Contains("/config effort --unset", preference.Reason);

        var option = Assert.Throws<SettingsValidationException>(() => LoadFile("""
            { "profiles": [ { "name": "x", "type": "main", "provider": "zhipu", "model": "m", "effort": "high| DEFAULT |low" } ] }
            """));
        Assert.Equal("profiles[0].effort", option.Key);
        Assert.Contains("/effort default", option.Reason);
    }

    [Fact]
    public void EffortPreference_MergesIndependentlyOfTheProfile_AndUsesItsSpelling()
    {
        var lower = LoadFile("""
            { "effort": "low", "profiles": [
                { "name": "x", "type": "main", "provider": "zhipu", "model": "m", "effort": " high | Low | Custom " }
            ] }
            """);
        var inherited = SettingsLoader.MergeSettings(lower, new Settings(DefaultProfile: "x"));
        var overridden = SettingsLoader.MergeSettings(inherited, LoadFile("""{ "effort": " CUSTOM " }"""));

        var profile = Assert.Single(overridden.Profiles!);
        Assert.Equal(["high", "Low", "Custom"], profile.EffortOptions);
        Assert.Equal("high", profile.EffectiveEffort);
        Assert.Equal("Low", ProfileResolver.ResolveProfile(inherited, profile).EffectiveEffort);
        Assert.Equal("Custom", ProfileResolver.ResolveProfile(overridden, profile).EffectiveEffort);
    }

    /// <summary>The I/O matrix's old-object-form row: the message says profiles are an array of named objects and points to the README.</summary>
    [Fact]
    public void TheOldObjectForm_FailsAtProfiles_PointingToTheReadme()
    {
        var ex = Assert.Throws<SettingsValidationException>(() =>
            LoadFile("""{ "profiles": { "x": { "modelId": "m", "provider": { "endpoint": "https://e" } } } }"""));

        Assert.Equal("profiles", ex.Key);
        Assert.Equal("profiles are now an array of objects, each with a 'name' (see 'Model profiles' in README.md; " +
                     "'codeninja profiles defaults' prints the shipped ones)", ex.Reason);
    }

    [Fact]
    public void ValidProfileElements_Load_InFileOrder_WithEveryKey()
    {
        var settings = LoadFile("""
            { "providers": { "acme": { "endpoint": "https://acme.example/v1", "apiKey": "${ACME_KEY}", "protocol": "Responses" } },
              "profiles": [
              { "name": "fast", "type": "sub", "provider": "deepseek", "model": "deepseek-flash", "effort": "high", "cost": "economy",
                "description": "Quick edits." },
              { "name": "mine", "type": "main", "provider": "acme", "model": "acme-1", "sampling": { "temperature": 0.5 },
                "promptVariant": "glm", "editFormat": "searchReplace", "extras": { "top_k": 5 }, "contextWindow": 1000, "loopLimit": 2 },
              { "name": "cx", "type": "sub", "provider": "codex" },
              { "name": "oc", "type": "sub", "provider": "opencode", "model": "fireworks-ai/x", "effort": "high" },
              { "name": "sol", "type": "main", "provider": "chatgpt", "model": "gpt" }
            ] }
            """);

        Assert.Equal(["fast", "mine", "cx", "oc", "sol"], settings.Profiles!.Select(p => p.Name));
        Assert.Equal(new Profile("fast", "sub", "deepseek", "deepseek-flash", "high", "economy", "Quick edits."), settings.Profiles![0]);
        var mine = settings.Profiles![1];
        Assert.Equal(("acme", null, null, null, 1000, 2),
            (mine.Provider, mine.Endpoint, mine.ApiKey, mine.Protocol, mine.ContextWindow, mine.LoopLimit));
        Assert.Equal(new ProviderDefinition("https://acme.example/v1", "${ACME_KEY}", "Responses"), settings.Providers!["acme"]);
        Assert.True(settings.Profiles[2].IsHarness);
        Assert.True(settings.Profiles[2].IsSub);
    }

    /// <summary>
    /// A provider definition fails naming <c>providers.&lt;name&gt;</c>: a harness name (harnesses are built in), the old
    /// <c>providers.maxRepairs</c> number (with its new key), the ChatGPT sign-in's rules, and a definition with no endpoint
    /// whose client has no default one.
    /// </summary>
    [Theory]
    [InlineData("""{ "codex": { "endpoint": "https://e" } }""", "providers.codex", "'codex' is a harness provider, which is built in")]
    [InlineData("""{ "claude": { "protocol": "anthropic" } }""", "providers.claude", "harness provider")]
    [InlineData("""{ "maxRepairs": 3 }""", "providers.maxRepairs", "'providers.maxRepairs' is now 'tools.maxRepairs'")]
    [InlineData("""{ "acme": 3 }""", "providers.acme", "Expected Object value")]
    [InlineData("""{ "acme": { "url": "https://e" } }""", "providers.acme.url", "Unknown key 'url'")]
    [InlineData("""{ "acme": { "endpoint": "https://e", "protocol": "grpc" } }""", "providers.acme.protocol", "not supported")]
    [InlineData("""{ "acme": { "endpoint": "https://e", "auth": "google" } }""", "providers.acme.auth", "Expected 'chatgpt'")]
    [InlineData("""{ "acme": { "endpoint": "https://e", "auth": "chatgpt", "protocol": "anthropic" } }""", "providers.acme.protocol",
        "auth 'chatgpt' needs protocol 'responses'")]
    [InlineData("""{ "acme": { "auth": "chatgpt", "apiKey": "${K}" } }""", "providers.acme.apiKey", "codeninja login chatgpt")]
    [InlineData("""{ "acme": { "apiKey": "${K}" } }""", "providers.acme.endpoint",
        "only protocol 'anthropic' and auth 'chatgpt' have a default endpoint")]
    [InlineData("""{ "acme": { "endpoint": " ", "protocol": "responses" } }""", "providers.acme.endpoint", "Missing required key")]
    public void AnInvalidProviderDefinition_FailsNamingItsKey(string providers, string key, string reason)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""{ "providers": {{providers}} }"""));

        Assert.Equal(key, ex.Key);
        Assert.Contains(reason, ex.Reason);
    }

    /// <summary>
    /// A definition without an endpoint is valid for the clients with a default one: the <c>anthropic</c> protocol, and the
    /// ChatGPT sign-in, whose blank or missing protocol means <c>responses</c>. Names match exactly, so names that differ in
    /// case are two providers.
    /// </summary>
    [Fact]
    public void ValidProviderDefinitions_Load_ByExactName()
    {
        var providers = LoadFile("""
            { "providers": {
              "claude-gw": { "apiKey": "${GW}", "protocol": "ANTHROPIC" },
              "sub": { "auth": "chatgpt" },
              "sub-blank": { "endpoint": "https://e", "protocol": " ", "auth": "chatgpt" },
              "Acme": { "endpoint": "https://a" },
              "acme": { "endpoint": "https://b", "protocol": "chat-completions" }
            } }
            """).Providers!;

        Assert.Equal(["claude-gw", "sub", "sub-blank", "Acme", "acme"], providers.Keys);
        Assert.Equal(new ProviderDefinition(Auth: "chatgpt"), providers["sub"]);
        Assert.Equal("https://a", providers["Acme"].Endpoint);
        Assert.False(providers.ContainsKey("ACME"));
        var settings = new Settings(Providers: providers);
        Assert.Equal(Profile.ResponsesProtocol, ProfileResolver.ResolveProfile(settings, new Profile("p", Provider: "sub-blank")).Protocol);
        Assert.Equal(Profile.ResponsesProtocol, ProfileResolver.ResolveProfile(settings, new Profile("p", Provider: "sub")).Protocol);
        // The sign-in comes from the definition's auth, for a user-defined provider as for the shipped chatgpt one.
        Assert.True(CodeNinja.Providers.ProtocolClientSupport.UsesChatGptSignIn(ProfileResolver.ResolveProfile(settings, new Profile("p", Provider: "sub-blank"))));
        Assert.False(CodeNinja.Providers.ProtocolClientSupport.UsesChatGptSignIn(ProfileResolver.ResolveProfile(settings, new Profile("p", Provider: "Acme"))));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    public void ToolsMaxRepairs_NotANonNegativeInteger_IsRejected(string value)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""{ "tools": { "maxRepairs": {{value}} } }"""));

        Assert.Equal("tools.maxRepairs", ex.Key);
        Assert.Equal(0, LoadFile("""{ "tools": { "maxRepairs": 0 } }""").Tools!.MaxRepairs);
    }

    [Fact]
    public void ChatLimits_InRange_Load_AndZeroWakeRunsIsAllowed()
    {
        var chat = LoadFile("""{ "chat": { "maxMessageChars": 1, "maxMessages": 2, "maxDeliveryMessages": 3, "maxWakeRuns": 0 } }""").Chat!;

        Assert.Equal(new ChatSettings(1, 2, 3, 0), chat);
        Assert.Equal(1000, LoadFile("""{ "chat": { "maxWakeRuns": 1000 } }""").Chat!.EffectiveMaxWakeRuns);
        Assert.Equal(ChatSettings.DefaultMaxDeliveryMessages, LoadFile("""{ "chat": {} }""").Chat!.EffectiveMaxDeliveryMessages);
    }

    [Fact]
    public void QuestionLimits_InRange_Load_AndZeroPerWindowIsAllowed()
    {
        var questions = LoadFile("""{ "agents": { "questions": { "timeoutMinutes": 1, "maxPerWindow": 0 } } }""").Agents!.Questions!;

        Assert.Equal(new QuestionSettings(1, 0), questions);
        Assert.Equal(1000, LoadFile("""{ "agents": { "questions": { "maxPerWindow": 1000 } } }""").Agents!.Questions!.EffectiveMaxPerWindow);
        var unset = LoadFile("""{ "agents": { "questions": {} } }""").Agents!.Questions!;
        Assert.Equal((QuestionSettings.DefaultTimeoutMinutes, QuestionSettings.DefaultMaxPerWindow), (unset.EffectiveTimeoutMinutes, unset.EffectiveMaxPerWindow));
        Assert.Equal((7, 3), (QuestionSettings.DefaultTimeoutMinutes, QuestionSettings.DefaultMaxPerWindow));
    }

    // tmux.enabled and tmux.statusPane are booleans: a string, a number or null is the usual settings error.
    [Theory]
    [InlineData("enabled", "\"yes\"")]
    [InlineData("enabled", "\"true\"")]
    [InlineData("enabled", "1")]
    [InlineData("enabled", "null")]
    [InlineData("statusPane", "\"yes\"")]
    [InlineData("statusPane", "\"true\"")]
    [InlineData("statusPane", "1")]
    [InlineData("statusPane", "null")]
    public void TmuxSwitch_NotABoolean_IsRejected(string key, string value)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""{ "tmux": { "{{key}}": {{value}} } }"""));

        Assert.Equal($"Expected boolean value for key 'tmux.{key}'", ex.Reason);
        Assert.Equal("tmux." + key, ex.Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TmuxSwitches_ABoolean_Loads(bool value)
    {
        string json = value ? "true" : "false";
        Assert.Equal(value, LoadFile($$"""{ "tmux": { "enabled": {{json}} } }""").Tmux!.Enabled);
        var statusOnly = LoadFile($$"""{ "tmux": { "statusPane": {{json}} } }""").Tmux!;
        Assert.Equal(value, statusOnly.StatusPane);
        Assert.Null(statusOnly.Enabled);
        Assert.Null(LoadFile("""{ "tmux": {} }""").Tmux!.Enabled);
        Assert.Null(LoadFile("""{ "tmux": {} }""").Tmux!.StatusPane);
    }

    // herdr.enabled is a boolean, unset (on) when the section leaves it out.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HerdrSwitch_ABoolean_Loads(bool value)
    {
        string json = value ? "true" : "false";
        Assert.Equal(value, LoadFile($$"""{ "herdr": { "enabled": {{json}} } }""").Herdr!.Enabled);
        Assert.Equal(new HerdrSettings(Core: value, Panel: value), LoadFile($$"""{ "herdr": { "core": {{json}}, "panel": {{json}} } }""").Herdr);
        Assert.Equal(new HerdrSettings(), LoadFile("""{ "herdr": {} }""").Herdr);
    }

    // editor.variable takes the two variable names exactly as they are spelled.
    [Theory]
    [InlineData("\"visual\"")]
    [InlineData("\"Editor\"")]
    [InlineData("\"NANO\"")]
    [InlineData("\"\"")]
    [InlineData("1")]
    public void EditorVariable_OtherThanEditorOrVisual_IsRejectedNamingTheTwoValues(string value)
    {
        var ex = Assert.Throws<SettingsValidationException>(() => LoadFile($$"""{ "editor": { "variable": {{value}} } }"""));

        Assert.Equal("Expected 'EDITOR' or 'VISUAL' for key 'editor.variable'", ex.Reason);
        Assert.Equal("editor.variable", ex.Key);
    }

    [Theory]
    [InlineData("EDITOR")]
    [InlineData("VISUAL")]
    public void EditorVariable_EditorOrVisual_Loads(string value)
    {
        Assert.Equal(value, LoadFile($$"""{ "editor": { "variable": "{{value}}" } }""").Editor!.Variable);
    }

    [Fact]
    public void Validate_ValidHooksAndMcpServer_RoundTrip()
    {
        var settings = LoadFile("""
        {
            "hooks": {
                "preToolUse": [
                    { "matcher": "bash", "hooks": [ { "type": "command", "command": "./check.sh", "timeout": 10 } ] }
                ]
            },
            "mcp": {
                "servers": {
                    "fs": {
                        "command": "npx",
                        "args": ["-y", "server-fs"],
                        "url": "http://localhost:1234",
                        "env": { "TOKEN": "abc" },
                        "access": "read",
                        "readOnlyHint": true,
                        "tools": { "allow": ["read_file"], "deny": ["write_file"] }
                    }
                }
            }
        }
        """);

        var entry = Assert.Single(settings.Hooks!.PreToolUse!);
        Assert.Equal("bash", entry.Matcher);
        var command = Assert.Single(entry.Hooks!);
        Assert.Equal("command", command.Type);
        Assert.Equal("./check.sh", command.Command);
        Assert.Equal(10, command.Timeout);

        var server = settings.Mcp!.Servers!["fs"];
        Assert.Equal("npx", server.Command);
        Assert.Equal(new[] { "-y", "server-fs" }, server.Args);
        Assert.Equal("http://localhost:1234", server.Url);
        Assert.Equal("abc", server.Env!["TOKEN"]);
        Assert.Equal("read", server.Access);
        Assert.True(server.ReadOnlyHint);
        Assert.Equal(new[] { "read_file" }, server.Tools!.Allow);
        Assert.Equal(new[] { "write_file" }, server.Tools!.Deny);
    }
}
