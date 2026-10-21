using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Agents;

/// <summary>Sub-agent profile and effort precedence: call, then agent type, then route, then the parent.</summary>
public sealed class ChildProfileResolverTests
{
    // Source indexes: 0 call, 1 type, 2 route, 3 parent. [1, 2] is a route effort for a profile that does not run; [2, 3] is
    // a routed profile without a routed effort (an unsure effort score), which gets the profile's own reasoningEffort.
    public static IEnumerable<object[]> PrecedenceCases() =>
        [[0, 0], [1, 1], [2, 2], [3, 3], [1, 2], [2, 3]];

    [Theory]
    [MemberData(nameof(PrecedenceCases))]
    public void ProfileAndEffortResolveByPrecedenceAndDoNotMutateProfiles(int profileSource, int effortSource)
    {
        string[] sources = ["call", "type", "route", "parent"];
        var configured = new Profile(ModelId: "selected", ReasoningEffort: "selected-default");
        var parent = new Profile(ModelId: "parent", ReasoningEffort: "runtime-default");
        var settings = new Settings(Profiles: new() { ["Selected"] = configured });
        var type = new AgentTypeDefinition("test", "test", "test", Model: profileSource == 1 ? "SELECTED" : null,
            Effort: effortSource <= 1 ? "type-effort" : null);
        var route = new ChildRouteOpinion(profileSource <= 2 ? "sElEcTeD" : null,
            effortSource <= 2 ? "route-effort" : null);
        var resolved = ChildProfileResolver.Resolve(settings, "current", parent,
            profileSource == 0 ? "selected" : null, effortSource == 0 ? "provider-specific-effort" : null, type, route);
        Assert.Equal(profileSource == 3 ? "current" : "Selected", resolved.ProfileName);
        Assert.Equal(sources[profileSource], resolved.ProfileSource);
        // Route effort applies only when the routed profile runs; otherwise the resolved profile's default is used.
        bool profileDefault = effortSource == 3 || (effortSource == 2 && profileSource != 2);
        Assert.Equal(profileDefault ? "profile" : sources[effortSource], resolved.EffortSource);
        Assert.Equal(profileDefault ? (profileSource == 3 ? "runtime-default" : "selected-default")
            : effortSource switch { 0 => "provider-specific-effort", 1 => "type-effort", _ => "route-effort" },
            resolved.Profile.ReasoningEffort);
        Assert.Equal("selected-default", configured.ReasoningEffort);
        Assert.Equal("runtime-default", parent.ReasoningEffort);
        Assert.NotSame(profileSource == 3 ? parent : configured, resolved.Profile);
    }

    [Theory]
    [InlineData("plain", "plain", "plain-model", null)]
    [InlineData("REASONER", "reasoner", "reasoner-model", "medium")]
    public void CallFixedModel_IgnoresRouteEffortComputedForAnotherProfile(string callModel, string profileName,
        string modelId, string? effort)
    {
        var settings = new Settings(Profiles: new()
        {
            ["plain"] = new(ModelId: "plain-model"),
            ["reasoner"] = new(ModelId: "reasoner-model", ReasoningEffort: "medium")
        });
        var parent = new Profile(ModelId: "parent", ReasoningEffort: "runtime-default");
        var resolved = ChildProfileResolver.Resolve(settings, "parent", parent, callModel, null, null,
            new ChildRouteOpinion("reasoner", "high"));
        Assert.Equal(profileName, resolved.ProfileName);
        Assert.Equal(modelId, resolved.Profile.ModelId);
        Assert.Equal(effort, resolved.Profile.ReasoningEffort);
        Assert.Equal("call", resolved.ProfileSource);
        Assert.Equal("profile", resolved.EffortSource);
    }
}
