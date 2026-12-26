using CodeNinja.Config;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Config;

public sealed class ApiPricingTests
{
    private static Profile Parse(string pricing)
    {
        var settings = SettingsLoader.ParseSettingsText("fixture", $$"""
        {"profiles":[{"name":"p","type":"main","provider":"api","model":"m","cost":"premium","pricing":{{pricing}}}]}
        """);
        return Assert.Single(settings.Profiles!);
    }

    [Fact]
    public void MonetaryRatesAreIndependentOfTheRoutingClass()
    {
        var profile = Parse("""{"version":2,"input":2,"cachedInput":0.5,"cacheWrite":3,"output":10}""");
        Assert.Equal(new ApiPricing(2, 2, 10, 0.5m, 3), profile.Pricing);
        Assert.Equal("premium", profile.Cost);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"version":0,"input":2,"output":10}""")]
    [InlineData("""{"version":1,"input":2,"cacheWrite":-1,"output":10}""")]
    [InlineData("""{"version":1,"input":2,"cachedInput":"0.5","output":10}""")]
    [InlineData("""{"version":1,"input":2,"output":1e100}""")]
    [InlineData("""{"version":1,"input":2,"output":10,"other":1}""")]
    public void BadRatesFailSettingsValidation(string pricing) => Assert.Throws<SettingsValidationException>(() => Parse(pricing));
}
