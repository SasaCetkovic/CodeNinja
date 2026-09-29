using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class ProfileResolutionAndEnvTests
{
    [Fact]
    public void ResolveProfile_WithSetEnvironmentVariable_SubstitutesValue()
    {
        string varName = "TEST_API_KEY_" + Guid.NewGuid().ToString("N");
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
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }

    [Fact]
    public void ResolveProfile_WithUnsetEnvironmentVariable_ThrowsUnsetEnvironmentVariableException()
    {
        string unsetVarName = "UNSET_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVarName, null); // Ensure unset

        var profile = new Profile(
            ModelId: "test-model",
            Provider: new ProviderSettings(Endpoint: "https://api.test.com/v1", ApiKey: $"${{{unsetVarName}}}"),
            Protocol: "chat-completions"
        );

        var ex = Assert.Throws<UnsetEnvironmentVariableException>(() =>
        {
            ProfileResolver.ResolveProfile(profile, "test-profile");
        });

        Assert.Equal(unsetVarName, ex.VariableName);
        Assert.Contains(unsetVarName, ex.Message);
        Assert.Contains("test-profile", ex.Message);
    }

    [Fact]
    public void ResolveProfile_ResolvesEnvVariablesInExtras()
    {
        string varName = "AFFINITY_ID_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(varName, "cluster-node-9");

        try
        {
            var profile = new Profile(
                ModelId: "test-model",
                Extras: new Dictionary<string, object?>
                {
                    ["sessionAffinity"] = $"${{{varName}}}"
                }
            );

            var resolved = ProfileResolver.ResolveProfile(profile, "test-profile");
            Assert.Equal("cluster-node-9", resolved.Extras?["sessionAffinity"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }
}
