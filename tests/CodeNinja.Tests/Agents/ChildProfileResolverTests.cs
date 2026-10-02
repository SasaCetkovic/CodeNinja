using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Agents;

public sealed class ChildProfileResolverTests
{
    public static IEnumerable<object[]> PrecedenceCases()
    {
        for (int profile = 0; profile < 4; profile++)
            for (int effort = 0; effort < 4; effort++)
                yield return [profile, effort];
    }

    [Theory]
    [MemberData(nameof(PrecedenceCases))]
    public void ProfileAndEffortResolveIndependentlyAndDoNotMutateProfiles(int profileSource, int effortSource)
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
        Assert.Equal(effortSource == 3 ? "profile" : sources[effortSource], resolved.EffortSource);
        Assert.Equal(effortSource switch
        {
            0 => "provider-specific-effort", 1 => "type-effort", 2 => "route-effort",
            _ => profileSource == 3 ? "runtime-default" : "selected-default"
        }, resolved.Profile.ReasoningEffort);
        Assert.Equal("selected-default", configured.ReasoningEffort);
        Assert.Equal("runtime-default", parent.ReasoningEffort);
        Assert.NotSame(profileSource == 3 ? parent : configured, resolved.Profile);
    }

    [Fact]
    public async Task ProductionRouterHasNoOpinionAndNullEffortIsPreserved()
    {
        var route = await NoOpChildRouter.Instance.RouteAsync(new("task", null, "parent"), default);
        Assert.Null(route.Model); Assert.Null(route.Effort);
        var resolved = ChildProfileResolver.Resolve(new(), "parent", new(), null, null, null, route);
        Assert.Null(resolved.Profile.ReasoningEffort);
        Assert.Equal("parent", resolved.ProfileSource); Assert.Equal("profile", resolved.EffortSource);
    }
}
