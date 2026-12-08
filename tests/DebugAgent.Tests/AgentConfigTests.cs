using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// These tests mutate process-wide environment variables, so they live in one
// collection and never run alongside each other.
[Collection("Environment")]
public class AgentConfigTests
{
    [Fact]
    public void DefaultsMatchTheContract()
    {
        var cfg = new AgentConfig();

        Assert.True(cfg.Enabled);
        Assert.Equal("/agent", cfg.BasePath);
        Assert.Equal("", cfg.ApiKey);
        Assert.Equal("*", cfg.CorsOrigin);
        Assert.Equal(200, cfg.MaxSessions);
        Assert.Equal(3600, cfg.SessionTtlSeconds);
        Assert.Equal(100, cfg.MaxHistoryMessages);
        Assert.Equal(1 << 20, cfg.MaxBodyBytes);
        Assert.Equal(60, cfg.RateLimitPerMinute);
        Assert.Equal(MetricHistory.DefaultInterval, cfg.MetricsIntervalSeconds);
    }

    [Fact]
    public void ApiKeysAreNeverSerialized()
    {
        var cfg = new AgentConfig { ApiKey = "agent-secret-value" };
        cfg.LLM.ApiKey = "llm-secret-value";

        var json = JsonSerializer.Serialize(cfg);

        Assert.DoesNotContain("agent-secret-value", json);
        Assert.DoesNotContain("llm-secret-value", json);
        Assert.Contains(nameof(AgentConfig.MaxSessions), json);
        Assert.Contains(nameof(AgentConfig.RateLimitPerMinute), json);
    }

    [Fact]
    public void BindsHardeningSettingsFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:Enabled"] = "false",
            ["DebugAgent:BasePath"] = "/diag",
            ["DebugAgent:ApiKey"] = "cfg-key",
            ["DebugAgent:CorsOrigin"] = "https://ops.example.com",
            ["DebugAgent:MaxSessions"] = "7",
            ["DebugAgent:SessionTtlSeconds"] = "60",
            ["DebugAgent:MaxHistoryMessages"] = "12",
            ["DebugAgent:MaxBodyBytes"] = "2048",
            ["DebugAgent:RateLimitPerMinute"] = "3",
            ["DebugAgent:MetricsIntervalSeconds"] = "0",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDebugAgent(configuration);
        using var provider = services.BuildServiceProvider();

        var cfg = provider.GetRequiredService<AgentConfig>();
        Assert.False(cfg.Enabled);
        Assert.Equal("/diag", cfg.BasePath);
        Assert.Equal("cfg-key", cfg.ApiKey);
        Assert.Equal("https://ops.example.com", cfg.CorsOrigin);
        Assert.Equal(7, cfg.MaxSessions);
        Assert.Equal(60, cfg.SessionTtlSeconds);
        Assert.Equal(12, cfg.MaxHistoryMessages);
        Assert.Equal(2048, cfg.MaxBodyBytes);
        Assert.Equal(3, cfg.RateLimitPerMinute);
        Assert.Equal(0, cfg.MetricsIntervalSeconds); // 0 is kept: it disables the flight recorder

