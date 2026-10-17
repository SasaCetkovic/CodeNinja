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
            var profile = new Profile(
                ModelId: "test-model",
                Provider: new ProviderSettings(Endpoint: "https://api.test.com/v1", ApiKey: $"${{{varName}}}"),
                Protocol: "chat-completions"
            );

            var resolved = ProfileResolver.ResolveProfile(profile, "test-profile");

            Assert.Equal(expectedSecret, resolved.ApiKey);
            Assert.Equal(expectedSecret, resolved.Provider?.ApiKey);

            // An unset variable is an error naming the variable and the profile.
            var unset = profile with { Provider = profile.Provider! with { ApiKey = $"${{{unsetVarName}}}" } };
            var ex = Assert.Throws<UnsetEnvironmentVariableException>(() => ProfileResolver.ResolveProfile(unset, "test-profile"));
            Assert.Equal(unsetVarName, ex.VariableName);
            Assert.Contains("test-profile", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }
}
