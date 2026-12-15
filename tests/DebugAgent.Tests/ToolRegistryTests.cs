using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

public class ToolRegistryTests
{
    private static ToolRegistry NewRegistry()
    {
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(ThrowingTools).Assembly);
        return registry;
    }

    private static string ErrorOf(ToolRegistry registry, string tool, Dictionary<string, object>? args = null)
    {
        var result = registry.Execute(tool, args ?? new Dictionary<string, object>());

        // Tools return anonymous objects; go through JSON like the engine does.
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);
        return json.RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? "" : "";
    }

    [Fact]
    public void ThrowingToolYieldsAnErrorResultInsteadOfPropagating()
    {
        var registry = NewRegistry();

        var error = ErrorOf(registry, "test_throw");

        Assert.Equal("boom", error);
    }

    [Fact]
    public void FaultedAsyncToolYieldsTheRealCause()
    {
        var registry = NewRegistry();

        var error = ErrorOf(registry, "test_async_throw");

        Assert.Equal("async boom", error);
    }

    [Fact]
    public void UnknownToolYieldsAnErrorResult()
    {
        var error = ErrorOf(NewRegistry(), "no_such_tool_exists");

        Assert.StartsWith("Unknown tool", error);
    }

    [Fact]
    public void SuccessfulToolStillReturnsItsResult()
    {
        var registry = NewRegistry();

        var result = registry.Execute("test_ok", new Dictionary<string, object> { ["name"] = "world" });

        Assert.Equal(new { greeting = "hello world" }, result);
    }

    [Fact]
    public void ProductionRegistryIsPopulatedByTheEngine()
    {
        // The engine auto-discovers the built-in inspectors at construction: 99 tools from 33 inspectors,
        // the README counts. Exact, not a floor with slack: three inspectors register a single tool, and
        // NetworkConfigTests / ReadmeDriftTests assert the same numbers, so they move together with the README.
        _ = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));

        Assert.Equal(99, GlobalRegistry.Instance.Names().Count);
    }

    private static class ThrowingTools
    {
        [DebugTool("test_throw", "always throws")]
        public static object Throw() => throw new InvalidOperationException("boom");

        [DebugTool("test_async_throw", "faults asynchronously")]
        public static Task<object> ThrowAsync() => Task.FromException<object>(new InvalidOperationException("async boom"));

        [DebugTool("test_ok", "succeeds")]
        public static object Ok([ToolParam("name")] string name) => new { greeting = "hello " + name };
    }
}