        // The engine sees the same limits.
        var engine = provider.GetRequiredService<DebugEngine>();
        Assert.Equal(12, engine.GetOrCreateSession("cfg").MaxHistory);
    }

    [Fact]
    public void InvalidConfigurationValuesFallBackToDefaults()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:MaxSessions"] = "-1",
            ["DebugAgent:SessionTtlSeconds"] = "abc",
            ["DebugAgent:MaxBodyBytes"] = "",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDebugAgent(configuration);
        using var provider = services.BuildServiceProvider();

        var cfg = provider.GetRequiredService<AgentConfig>();
        Assert.Equal(200, cfg.MaxSessions);
        Assert.Equal(3600, cfg.SessionTtlSeconds);
        Assert.Equal(1 << 20, cfg.MaxBodyBytes);
    }

    [Fact]
    public void EmptyConfigurationUsesTheDocumentedDefaults()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDebugAgent(new ConfigurationBuilder().AddInMemoryCollection().Build());
        using var provider = services.BuildServiceProvider();

        var cfg = provider.GetRequiredService<AgentConfig>();
        Assert.Equal("", cfg.ApiKey);
        Assert.Equal("*", cfg.CorsOrigin);
        Assert.Equal(200, cfg.MaxSessions);
        Assert.Equal(3600, cfg.SessionTtlSeconds);
        Assert.Equal(100, cfg.MaxHistoryMessages);
        Assert.Equal(1 << 20, cfg.MaxBodyBytes);
        Assert.Equal(60, cfg.RateLimitPerMinute);
    }

    [Theory]
    [InlineData("False", false)] // JSON `false` binds as "False"
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("True", true)]
    [InlineData("true", true)]
    [InlineData("not-a-bool", true)] // unrecognised → default
    [InlineData(null, true)]
    public void EnabledInConfigurationIsComparedByValue(string? value, bool expected)
    {
        using var _ = new EnvironmentScope("DEBUG_AGENT__ENABLED", null);
        using var __ = new EnvironmentScope("DEBUG_AGENT_ENABLED", null);
        using var ___ = new EnvironmentScope("ENABLED", null);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:Enabled"] = value,
        }).Build();

        var services = new ServiceCollection();
        services.AddDebugAgent(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(expected, provider.GetRequiredService<AgentConfig>().Enabled);
    }

    [Fact]
    public async Task DisabledInConfigurationIsNotMapped()
    {
        // JSON round-trip, exactly as an appsettings.json file would bind.
        var json = "{\"DebugAgent\":{\"Enabled\":false}}";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(configuration);
        var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        await using var __ = app;

        using var client = app.GetTestClient();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync("/agent/api/health")).StatusCode);
    }

    [Theory]
    [InlineData("DEBUG_AGENT_API_KEY", "env-key")]
    [InlineData("DEBUG_AGENT__API_KEY", "env-key")]
    public void EnvironmentSuppliesTheAgentApiKey(string variable, string value)
    {
        using var _ = new EnvironmentScope(variable, value);

        Assert.Equal(value, AgentConfig.FromEnvironment().ApiKey);
        Assert.Equal(value, new AgentConfig().ApplyEnvironment().ApiKey);
    }

    [Fact]
    public void EnvironmentOverridesConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:ApiKey"] = "cfg-key",
            ["DebugAgent:MaxSessions"] = "5",
            ["DebugAgent:Enabled"] = "true",
        }).Build();
        using var _ = new EnvironmentScope("DEBUG_AGENT__API_KEY", "env-key");
        using var __ = new EnvironmentScope("DEBUG_AGENT_MAX_SESSIONS", "11");
        using var ___ = new EnvironmentScope("DEBUG_AGENT_ENABLED", "false");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDebugAgent(configuration);
        using var provider = services.BuildServiceProvider();

        var cfg = provider.GetRequiredService<AgentConfig>();
        Assert.Equal("env-key", cfg.ApiKey);
        Assert.Equal(11, cfg.MaxSessions);
        Assert.False(cfg.Enabled);
    }

    [Fact]
    public void BareApiKeyVariableIsNotMistakenForTheAgentKey()
    {
        // "API_KEY" is a common application variable; only DEBUG_AGENT_( _)API_KEY counts.
        using var _ = new EnvironmentScope("API_KEY", "someone-elses-key");
        using var __ = new EnvironmentScope("DEBUG_AGENT__API_KEY", null);
        using var ___ = new EnvironmentScope("DEBUG_AGENT_API_KEY", null);

        Assert.Equal("", AgentConfig.FromEnvironment().ApiKey);
    }

    [Theory]
    [InlineData("DEBUG_AGENT_ENABLED", "false", false)]
    [InlineData("DEBUG_AGENT__ENABLED", "false", false)]
    [InlineData("DEBUG_AGENT_ENABLED", "False", false)]
    [InlineData("DEBUG_AGENT_ENABLED", "0", false)]
    [InlineData("DEBUG_AGENT_ENABLED", "f", false)]
    [InlineData("DEBUG_AGENT_ENABLED", "FALSE", false)]
    [InlineData("DEBUG_AGENT_ENABLED", "1", true)]
    [InlineData("DEBUG_AGENT_ENABLED", "t", true)]
    [InlineData("DEBUG_AGENT_ENABLED", "True", true)]
    [InlineData("DEBUG_AGENT_ENABLED", "yes", true)]
    [InlineData("DEBUG_AGENT_ENABLED", "", true)]
    public void EnabledIsReadFromTheEnvironment(string variable, string value, bool expected)
    {
        using var _ = new EnvironmentScope("DEBUG_AGENT__ENABLED", null);
        using var __ = new EnvironmentScope("ENABLED", null);
        using var ___ = new EnvironmentScope(variable, value);

        Assert.Equal(expected, AgentConfig.FromEnvironment().Enabled);
    }

    [Theory]
    [InlineData("DEBUG_AGENT_MAX_SESSIONS", "25", 25)]
    [InlineData("DEBUG_AGENT__MAX_SESSIONS", "25", 25)]
    [InlineData("DEBUG_AGENT_MAX_SESSIONS", "-3", 200)]
    [InlineData("DEBUG_AGENT_MAX_SESSIONS", "abc", 200)]
    [InlineData("DEBUG_AGENT_MAX_SESSIONS", "", 200)]
    [InlineData("DEBUG_AGENT_MAX_SESSIONS", "0", 0)]
    public void IntegerLimitsAreReadFromTheEnvironment(string variable, string value, int expected)
    {
        using var _ = new EnvironmentScope("DEBUG_AGENT__MAX_SESSIONS", null);
        using var __ = new EnvironmentScope(variable, value);

        Assert.Equal(expected, AgentConfig.FromEnvironment().MaxSessions);
    }

    [Fact]
    public void EveryLimitCanBeDisabledWithZero()
    {
        var names = new[]
        {
            "MAX_SESSIONS", "SESSION_TTL_SECONDS", "MAX_HISTORY", "MAX_BODY_BYTES", "RATE_LIMIT",
        };
        var scopes = names.SelectMany(n => new[] { "DEBUG_AGENT_" + n, "DEBUG_AGENT__" + n }.Select(v => new EnvironmentScope(v, "0")))
            .ToArray();
        try
        {
            var cfg = AgentConfig.FromEnvironment();

            Assert.Equal(0, cfg.MaxSessions);
            Assert.Equal(0, cfg.SessionTtlSeconds);
            Assert.Equal(0, cfg.MaxHistoryMessages);
            Assert.Equal(0, cfg.MaxBodyBytes);
            Assert.Equal(0, cfg.RateLimitPerMinute);
        }
        finally
        {
            foreach (var scope in scopes) scope.Dispose();
        }
    }

    [Theory]
    [InlineData("DEBUG_AGENT_METRICS_INTERVAL_SECONDS", "0", 0)]
    [InlineData("DEBUG_AGENT__METRICS_INTERVAL_SECONDS", "5", 5)]
    [InlineData("DEBUG_AGENT_METRICS_INTERVAL_SECONDS", "3600", 3600)]
    [InlineData("DEBUG_AGENT_METRICS_INTERVAL_SECONDS", "3601", 10)] // outside 1..3600: the default
    [InlineData("DEBUG_AGENT_METRICS_INTERVAL_SECONDS", "-3", 10)]
    [InlineData("DEBUG_AGENT_METRICS_INTERVAL_SECONDS", "abc", 10)]
    [InlineData("DEBUG_AGENT_METRICS_INTERVAL_SECONDS", "", 10)]
    public void MetricsIntervalIsReadFromTheEnvironment(string variable, string value, int expected)
    {
        using var _ = new EnvironmentScope("DEBUG_AGENT__METRICS_INTERVAL_SECONDS", null);
        using var __ = new EnvironmentScope(variable, value);

        Assert.Equal(expected, AgentConfig.FromEnvironment().MetricsIntervalSeconds);
    }

    [Fact]
    public void CorsOriginIsReadFromTheEnvironment()
    {
        using var _ = new EnvironmentScope("DEBUG_AGENT__CORS_ORIGIN", null);
        using var __ = new EnvironmentScope("DEBUG_AGENT_CORS_ORIGIN", "https://ops.example.com");

        Assert.Equal("https://ops.example.com", AgentConfig.FromEnvironment().CorsOrigin);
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
