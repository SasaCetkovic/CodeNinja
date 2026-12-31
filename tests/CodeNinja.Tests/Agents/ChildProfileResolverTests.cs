using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// Sub-agent profile and effort precedence: the profile is the call's, then the agent type's, then the route's, then the
/// parent's; the effort is the call's, then the type's, then a supported session preference, then the chosen profile's
/// default. A denied provider is refused on every path.
/// </summary>
public sealed class ChildProfileResolverTests
{
    [Theory]
    [InlineData("call", "call", "Custom")]
    [InlineData("type", "type", "low")]
    [InlineData("route", "profile", "selected-default")]
    [InlineData("parent", "profile", "runtime-default")]
    [InlineData("route", "call", "Custom")]
    [InlineData("parent", "type", "low")]
    [InlineData("call", "profile", "selected-default")]
    [InlineData("route", "session", "Max")]
    [InlineData("parent", "session", "max")]
    public void ProfileAndEffortResolveByPrecedenceAndDoNotMutateProfiles(string profileSource, string effortSource, string expected)
    {
        var configured = new Profile("Selected", Provider: "zhipu", Model: "selected", Effort: "selected-default|Custom|low|Max", ApiKey: "k");
        var parent = new Profile("current", Provider: "zhipu", Model: "parent", Effort: "runtime-default|low|max");
        var settings = new Settings(Profiles: [configured], Effort: effortSource == "profile" ? null : "MAX");
        var type = new AgentTypeDefinition("test", "test", "test", Model: profileSource == "type" ? "SELECTED" : null,
            Effort: effortSource is "call" or "type" ? "LOW" : null);
        var route = new ChildRouteOpinion(profileSource == "parent" ? null : "sElEcTeD");

        var resolved = ChildProfileResolver.Resolve(settings, "current", parent,
            profileSource == "call" ? "selected" : null, effortSource == "call" ? "custom" : null, type, route);

        var original = profileSource == "parent" ? parent : configured;
        Assert.Equal(original.Name, resolved.ProfileName);
        Assert.Equal(profileSource, resolved.ProfileSource);
        Assert.Equal(effortSource, resolved.EffortSource);
        Assert.Equal(expected, resolved.Profile.EffectiveEffort);
        Assert.Equal(original.Effort, resolved.Profile.Effort);
        Assert.Equal("selected-default", configured.EffectiveEffort);
        Assert.Equal("runtime-default", parent.EffectiveEffort);
        Assert.NotSame(original, resolved.Profile);
    }

    [Theory]
    [InlineData("call")]
    [InlineData("type")]
    public void UnsupportedExplicitEffort_IsRefusedAgainstTheChildProfile_NotReplacedByTheSessionLevel(string source)
    {
        var settings = new Settings(Profiles: [new("child", Type: "sub", Provider: "zhipu", Model: "m", Effort: "low|high")], Effort: "high");
        var type = new AgentTypeDefinition("t", "t", "t", Model: "child", Effort: source == "type" ? "max" : "low");

        var ex = Assert.Throws<ProfileNotPermittedException>(() => ChildProfileResolver.Resolve(settings, "parent",
            new Profile("parent", Effort: "high|max"), null, source == "call" ? "max" : null, type, new ChildRouteOpinion()));

        Assert.Contains("Unsupported effort 'max' for profile 'child'", ex.Message);
        Assert.Contains("low, high", ex.Message);
    }

    [Fact]
    public void ModelLessOpencode_IgnoresSessionEffort_AndRejectsAnExplicitVariant()
    {
        var settings = new Settings(Profiles: [new("oc", Type: "sub", Provider: "opencode")], Effort: "high");
        var parent = new Profile("parent");

        var child = ChildProfileResolver.Resolve(settings, "parent", parent, "oc", null, null, new ChildRouteOpinion());

        Assert.Empty(child.Profile.EffortOptions);
        Assert.Null(child.Profile.EffectiveEffort);
        Assert.Equal("profile", child.EffortSource);
        var ex = Assert.Throws<ProfileNotPermittedException>(() =>
            ChildProfileResolver.Resolve(settings, "parent", parent, "oc", "high", null, new ChildRouteOpinion()));
        Assert.Contains("model is required", ex.Message);
    }

    [Fact]
    public void AChosenProfile_IsResolved_WithItsProviderDefinition()
    {
        var settings = new Settings(
            Profiles: [new("fast", Type: "sub", Provider: "deepseek", Model: "deepseek-flash")],
            Providers: new() { ["deepseek"] = new("https://api.deepseek.com/v1", "k", "chat-completions") });

        var resolved = ChildProfileResolver.Resolve(settings, "parent", new Profile("parent"), "FAST", null, null, new ChildRouteOpinion());

        Assert.Equal("fast", resolved.ProfileName);
        Assert.Equal("https://api.deepseek.com/v1", resolved.Profile.Endpoint);
        Assert.Equal("chat-completions", resolved.Profile.Protocol);
    }

    [Fact]
    public void AnUnknownModel_IsNotFound()
    {
        var settings = new Settings(Profiles: [new("fast", Provider: "deepseek", Model: "m", ApiKey: "k")]);

        var ex = Assert.Throws<KeyNotFoundException>(() =>
            ChildProfileResolver.Resolve(settings, "parent", new Profile("parent"), "missing", null, null, new ChildRouteOpinion()));
        Assert.Equal("Profile 'missing' not found in settings.", ex.Message);
    }

