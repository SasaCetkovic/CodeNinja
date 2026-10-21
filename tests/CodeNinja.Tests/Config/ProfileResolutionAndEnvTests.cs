using CodeNinja.Config;
using CodeNinja.Exceptions;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary><see cref="ProfileResolver.ResolveProfile(Profile, string?)"/> expands <c>${VAR}</c> references in a profile.</summary>
public class ProfileResolutionAndEnvTests
{
    [Fact]
    public void ResolveProfile_WithSetEnvironmentVariable_SubstitutesValue()
    {
        string varName = "TEST_API_KEY_" + Guid.NewGuid().ToString("N");
        string unsetVarName = "UNSET_KEY_" + Guid.NewGuid().ToString("N");
        string expectedSecret = "secret-token-12345";
        Environment.SetEnvironmentVariable(varName, expectedSecret);

        try
        {
            var settings = new Settings(Providers: new() { ["test"] = new("https://api.test.com/v1", $"${{{varName}}}", "chat-completions") });
            var profile = new Profile("test-profile", Provider: "test", Model: "test-model");

            var resolved = ProfileResolver.ResolveProfile(settings, profile);

            Assert.Equal(expectedSecret, resolved.ApiKey);

            // An unset variable is an error naming the variable and the profile.
            var unset = settings with { Providers = new() { ["test"] = new("https://api.test.com/v1", $"${{{unsetVarName}}}") } };
            var ex = Assert.Throws<UnsetEnvironmentVariableException>(() => ProfileResolver.ResolveProfile(unset, profile));
            Assert.Equal(unsetVarName, ex.VariableName);
            Assert.Contains("test-profile", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }
}
