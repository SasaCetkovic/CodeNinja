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

    [Fact]
    public void ResolveProfile_ExpandsEnvVarInExtrasLoadedFromSettingsJson()
    {
        string varName = "TEST_EXTRA_HEADER_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(varName, "expanded-header-value");
        try
        {
            var settings = SettingsLoader.ParseSettingsText("settings.json", $$"""
                {
                  "providers": { "test": { "endpoint": "https://api.test.com/v1", "protocol": "chat-completions" } },
                  "profiles": [
                    {
                      "name": "p",
                      "type": "main",
                      "provider": "test",
                      "model": "m",
                      "extras": { "header:X-Custom": "${{{varName}}}", "top_k": 20 }
                    }
                  ]
                }
                """);

            var resolved = ProfileResolver.ResolveProfile(settings, "p");

            Assert.Equal("expanded-header-value", resolved.Extras!["header:X-Custom"].GetString());
            Assert.Equal(20, resolved.Extras!["top_k"].GetInt32());
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }

    [Fact]
    public async Task ResolveProfile_ExpandsEnvVarsInNestedExtrasHeaders_AndReachesProviderExpanded()
    {
        string tokenVar = "TEST_NESTED_HDR_TOKEN_" + Guid.NewGuid().ToString("N");
        string tenantVar = "TEST_NESTED_HDR_TENANT_" + Guid.NewGuid().ToString("N");
        string unsetVar = "TEST_NESTED_HDR_UNSET_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(tokenVar, "placeholder-token-value");
        Environment.SetEnvironmentVariable(tenantVar, "tenant-42");
        Environment.SetEnvironmentVariable(unsetVar, null);

        try
        {
            var settings = SettingsLoader.ParseSettingsText("settings.json", $$"""
                {
                  "providers": { "test": { "endpoint": "https://api.test.com/v1", "protocol": "chat-completions" } },
                  "profiles": [
                    {
                      "name": "nested-hdrs",
                      "type": "main",
                      "provider": "test",
                      "model": "m",
                      "extras": {
                        "Headers": {
                          "X-Tenant": "${{{tenantVar}}}",
                          "X-Bearer": "Bearer ${{{tokenVar}}}",
                          "X-Version": 2,
                          "X-Skipped": null
                        },
                        "nestedBody": { "literal": "${UNTOUCHED_BODY_TOKEN}" }
                      }
                    },
                    {
                      "name": "nested-hdrs-unset",
                      "type": "main",
                      "provider": "test",
                      "model": "m",
                      "extras": {
                        "headers": { "X-Missing": "${{{unsetVar}}}" }
                      }
                    }
                  ]
                }
                """);

            var resolved = ProfileResolver.ResolveProfile(settings, "nested-hdrs");
            var headers = resolved.Extras!["Headers"];
            Assert.Equal("tenant-42", headers.GetProperty("X-Tenant").GetString());
            Assert.Equal("Bearer placeholder-token-value", headers.GetProperty("X-Bearer").GetString());
            Assert.Equal(2, headers.GetProperty("X-Version").GetInt32());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, headers.GetProperty("X-Skipped").ValueKind);
            // Non-headers nested objects keep their literal text untouched.
            Assert.Equal("${UNTOUCHED_BODY_TOKEN}", resolved.Extras!["nestedBody"].GetProperty("literal").GetString());

            // Expanded nested headers reach the provider client as HTTP headers and stay out of the JSON body.
            var handler = CodeNinja.Tests.Providers.ResponsesHandler.Streams(
                """data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""" + "\n\ndata: [DONE]\n\n");
            using var client = new CodeNinja.Providers.ChatCompletionsClient(new HttpClient(handler), resolved);
            await client.GetResponseAsync([new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")]);

            var sent = Assert.Single(handler.Requests);
            Assert.Equal("tenant-42", sent.Headers["X-Tenant"]);
            Assert.Equal("Bearer placeholder-token-value", sent.Headers["X-Bearer"]);
            Assert.Equal("2", sent.Headers["X-Version"]);
            Assert.False(sent.Headers.ContainsKey("X-Skipped"));
            Assert.False(sent.Json().TryGetProperty("Headers", out _));

            // An unset variable inside extras.headers fails naming both the variable and the profile.
            var ex = Assert.Throws<UnsetEnvironmentVariableException>(() => ProfileResolver.ResolveProfile(settings, "nested-hdrs-unset"));
            Assert.Equal(unsetVar, ex.VariableName);
            Assert.Contains("nested-hdrs-unset", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(tokenVar, null);
            Environment.SetEnvironmentVariable(tenantVar, null);
        }
    }
}