    /// <summary>The I/O matrix's explicit-denied row: the call's or the type's model names a profile on a denied provider.</summary>
    [Theory]
    [InlineData("call")]
    [InlineData("type")]
    [InlineData("route")]
    public void AnExplicitOrRoutedProfileOnADeniedProvider_IsRefused_NeverReplaced(string source)
    {
        // The denied profile's key is unset too: the refusal names the provider, not the variable.
        var settings = new Settings(
            Profiles: [new("fw", Provider: "fireworks", Model: "m", ApiKey: "${CN_UNSET_" + Guid.NewGuid().ToString("N") + "}")],
            Agents: new AgentsSettings(Routing: new RoutingSettings(DeniedProviders: ["fireworks"])));
        var type = source == "type" ? new AgentTypeDefinition("t", "t", "t", Model: "fw") : null;

        var ex = Assert.Throws<ProfileNotPermittedException>(() => ChildProfileResolver.Resolve(settings, "parent",
            new Profile("parent", Provider: "zhipu"), source == "call" ? "fw" : null, null, type,
            new ChildRouteOpinion(source == "route" ? "fw" : null)));

        Assert.Equal("profile 'fw' uses provider 'fireworks', which agents.routing.deniedProviders denies", ex.Message);
    }

    /// <summary>
    /// The I/O matrix's route-fallback row: the parent fallback on a denied provider stops with its reason, naming the
    /// configured profiles the call may name instead (none when every provider is denied).
    /// </summary>
    [Theory]
    [InlineData(false, "; name a permitted profile with model: a, cx")]
    [InlineData(true, "; name a permitted profile with model")]
    public void TheParentFallback_OnADeniedProvider_IsRefused_NamingThePermittedProfiles(bool allDenied, string ending)
    {
        var settings = new Settings(
            Profiles: [
                new("P", Provider: "fireworks", Model: "m"),
                new("a", Provider: "zhipu", Model: "m"),
                new("fw2", Type: "sub", Provider: "fireworks", Model: "m"),
                new("cx", Type: "sub", Provider: "codex")
            ],
            Agents: new AgentsSettings(Routing: new RoutingSettings(DeniedProviders: allDenied ? ["fireworks", "zhipu", "codex"] : ["fireworks"])));

        var ex = Assert.Throws<ProfileNotPermittedException>(() => ChildProfileResolver.Resolve(settings, "P",
            settings.ProfileNamed("P"), null, null, null, new ChildRouteOpinion()));

        Assert.Equal("no permitted profile for the sub-agent: the parent's profile 'P' uses provider 'fireworks', which " +
                     "agents.routing.deniedProviders denies" + ending, ex.Message);
    }

    [Theory]
    [InlineData("responses", "high", null, null)]
    [InlineData("responses", "high", "low", "medium")]
    [InlineData("responses", null, "low", null)]
    [InlineData("responses", null, "low", "medium")]
    [InlineData("anthropic", "high", null, null)]
    [InlineData("anthropic", "high", "low", "medium")]
    [InlineData("anthropic", null, "low", null)]
    [InlineData("anthropic", null, "low", "medium")]
    public async Task ChildSelection_SendsResolvedEffortAlongsideSiblingExtras(string protocol, string? requested, string? conflicting, string? profileDefault)
    {
        bool responses = protocol == Profile.ResponsesProtocol;
        string field = responses ? "reasoning" : "output_config";
        string sibling = responses ? "summary" : "format";
        var nested = new Dictionary<string, JsonElement>
        {
            [sibling] = responses ? JsonValues.FromString("detailed") : JsonElement.Parse("""{"type":"json_schema"}""")
        };
        if (conflicting is not null) nested["effort"] = JsonValues.FromString(conflicting);
        string? expected = requested ?? profileDefault;
        var configured = new Profile("child", Provider: "custom", Model: "m", Effort: profileDefault is null ? null : $"{profileDefault}|high",
            Extras: new() { [field] = JsonValues.FromObject(nested) });
        var settings = new Settings(Profiles: [configured], Providers: new() { ["custom"] = new("https://example.test/v1", "key", protocol) });

        var child = ChildProfileResolver.Resolve(settings, "parent", new Profile("parent"), "child", requested, null, new ChildRouteOpinion());
        var handler = ResponsesHandler.Streams(responses
            ? ResponsesFixtures.Events(ResponsesFixtures.Created, ResponsesFixtures.Completed())
            : AnthropicFixtures.TextStream("done"));
        using var http = new HttpClient(handler);
        using ProtocolChatClient client = responses ? new ResponsesClient(http, child.Profile) : new AnthropicMessagesClient(http, child.Profile);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")]);

        var sent = Assert.Single(handler.Requests).Json().GetProperty(field);
        Assert.Equal(expected, child.Profile.EffectiveEffort);
        Assert.Equal(requested is null ? "profile" : "call", child.EffortSource);
        Assert.Equal(expected, sent.TryGetProperty("effort", out var effort) ? effort.GetString() : null);
        Assert.Equal(expected is not null, sent.TryGetProperty("effort", out _));
        Assert.True(JsonElement.DeepEquals(nested[sibling], sent.GetProperty(sibling)));
        Assert.True(JsonElement.DeepEquals(JsonValues.FromObject(nested), configured.Extras![field]));
    }

    [Fact]
    public void ChildSelection_StripsTheModelAndEffortExtras()
    {
        var settings = new Settings(Profiles: [new("x", Provider: "zhipu", Model: "m", ApiKey: "k",
            Extras: new Dictionary<string, JsonElement>
            {
                ["model"] = JsonValues.FromString("other"),
                ["reasoning_effort"] = JsonValues.FromString("low"),
                ["top_k"] = JsonValues.FromNumber(20)
            })]);

        var resolved = ChildProfileResolver.Resolve(settings, "parent", new Profile("parent"), "x", null, null, new ChildRouteOpinion());

        Assert.Equal(["top_k"], resolved.Profile.Extras!.Keys);
    }
}
