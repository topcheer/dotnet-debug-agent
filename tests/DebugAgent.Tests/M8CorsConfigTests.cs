using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_cors_config`: the common keys are added to the existing `default_policy_name` and
// `default_policy`; without a host the tool still answers every common key.
[Collection("MutatingFlag")]
public class M8CorsConfigTests : IDisposable
{
    public M8CorsConfigTests() => AgentContext.ResetForTests();
    public void Dispose() => AgentContext.ResetForTests();
    private static readonly string[] Common = { "detected", "source", "origins", "allow_all_origins", "methods", "headers", "expose_headers", "allow_credentials", "max_age", "message" };

    [Fact]
    public void get_cors_config_without_a_host_returns_every_common_key()
    {
        AgentContext.ResetForTests();
        var result = ContractTool.Call("get_cors_config");
        ContractTool.AssertKeys(result, Common);
        Assert.False(result.GetProperty("detected").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("source").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("origins").ValueKind);
        Assert.Contains("AddDebugAgent", result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task get_cors_config_reports_the_host_policy_with_arrays_and_keeps_its_own_keys()
    {
        await using var app = await StartHostAsync(services => services.AddCors(options => options.AddDefaultPolicy(policy => policy
            .WithOrigins("https://a.example", "https://b.example")
            .WithMethods("GET", "post")
            .WithHeaders("X-Api-Key")
            .WithExposedHeaders("X-Request-Id")
            .AllowCredentials()
            .SetPreflightMaxAge(TimeSpan.FromSeconds(600)))));
        try
        {
            var result = ContractTool.Call("get_cors_config");
            Assert.True(result.GetProperty("detected").GetBoolean());
            Assert.Equal("AspNetCore.Cors", result.GetProperty("source").GetString());
            Assert.Equal(new[] { "https://a.example", "https://b.example" }, result.GetProperty("origins").EnumerateArray().Select(o => o.GetString()).ToArray());
            Assert.False(result.GetProperty("allow_all_origins").GetBoolean());
            Assert.Equal(new[] { "GET", "POST" }, result.GetProperty("methods").EnumerateArray().Select(m => m.GetString()).ToArray());
            Assert.Equal(new[] { "X-Api-Key" }, result.GetProperty("headers").EnumerateArray().Select(h => h.GetString()).ToArray());
            Assert.Equal(new[] { "X-Request-Id" }, result.GetProperty("expose_headers").EnumerateArray().Select(h => h.GetString()).ToArray());
            Assert.True(result.GetProperty("allow_credentials").GetBoolean());
            Assert.Equal(600, result.GetProperty("max_age").GetInt32());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            // The keys the tool had before M8 stay.
            Assert.Equal("__DefaultCorsPolicy", result.GetProperty("default_policy_name").GetString());
            Assert.Equal(JsonValueKind.Object, result.GetProperty("default_policy").ValueKind);
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    [Fact]
    public async Task get_cors_config_reports_the_agents_own_policy_when_the_host_has_none()
    {
        await using var app = await StartHostAsync(_ => { }, config => config.CorsOrigin = "https://ui.example");
        try
        {
            var result = ContractTool.Call("get_cors_config");
            Assert.True(result.GetProperty("detected").GetBoolean());
            Assert.Equal("debug-agent", result.GetProperty("source").GetString());
            Assert.Equal(new[] { "https://ui.example" }, result.GetProperty("origins").EnumerateArray().Select(o => o.GetString()).ToArray());
            Assert.False(result.GetProperty("allow_all_origins").GetBoolean());
            Assert.Equal(new[] { "GET", "POST", "OPTIONS" }, result.GetProperty("methods").EnumerateArray().Select(m => m.GetString()).ToArray());
            Assert.False(result.GetProperty("allow_credentials").GetBoolean());
            Assert.Contains("no CORS policy", result.GetProperty("message").GetString());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    [Fact]
    public async Task get_cors_config_says_same_origin_only_when_a_key_is_set_with_a_wildcard()
    {
        await using var app = await StartHostAsync(_ => { }, config => { config.CorsOrigin = "*"; config.ApiKey = "k"; });
        try
        {
            var result = ContractTool.Call("get_cors_config");
            Assert.Equal("debug-agent", result.GetProperty("source").GetString());
            Assert.Empty(result.GetProperty("origins").EnumerateArray());
            Assert.False(result.GetProperty("allow_all_origins").GetBoolean());
            Assert.Contains("Same-origin", result.GetProperty("message").GetString());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    private static async Task<WebApplication> StartHostAsync(Action<IServiceCollection> configure, Action<AgentConfig>? config = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.CorsOrigin = "*";
            c.ApiKey = "";
            config?.Invoke(c);
        });
        builder.Services.AddDebugAgent(cfg);
        configure(builder.Services);
        var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        return app;
    }
}
