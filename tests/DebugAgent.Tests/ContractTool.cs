using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// Shared helper of the M8 contract tool tests: calls a tool through the registry (M5 timeout), then the
// engine's formatting step (M3 redaction, M6 budget) and hands back the JSON the model receives. Classes
// that touch process-wide registrations (locks, pools, sessions, Redis clients, jobs) run in the
// "ContractTools" collection so that they do not run in parallel.
internal static class ContractTool
{
    public static JsonElement Call(string tool, Dictionary<string, object>? args = null)
    {
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        var raw = registry.Execute(tool, args ?? new Dictionary<string, object>());
        using var document = JsonDocument.Parse(ToolResultFormatter.Format(raw, ToolResultFormatter.DefaultBudget));
        return document.RootElement.Clone();
    }

    // The tool's own answer, before the M6 budget (for bounds that belong to the tool, not to the budget).
    public static JsonElement CallRaw(string tool, Dictionary<string, object>? args = null)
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
