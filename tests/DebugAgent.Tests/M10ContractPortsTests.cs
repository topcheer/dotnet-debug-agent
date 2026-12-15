using System.Diagnostics;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// M10-D1: the three M8 contracts whose ports did not list .NET: get_config_sources, get_routes,
// get_thread_summary. Tool name = contract name, common keys one by one, platform keys under `dotnet`.
[Collection("MutatingFlag")]
public class M10ContractPortsTests : IDisposable
{
    public M10ContractPortsTests() => AgentContext.ResetForTests();
    public void Dispose() { AgentContext.ResetForTests(); ConfigurationInspector.ResetForTests(); }

    // ── get_config_sources ────────────────────────────────────────────────────────────

    [Fact]
    public void get_config_sources_without_a_host_answers_every_common_key_and_how_to_register_one()
    {
        var result = ContractTool.Call("get_config_sources");

        ContractTool.AssertKeys(result, "count", "configs", "config_name", "hint", "message", "dotnet");
        Assert.Equal(0, result.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Object, result.GetProperty("configs").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("config_name").ValueKind);
        Assert.Contains("last provider that has a key wins", result.GetProperty("hint").GetString());
        Assert.Contains("RegisterConfiguration", result.GetProperty("message").GetString());
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "configurations", "key_count", "granularity", "provider_files", "registered_configurations");
        Assert.Equal("key", result.GetProperty("dotnet").GetProperty("granularity").GetString());
    }

    [Fact]
    public void get_config_sources_names_the_winning_provider_class_of_every_key_of_a_registered_configuration()
    {
        using var environment = new ScopedEnvironmentVariable("M10_CONFIG_SOURCES_PROBE", "from-env");
        var builder = new ConfigurationBuilder();
        builder.AddInMemoryCollection(new Dictionary<string, string?> { ["Orders:Limit"] = "10", ["Only:Memory"] = "m" });
        using var file = new TempConfigFile("""{"Orders": {"Limit": 25, "OnlyFile": "f"}}""");
        builder.AddJsonFile(file.Path, optional: false);
        builder.AddEnvironmentVariables("M10_CONFIG_SOURCES_");
        builder.AddCommandLine(["--Orders:Limit=40"]);
        IConfigurationRoot configuration = builder.Build();
        ConfigurationInspector.RegisterConfiguration("probe", configuration);

        var result = ContractTool.Call("get_config_sources", new() { ["config_name"] = "probe" });

        Assert.Equal(1, result.GetProperty("count").GetInt32());
        Assert.Equal("probe", result.GetProperty("config_name").GetString());
        var configs = result.GetProperty("configs");
        var probe = configs.GetProperty("probe");
        // The last provider that has a key wins: the command line over the environment over the file over memory.
        Assert.Equal("override", probe.GetProperty("Orders:Limit").GetString());
        Assert.Equal("env", probe.GetProperty("PROBE").GetString()); // the prefix is stripped by the provider
        Assert.Equal("file", probe.GetProperty("Orders:OnlyFile").GetString());
        Assert.Equal("default", probe.GetProperty("Only:Memory").GetString());
        var dotnet = result.GetProperty("dotnet");
        Assert.Equal(4, dotnet.GetProperty("key_count").GetInt32());
        var files = dotnet.GetProperty("provider_files");
        Assert.Equal(System.IO.Path.GetFileName(file.Path), files.EnumerateObject().First().Value.GetString());
        Assert.Equal(new[] { "probe" }, dotnet.GetProperty("registered_configurations").EnumerateArray().Select(n => n.GetString()).ToArray());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
    }

    [Fact]
    public async Task get_config_sources_reports_the_hosts_configuration_from_its_service_provider()
    {
        await using var app = await StartHostAsync(configure: null, configuration =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["M10:FromHost"] = "yes" });
        });
        try
        {
            var result = ContractTool.Call("get_config_sources");
            Assert.True(result.GetProperty("count").GetInt32() >= 1);
            var configs = result.GetProperty("configs");
            var fromHost = configs.EnumerateObject()
                .SelectMany(c => c.Value.EnumerateObject())
                .FirstOrDefault(p => p.Name == "M10:FromHost");
            Assert.Equal("default", fromHost.Value.GetString());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    [Fact]
    public void get_config_sources_for_an_unknown_name_says_so()
    {
        using var file = new TempConfigFile("""{"A": 1}""");
        ConfigurationInspector.RegisterConfiguration("probe", new ConfigurationBuilder().AddJsonFile(file.Path).Build());
        var result = ContractTool.Call("get_config_sources", new() { ["config_name"] = "nope" });
        Assert.Equal(0, result.GetProperty("count").GetInt32());
        Assert.Equal("No configuration named 'nope'.", result.GetProperty("message").GetString());
    }

    // ── get_routes ────────────────────────────────────────────────────────────────────

    [Fact]
    public void get_routes_without_a_host_answers_every_common_key()
    {
        var result = ContractTool.Call("get_routes");

        ContractTool.AssertKeys(result, "framework", "route_count", "routes", "message", "dotnet");
        Assert.Equal(JsonValueKind.Null, result.GetProperty("framework").ValueKind);
        Assert.Equal(0, result.GetProperty("route_count").GetInt32());
        Assert.Empty(result.GetProperty("routes").EnumerateArray());
        Assert.Contains("EndpointDataSource", result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task get_routes_lists_every_route_with_upper_case_methods_and_the_handler_name()
    {
        await using var app = await StartHostAsync(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(M10RoutesTestController).Assembly);
            services.AddHealthChecks();
        }, configureApp: app =>
        {
            app.MapControllers();
            app.MapGet("/m10/users/{id}", (int id) => new { id }).WithName("M10GetUser");
            app.MapMethods("/m10/echo", new[] { "post", "PUT" }, () => "ok");
            app.MapHealthChecks("/health");
        });
        try
        {
            var result = ContractTool.Call("get_routes");

            ContractTool.AssertKeys(result, "framework", "route_count", "routes", "message", "dotnet");
            Assert.Equal("aspnetcore", result.GetProperty("framework").GetString());
            var routes = result.GetProperty("routes").EnumerateArray().ToList();
            Assert.Equal(routes.Count, result.GetProperty("route_count").GetInt32());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            foreach (var route in routes)
                ContractTool.AssertKeys(route, "framework", "path", "methods", "name");

            var user = routes.Single(r => r.GetProperty("path").GetString() == "/m10/users/{id}");
            Assert.Equal(new[] { "GET" }, user.GetProperty("methods").EnumerateArray().Select(m => m.GetString()).ToArray());
            Assert.Equal("M10GetUser", user.GetProperty("name").GetString());
            Assert.Equal("aspnetcore", user.GetProperty("framework").GetString());

            var echo = routes.Single(r => r.GetProperty("path").GetString() == "/m10/echo");
            Assert.Equal(new[] { "POST", "PUT" }, echo.GetProperty("methods").EnumerateArray().Select(m => m.GetString()).ToArray());
            // A lambda's compiler-generated method is no handler name: null when none, the display name says the rest.
            Assert.Equal(JsonValueKind.Null, echo.GetProperty("name").ValueKind);
            Assert.Contains("/m10/echo", echo.GetProperty("display_name").GetString());

            // The attribute was written without a leading slash: the pattern is reported as written.
            var controller = routes.Single(r => r.GetProperty("path").GetString() == "api/m10test/{id}");
            Assert.Equal(new[] { "GET" }, controller.GetProperty("methods").EnumerateArray().Select(m => m.GetString()).ToArray());
            Assert.Equal("M10RoutesTest.Get", controller.GetProperty("name").GetString());

            var dotnet = result.GetProperty("dotnet");
            ContractTool.AssertKeys(dotnet, "frameworks", "data_sources", "endpoint_count", "non_route_endpoints", "method_convention");
            // The health check is a route endpoint without HTTP methods.
            var health = routes.Single(r => r.GetProperty("path").GetString() == "/health");
            Assert.Empty(health.GetProperty("methods").EnumerateArray());
            Assert.Equal(routes.Count + dotnet.GetProperty("non_route_endpoints").GetInt32(), dotnet.GetProperty("endpoint_count").GetInt32());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    [Fact]
    public async Task get_routes_for_another_framework_says_that_aspnetcore_is_the_only_one()
    {
        Assert.Contains("Service provider not available", ContractTool.Call("get_routes", new() { ["framework"] = "gin" }).GetProperty("message").GetString());
        await using var app = await StartHostAsync(configure: null);
        try
        {
            var result = ContractTool.Call("get_routes", new() { ["framework"] = "gin" });
            Assert.Equal(JsonValueKind.Null, result.GetProperty("framework").ValueKind);
            Assert.Equal(0, result.GetProperty("route_count").GetInt32());
            Assert.Empty(result.GetProperty("routes").EnumerateArray());
            Assert.Contains("framework: aspnetcore", result.GetProperty("message").GetString());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    // ── get_thread_summary ────────────────────────────────────────────────────────────

    [Fact]
    public void get_thread_summary_counts_the_os_threads_by_state_and_lists_up_to_100_of_them()
    {
        // The tool's own answer, before the M6 budget: on a busy host the 100 entries exceed the budget and the
        // formatter trims the array, which is the formatter's contract, not the tool's.
        var result = ContractTool.CallRaw("get_thread_summary");

        ContractTool.AssertKeys(result, "total_threads", "threads", "threads_truncated", "thread_states", "daemon_threads", "peak_threads", "message", "dotnet");
        var total = result.GetProperty("total_threads").GetInt32();
        using var process = Process.GetCurrentProcess();
        Assert.InRange(total, 1, process.Threads.Count + 50);
        var threads = result.GetProperty("threads").EnumerateArray().ToList();
        Assert.Equal(Math.Min(total, 100), threads.Count);
        Assert.Equal(Math.Max(0, total - 100), result.GetProperty("threads_truncated").GetInt32());
        foreach (var thread in threads)
        {
            ContractTool.AssertKeys(thread, "name", "id", "state", "daemon", "wait_reason", "start_time");
            Assert.Equal(JsonValueKind.Null, thread.GetProperty("name").ValueKind);     // the BCL gives no managed name
            Assert.Equal(JsonValueKind.Null, thread.GetProperty("daemon").ValueKind);   // ... and no background flag
            Assert.Equal(JsonValueKind.Number, thread.GetProperty("id").ValueKind); // the OS id as an int: may be negative or 0
            Assert.False(string.IsNullOrEmpty(thread.GetProperty("state").GetString()));
        }
        var states = result.GetProperty("thread_states");
        Assert.Equal(total, states.EnumerateObject().Sum(p => p.Value.GetInt32()));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("daemon_threads").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("peak_threads").ValueKind); // per contract for every port
        var dotnet = result.GetProperty("dotnet");
        ContractTool.AssertKeys(dotnet, "thread_source", "wait_reasons", "max_entries", "note");
        Assert.Equal(100, dotnet.GetProperty("max_entries").GetInt32());
        Assert.Contains("no managed thread name", dotnet.GetProperty("note").GetString());
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────

    private static async Task<WebApplication> StartHostAsync(Action<IServiceCollection>? configure, Action<ConfigurationManager>? configuration = null, Action<WebApplication>? configureApp = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        configuration?.Invoke(builder.Configuration);
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.MapDebugAgent();
        configureApp?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private sealed class TempConfigFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"m10-config-{Guid.NewGuid():N}.json");
        public TempConfigFile(string json) => File.WriteAllText(Path, json);
        public void Dispose() { try { File.Delete(Path); } catch { } }
    }

    private sealed class ScopedEnvironmentVariable : IDisposable
    {
        private readonly string _name; private readonly string? _before;
        public ScopedEnvironmentVariable(string name, string value) { _name = name; _before = Environment.GetEnvironmentVariable(name); Environment.SetEnvironmentVariable(name, value); }
        public void Dispose() => Environment.SetEnvironmentVariable(_name, _before);
    }
}

[ApiController]
[Route("api/m10test")]
public class M10RoutesTestController : ControllerBase
{
    [HttpGet("{id}")]
    public IActionResult Get(int id) => Ok(id);
}
