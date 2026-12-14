using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// Shared helper of the M8 contract tool tests: calls a tool through the registry, the way the engine
// does (M5 timeout, then the M6 formatter turns the result into the JSON the model receives), and hands
// back that JSON. Classes that touch process-wide registrations (locks, pools, sessions, Redis clients,
// jobs) run in the "ContractTools" collection so that they do not run in parallel.
internal static class ContractTool
{
    public static JsonElement Call(string tool, Dictionary<string, object>? args = null)
    {
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        return JsonSerializer.SerializeToElement(registry.Execute(tool, args ?? new Dictionary<string, object>()), ToolResultFormatter.JsonOptions);
    }

    public static void AssertKeys(JsonElement result, params string[] keys)
    {
        Assert.Equal(JsonValueKind.Object, result.ValueKind);
        foreach (var key in keys)
            Assert.True(result.TryGetProperty(key, out _), $"missing key `{key}` in {result.GetRawText()}");
    }
}
