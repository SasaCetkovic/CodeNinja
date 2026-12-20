using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// Sub-agent profile and effort precedence: the profile is the call's, then the agent type's, then the route's, then the
/// parent's; the effort is the call's, then the type's, then the chosen profile's. A denied provider is refused on every
/// path.
/// </summary>
public sealed class ChildProfileResolverTests
{
    // Profile source indexes: 0 call, 1 type, 2 route, 3 parent. Effort source indexes: 0 call, 1 type, 2 the profile.
    public static IEnumerable<object[]> PrecedenceCases() =>
        [[0, 0], [1, 1], [2, 2], [3, 2], [2, 0], [3, 1], [0, 2]];

    [Theory]
    [MemberData(nameof(PrecedenceCases))]
    public void ProfileAndEffortResolveByPrecedenceAndDoNotMutateProfiles(int profileSource, int effortSource)
    {
        string[] sources = ["call", "type", "route", "parent"];
        var configured = new Profile("Selected", Provider: "zhipu", Model: "selected", Effort: "selected-default", ApiKey: "k");
        var parent = new Profile("current", Provider: "zhipu", Model: "parent", Effort: "runtime-default");
        var settings = new Settings(Profiles: [configured]);
        var type = new AgentTypeDefinition("test", "test", "test", Model: profileSource == 1 ? "SELECTED" : null,
            Effort: effortSource == 1 ? "type-effort" : null);
        var route = new ChildRouteOpinion(profileSource <= 2 ? "sElEcTeD" : null);

        var resolved = ChildProfileResolver.Resolve(settings, "current", parent,
            profileSource == 0 ? "selected" : null, effortSource == 0 ? "provider-specific-effort" : null, type, route);

        Assert.Equal(profileSource == 3 ? "current" : "Selected", resolved.ProfileName);
        Assert.Equal(sources[profileSource], resolved.ProfileSource);
        Assert.Equal(effortSource switch { 0 => "call", 1 => "type", _ => "profile" }, resolved.EffortSource);
        Assert.Equal(effortSource switch
        {
            0 => "provider-specific-effort",
            1 => "type-effort",
            _ => profileSource == 3 ? "runtime-default" : "selected-default"
        }, resolved.Profile.Effort);
        Assert.Equal("selected-default", configured.Effort);
        Assert.Equal("runtime-default", parent.Effort);
        Assert.NotSame(profileSource == 3 ? parent : configured, resolved.Profile);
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
