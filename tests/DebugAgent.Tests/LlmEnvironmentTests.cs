using DebugAgents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DebugAgent.Tests;

// The README Quick Start registers the agent with the parameterless
// services.AddDebugAgent() and configures the LLM through environment variables.
// Those variables used to be ignored by that overload (the chat always called the
// default endpoint with an empty key), and the documented DEBUG_AGENT__LLM__API_KEY
// spelling was never read at all. These tests pin the documented flow.
// They mutate process-wide environment variables, so they live in one collection.
[Collection("Environment")]
public class LlmEnvironmentTests
{
    [Theory]
    [InlineData("LLM_API_KEY", "LLM_BASE_URL", "LLM_MODEL")]
    [InlineData("DEBUG_AGENT__LLM__API_KEY", "DEBUG_AGENT__LLM__BASE_URL", "DEBUG_AGENT__LLM__MODEL")]
    [InlineData("DEBUG_AGENT__LLM_API_KEY", "DEBUG_AGENT__LLM_BASE_URL", "DEBUG_AGENT__LLM_MODEL")]
    public void ParameterlessRegistration_ReadsLlmSettingsFromEnvironment(string keyName, string baseUrlName, string modelName)
    {
        ClearLlmEnvironment();
        using var __1 = new EnvironmentScope(keyName, "qs-key");
        using var __2 = new EnvironmentScope(baseUrlName, "http://127.0.0.1:18080/v1");
        using var __3 = new EnvironmentScope(modelName, "mock-llm");

        var services = new ServiceCollection().AddDebugAgent();
        var cfg = services.BuildServiceProvider().GetRequiredService<AgentConfig>();

        Assert.Equal("http://127.0.0.1:18080/v1", cfg.LLM.BaseUrl);
        Assert.Equal("qs-key", cfg.LLM.ApiKey);
        Assert.Equal("mock-llm", cfg.LLM.Model);
    }

    [Fact]
    public void ParameterlessRegistration_KeepsDefaults_WithoutLlmEnvironment()
    {
        ClearLlmEnvironment();

        var cfg = AgentConfig.FromEnvironment();

        Assert.Equal("https://open.bigmodel.cn/api/coding/paas/v4", cfg.LLM.BaseUrl);
        Assert.Equal("", cfg.LLM.ApiKey);
        Assert.Equal("glm-5.2", cfg.LLM.Model);
    }

    [Fact]
    public void ExplicitConfig_IsNotOverriddenByEnvironment()
    {
        ClearLlmEnvironment();
        using var __ = new EnvironmentScope("LLM_BASE_URL", "http://127.0.0.1:18080/v1");

        var explicitConfig = new AgentConfig { LLM = new LLMConfig { BaseUrl = "https://explicit.example/v1" } };
        var cfg = new ServiceCollection().AddDebugAgent(explicitConfig).BuildServiceProvider().GetRequiredService<AgentConfig>();

        Assert.Equal("https://explicit.example/v1", cfg.LLM.BaseUrl);
    }

    [Fact]
    public void ConfigurationOverload_ReadsReadmeEnvNames_OverAppSettings()
    {
        ClearLlmEnvironment();
        using var __1 = new EnvironmentScope("DEBUG_AGENT__LLM__API_KEY", "qs-key");
        using var __2 = new EnvironmentScope("DEBUG_AGENT__LLM__BASE_URL", "http://127.0.0.1:18080/v1");
        using var __3 = new EnvironmentScope("DEBUG_AGENT__LLM__MODEL", "mock-llm");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DebugAgent:Llm:BaseUrl"] = "https://appsettings.example/v1",
                ["DebugAgent:Llm:Model"] = "appsettings-model",
            })
            .AddEnvironmentVariables()
            .Build();

        var cfg = new ServiceCollection().AddDebugAgent(configuration).BuildServiceProvider().GetRequiredService<AgentConfig>();

        Assert.Equal("http://127.0.0.1:18080/v1", cfg.LLM.BaseUrl);
        Assert.Equal("qs-key", cfg.LLM.ApiKey);
        Assert.Equal("mock-llm", cfg.LLM.Model);
    }

    [Fact]
    public void OpenAiApiKey_IsUsedAsFallbackKey()
    {
        ClearLlmEnvironment();
        using var __ = new EnvironmentScope("OPENAI_API_KEY", "sk-openai");

        Assert.Equal("sk-openai", AgentConfig.FromEnvironment().LLM.ApiKey);
    }

    // Every DEBUG_AGENT__LLM__<NAME> the README documents must reach the config.
    // When a new one is documented, add it to the map below on purpose.
    [Fact]
    public void EveryReadmeDocumentedLlmVariable_IsHonoured()
    {
        var readme = File.ReadAllText(Path.Combine(FindRepoRoot(), "README.md"));
        var documented = System.Text.RegularExpressions.Regex.Matches(readme, "DEBUG_AGENT__LLM__([A-Z_]+)")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .OrderBy(name => name)
            .ToList();

        Assert.NotEmpty(documented);
        var expected = new Dictionary<string, string>
        {
            ["API_KEY"] = "ApiKey",
            ["BASE_URL"] = "BaseUrl",
            ["MODEL"] = "Model",
        };
        var unknown = documented.Where(name => !expected.ContainsKey(name)).ToList();
        Assert.True(unknown.Count == 0, "New README LLM variables without a test mapping: " + string.Join(", ", unknown));

        ClearLlmEnvironment();
        foreach (var name in documented)
        {
            using var __ = new EnvironmentScope("DEBUG_AGENT__LLM__" + name, name == "BASE_URL" ? "http://127.0.0.1:18080/v1" : "value-" + name);
            var value = typeof(LLMConfig).GetProperty(expected[name])!.GetValue(AgentConfig.FromEnvironment().LLM);
            Assert.True(value!.ToString()!.Contains("127.0.0.1") || value.ToString() == "value-" + name,
                $"DEBUG_AGENT__LLM__{name} is documented but not honoured (got '{value}')");
        }
    }

    private static void ClearLlmEnvironment()
    {
        foreach (var name in new[]
        {
            "LLM_API_KEY", "LLM_BASE_URL", "LLM_MODEL", "OPENAI_API_KEY",
            "DEBUG_AGENT__LLM_API_KEY", "DEBUG_AGENT__LLM_BASE_URL", "DEBUG_AGENT__LLM_MODEL",
            "DEBUG_AGENT__LLM__API_KEY", "DEBUG_AGENT__LLM__BASE_URL", "DEBUG_AGENT__LLM__MODEL",
        })
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "README.md")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("README.md not found");
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
