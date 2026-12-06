using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// The mutating flag and the startup warning are process-global state, so every test that
// touches them lives in one collection that never runs alongside another collection.
[CollectionDefinition("MutatingFlag", DisableParallelization = true)]
public sealed class MutatingFlagCollection
{
}

[Collection("MutatingFlag")]
public class MutatingToolsTests
{
    private static readonly string[] MutatingTools = { "trigger_gc", "set_log_level", "clear_cache" };

    private static HashSet<string> SchemaNames() =>
        JsonSerializer.SerializeToElement(GlobalRegistry.Instance.AllSchemas())
            .EnumerateArray()
            .Select(s => s.GetProperty("function").GetProperty("name").GetString() ?? "")
            .ToHashSet();

    // Tools return anonymous objects; go through JSON like the engine does.
    private static JsonElement Execute(string tool, Dictionary<string, object>? args = null) =>
        JsonSerializer.SerializeToElement(GlobalRegistry.Instance.Execute(tool, args ?? new Dictionary<string, object>()));
    private static JsonElement ExecuteRaw(string tool, string jsonArgs) =>
        Execute(tool, JsonSerializer.Deserialize<Dictionary<string, object>>(jsonArgs) ?? new Dictionary<string, object>());

    private static string? Error(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("error", out var e) ? e.GetString() : null;

    [Fact]
    public void MutatingToolsAreHiddenAndRefusedByDefault()
    {
        try
        {
            _ = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));

            Assert.False(GlobalRegistry.MutatingToolsAllowed);
            var names = SchemaNames();
            foreach (var tool in MutatingTools)
            {
                Assert.DoesNotContain(tool, names);
                var error = Error(Execute(tool, tool == "set_log_level"
                    ? new Dictionary<string, object> { ["category"] = "Default", ["level"] = "Warning" }
                    : new Dictionary<string, object>()));
                Assert.Contains("disabled", error);
                Assert.Contains(tool, error);
                Assert.Contains("DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true", error);
            }

            // Read-only tools remain available.
            foreach (var tool in new[] { "get_memory_stats", "get_recent_logs", "get_cache_keys", "test_endpoint", "get_log_levels" })
                Assert.Contains(tool, names);
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public void MutatingToolsAreOfferedAndRunAfterOptIn()
    {
        try
        {
            _ = new DebugEngine(TestHostFactory.HardeningConfig(c => c.AllowMutatingTools = true));

            Assert.True(GlobalRegistry.MutatingToolsAllowed);
            var names = SchemaNames();
            foreach (var tool in MutatingTools)
                Assert.Contains(tool, names);

            var gc = Execute("trigger_gc");
            Assert.Null(Error(gc));
            Assert.True(gc.TryGetProperty("managed_after_mb", out _));
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public void OptInRunsClearCacheAndSetLogLevel()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(c => c.AllowMutatingTools = true));
        builder.Services.AddMemoryCache();
        using var app = builder.Build();
        app.MapDebugAgent(); // wires AgentContext.Services to this host
        try
        {
            _ = new DebugEngine(TestHostFactory.HardeningConfig(c => c.AllowMutatingTools = true));

            var cache = app.Services.GetRequiredService<IMemoryCache>();
            cache.Set("orders:all", new object());
            cache.Set("orders:1", new object());

            var cleared = Execute("clear_cache");
            Assert.Null(Error(cleared));
            Assert.Equal("cleared", cleared.GetProperty("status").GetString());
            Assert.Equal(0, cleared.GetProperty("remaining").GetInt32());
            Assert.False(cache.TryGetValue("orders:all", out _));

            var provider = app.Services.GetRequiredService<InMemoryLoggerProvider>();
            var logger = provider.CreateLogger("MyApp.Orders.OrderService");
            Assert.True(logger.IsEnabled(LogLevel.Debug));
            var level = ExecuteRaw("set_log_level", "{\"category\":\"MyApp\",\"level\":\"warning\"}");
            Assert.Null(Error(level));
            Assert.Equal("Warning", level.GetProperty("level").GetString());
            Assert.False(logger.IsEnabled(LogLevel.Debug));
            Assert.False(logger.IsEnabled(LogLevel.Information));
            Assert.True(logger.IsEnabled(LogLevel.Warning));
            Assert.True(provider.CreateLogger("Other").IsEnabled(LogLevel.Debug));

            Assert.Equal("invalid level \"nope\": must be Trace, Debug, Information, Warning, Error or Critical",
                Error(ExecuteRaw("set_log_level", "{\"category\":\"MyApp\",\"level\":\"nope\"}")));
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("GET", true)]
    [InlineData("get", true)]
    [InlineData("HEAD", true)]
    [InlineData("OPTIONS", true)]
    [InlineData("POST", false)]
    [InlineData("put", false)]
    [InlineData("PATCH", false)]
    [InlineData("DELETE", false)]
    [InlineData("TRACE", false)]
    public void IsSafeHttpMethodAcceptsOnlyReadOnlyMethods(string method, bool expected)
    {
        Assert.Equal(expected, GlobalRegistry.IsSafeHttpMethod(method));
    }

    [Fact]
    public async Task ToolsEndpointGoesThroughTheGate()
    {
        try
        {
            await using (var app = await TestHostFactory.CreateAsync(_ => { }))
            {
                using var json = JsonDocument.Parse(await app.Client.GetStringAsync("/agent/api/tools"));
                var names = json.RootElement.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString() ?? "")
                    .ToHashSet();
                foreach (var tool in MutatingTools)
                    Assert.DoesNotContain(tool, names);
                Assert.Contains("get_memory_stats", names);
            }

            await using (var app = await TestHostFactory.CreateAsync(c => c.AllowMutatingTools = true))
            {
                using var json = JsonDocument.Parse(await app.Client.GetStringAsync("/agent/api/tools"));
                var names = json.RootElement.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString() ?? "")
                    .ToHashSet();
                foreach (var tool in MutatingTools)
                    Assert.Contains(tool, names);
            }
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public async Task EndpointTestingRefusesUnsafeMethodsByDefaultAndUnlocksThemOnOptIn()
    {
        // A real Kestrel host: test_endpoint issues genuine HTTP requests to the app's own port.
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = builder.Build();
        app.MapGet("/ping", () => "pong");
        app.MapPost("/echo", () => "ok");
        app.MapDelete("/orders/{id}", (int id) => Results.NoContent());
        app.MapDebugAgent();
        await app.StartAsync();

        // test_endpoint resolves the base URL from IConfiguration["Urls"]; point it at the bound port.
        app.Services.GetRequiredService<IConfiguration>()["Urls"] = app.Urls.First();

        try
        {
            // Default: unsafe methods are refused before any request leaves the process.
            var delete = ExecuteRaw("test_endpoint", "{\"method\":\"DELETE\",\"path\":\"/orders/1\"}");
            Assert.Contains("disabled", Error(delete));
            Assert.False(delete.TryGetProperty("status", out _));

            var batch = ExecuteRaw("batch_test_endpoints",
                "{\"tests\":[{\"method\":\"POST\",\"path\":\"/echo\"},{\"method\":\"GET\",\"path\":\"/ping\"}]}");
            Assert.Null(Error(batch));
            var results = batch.GetProperty("results").EnumerateArray().ToList();
            Assert.Equal(2, results.Count);
            Assert.False(results[0].GetProperty("passed").GetBoolean());
            Assert.Contains("disabled", results[0].GetProperty("error").GetString());
            Assert.Equal(0, results[0].GetProperty("index").GetInt32());
            Assert.Equal("POST", results[0].GetProperty("method").GetString());
            // Remaining entries continue.
            Assert.True(results[1].GetProperty("passed").GetBoolean());
            Assert.Equal(200, results[1].GetProperty("actual_status").GetInt32());
            Assert.Equal(1, results[1].GetProperty("index").GetInt32());
            Assert.Equal(1, batch.GetProperty("failed").GetInt32());

            // Safe methods still work.
            var get = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/ping\"}");
            Assert.Null(Error(get));
            Assert.Equal(200, get.GetProperty("status").GetInt32());
            var emptyMethod = ExecuteRaw("test_endpoint", "{\"path\":\"/ping\"}");
            Assert.Equal(200, emptyMethod.GetProperty("status").GetInt32());

            // The path must be relative: the base URL is pinned to this app. (Plain http:// is
            // deliberate — it is an attacker-supplied absolute URL string, never requested.)
            foreach (var path in new[] { "http://example.com/x", "example.com/x", "//example.com/x", "x", "" })
            {
                var rejected = ExecuteRaw("test_endpoint",
                    JsonSerializer.Serialize(new { method = "GET", path }));
                Assert.Contains("path", Error(rejected));
                Assert.Contains("relative", Error(rejected));
                Assert.False(rejected.TryGetProperty("status", out _));
            }

            // Opt-in unlocks unsafe methods.
            _ = new DebugEngine(TestHostFactory.HardeningConfig(c => c.AllowMutatingTools = true));
            var post = ExecuteRaw("test_endpoint", "{\"method\":\"POST\",\"path\":\"/echo\",\"body\":\"{}\"}");
            Assert.Null(Error(post));
            Assert.Equal(200, post.GetProperty("status").GetInt32());
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public void StartupWarningIsEmittedOnceWithoutKeyAndNeverWithKey()
    {
        DebugEngine.ResetStartupWarningForTests();
        var originalError = Console.Error;
        var originalOut = Console.Out;
        using var stderr = new StringWriter();
        using var stdout = new StringWriter();
        Console.SetError(stderr);
        Console.SetOut(stdout);
        try
        {
            _ = new DebugEngine(TestHostFactory.HardeningConfig(c => c.ApiKey = "secret"));
            Assert.Equal("", stderr.ToString());

            _ = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));
            _ = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));

            var text = stderr.ToString();
            Assert.StartsWith("[debug-agent] WARNING: DEBUG_AGENT_API_KEY is not set", text);
            Assert.Contains("unauthenticated", text);
            Assert.Contains("safe on localhost only", text);
            Assert.Equal(1, CountLines(text));
            Assert.Equal("", stdout.ToString());
        }
        finally
        {
            Console.SetError(originalError);
            Console.SetOut(originalOut);
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    private static int CountLines(string text) => text.Split('\n').Length - 1;

    [Fact]
    public void SystemPromptAdvertisesOnlyTheOfferedTools()
    {
        try
        {
            var gated = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));
            var gatedOffered = SchemaNames();
            Assert.Equal(gatedOffered.Count, PromptToolCount(gated));
            foreach (var tool in MutatingTools)
                Assert.DoesNotContain(tool, gated.SystemPrompt);

            var optedIn = new DebugEngine(TestHostFactory.HardeningConfig(c => c.AllowMutatingTools = true));
            var optedInOffered = SchemaNames();
            Assert.Equal(optedInOffered.Count, PromptToolCount(optedIn));
            Assert.Equal(gatedOffered.Count + MutatingTools.Length, PromptToolCount(optedIn));
            Assert.Equal(GlobalRegistry.Instance.Names().Count, PromptToolCount(optedIn));
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    private static int PromptToolCount(DebugEngine engine)
    {
        var match = System.Text.RegularExpressions.Regex.Match(engine.SystemPrompt, @"You have (\d+) tools available");
        Assert.True(match.Success, "system prompt does not state a tool count");
        return int.Parse(match.Groups[1].Value);
    }

    [Fact]
    public void AllowMutatingToolsDefaultsToFalseInCodeAndConfig()
    {
        Assert.False(new AgentConfig().AllowMutatingTools);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:Enabled"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddDebugAgent(configuration);
        Assert.False(services.BuildServiceProvider().GetRequiredService<AgentConfig>().AllowMutatingTools);
    }

    [Fact]
    public void AllowMutatingToolsIsReadFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DebugAgent:AllowMutatingTools"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddDebugAgent(configuration);
        Assert.True(services.BuildServiceProvider().GetRequiredService<AgentConfig>().AllowMutatingTools);
    }

    [Fact]
    public void AllowMutatingToolsIsReadFromTheEnvironment()
    {
        using var clear = new EnvironmentScope("DEBUG_AGENT_ALLOW_MUTATING_TOOLS", null);
        using var clearDouble = new EnvironmentScope("DEBUG_AGENT__ALLOW_MUTATING_TOOLS", null);
        Assert.False(AgentConfig.FromEnvironment().AllowMutatingTools);

        using var plain = new EnvironmentScope("DEBUG_AGENT_ALLOW_MUTATING_TOOLS", "true");
        Assert.True(AgentConfig.FromEnvironment().AllowMutatingTools);

        plain.Dispose();
        using var prefixed = new EnvironmentScope("DEBUG_AGENT__ALLOW_MUTATING_TOOLS", "1");
        Assert.True(AgentConfig.FromEnvironment().AllowMutatingTools);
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
