using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// A required argument the model omits must come back as "<name> is required" - never as the
// framework text a tool body produces when it dereferences the null the registry used to pass
// ("Value cannot be null. (Parameter 'json')", "Snapshot '' not found").
public class RequiredArgumentTests
{
    private static ToolRegistry NewRegistry()
    {
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        return registry;
    }

    // Tools return anonymous objects; go through JSON like the engine does.
    private static string? Error(ToolRegistry registry, string tool, Dictionary<string, object>? args = null)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(registry.Execute(tool, args ?? new Dictionary<string, object>())));
        return json.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
    }

    [Theory]
    [InlineData("batch_test_endpoints", "tests is required")]
    [InlineData("evaluate_flag", "flag_name is required")]
    [InlineData("get_cache_value", "key is required")]
    [InlineData("get_configuration_value", "key is required")]
    [InlineData("get_service_detail", "typeName is required")]
    [InlineData("resolve_service", "typeName is required")]
    [InlineData("get_endpoint_detail", "pattern is required")]
    [InlineData("get_db_context_info", "typeName is required")]
    [InlineData("get_background_service_detail", "typeName is required")]
    [InlineData("search_logs", "keyword is required")]
    [InlineData("test_endpoint", "path is required")]
    [InlineData("get_metric_history", "metric is required")]
    public void OmittedRequiredArgumentIsNamedInTheError(string tool, string expected)
    {
        Assert.Equal(expected, Error(NewRegistry(), tool));
    }

    [Theory]
    [InlineData("compare_snapshots")]
    [InlineData("compare_heap_snapshots")]
    public void SnapshotComparisonNamesBothMissingIds(string tool)
    {
        var registry = NewRegistry();

        Assert.Equal("snapshot1_id and snapshot2_id are required", Error(registry, tool));
        Assert.Equal("snapshot2_id is required", Error(registry, tool, Args("snapshot1_id", "snap-001")));
        Assert.Equal("snapshot1_id is required", Error(registry, tool, Args("snapshot2_id", "snap-002")));
    }

    // Both comparisons take the same snake_case IDs as the Go/Python ports (they used to be
    // camelCase in the schema, so the model could not have known the names from the README).
    [Theory]
    [InlineData("compare_snapshots", "take_snapshot")]
    [InlineData("compare_heap_snapshots", "take_heap_snapshot")]
    public void SnapshotComparisonRoundTripsThroughTheRegistry(string tool, string take)
    {
        var registry = NewRegistry();

        // The schema is what the model reads.
        var schema = JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray()
            .Single(s => s.GetProperty("function").GetProperty("name").GetString() == tool)
            .GetProperty("function").GetProperty("parameters");
        Assert.Equal(new[] { "snapshot1_id", "snapshot2_id" },
            schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.DoesNotContain("snapshotId1", schema.GetRawText());

        var first = JsonSerializer.SerializeToElement(registry.Execute(take, new Dictionary<string, object>()))
            .GetProperty("snapshot_id").GetString()!;
        var second = JsonSerializer.SerializeToElement(registry.Execute(take, new Dictionary<string, object>()))
            .GetProperty("snapshot_id").GetString()!;

        using var compared = JsonDocument.Parse(JsonSerializer.Serialize(
            registry.Execute(tool, Args("snapshot1_id", first, "snapshot2_id", second))));
        Assert.False(compared.RootElement.TryGetProperty("error", out _), compared.RootElement.GetRawText());
        Assert.Equal(first, compared.RootElement.GetProperty("snapshot1").GetProperty("id").GetString());
        Assert.Equal(second, compared.RootElement.GetProperty("snapshot2").GetProperty("id").GetString());
    }

    [Fact]
    public void ExplicitNullCountsAsOmitted()
    {
        var registry = NewRegistry();

        var json = JsonSerializer.Deserialize<Dictionary<string, object>>("{\"path\":null,\"method\":\"GET\"}")!;

        Assert.Equal("path is required", Error(registry, "test_endpoint", json));
    }

    // A C# default always means optional, even when the ToolParam leaves Required at its default.
    [Fact]
    public void ParametersWithDefaultsAreNeverRequired()
    {
        var schemas = JsonSerializer.SerializeToElement(NewRegistry().AllSchemas()).EnumerateArray()
            .ToDictionary(s => s.GetProperty("function").GetProperty("name").GetString()!, s => s.GetProperty("function").GetProperty("parameters"));

        List<string> Required(string tool) => schemas[tool].GetProperty("required").EnumerateArray().Select(r => r.GetString()!).ToList();

        Assert.Empty(Required("get_recent_logs")); // limit, level
        Assert.Empty(Required("get_top_functions")); // limit, sort_by
        Assert.Empty(Required("get_leak_candidates")); // min_snapshots
        Assert.Empty(Required("get_environment_variables")); // prefix
        Assert.Equal(new[] { "keyword" }, Required("search_logs")); // limit has a default
    }

    // A required parameter that is also an optional-by-default ToolParam keeps its default.
    [Fact]
    public async Task ToolsWithOptionalParametersStillRunWithoutThem()
    {
        // No host is mapped, so the tools answer with their plain dependency messages.
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);

        foreach (var tool in new[] { "get_recent_logs", "get_top_functions", "get_leak_candidates", "get_environment_variables", "get_configuration_keys" })
        {
            var result = await Task.Run(() => registry.Execute(tool, new Dictionary<string, object>()));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
            var error = json.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
            Assert.True(error == null || !error.Contains("is required", StringComparison.Ordinal), $"{tool}: {error}");
        }
    }

    // The public static tool methods guard their own arguments too, for direct callers.
    [Fact]
    public async Task ToolBodiesRejectMissingArgumentsWhenCalledDirectly()
    {
        var batch = JsonSerializer.SerializeToElement(await EndpointTestingInspector.BatchTestEndpoints(" "));
        Assert.StartsWith("tests is required", batch.GetProperty("error").GetString());

        var flag = JsonSerializer.SerializeToElement(FeatureFlagInspector.EvaluateFlag(" "));
        Assert.StartsWith("flag key is required", flag.GetProperty("error").GetString());

        var snapshots = JsonSerializer.SerializeToElement(SnapshotInspector.CompareSnapshots(null!, "snap-001"));
        Assert.StartsWith("snapshot1_id and snapshot2_id are required", snapshots.GetProperty("error").GetString());

        var heaps = JsonSerializer.SerializeToElement(MemoryLeakInspector.CompareHeapSnapshots("heap-001", ""));
        Assert.StartsWith("snapshot1_id and snapshot2_id are required", heaps.GetProperty("error").GetString());
    }

    // Malformed entries fail individually instead of aborting the batch with a JsonException.
    [Fact]
    public async Task BatchTestEndpointsReportsMalformedEntriesPerTest()
    {
        var result = JsonSerializer.SerializeToElement(
            await EndpointTestingInspector.BatchTestEndpoints("[\"not-an-object\", {\"path\":\"no-leading-slash\"}, {\"path\":\"//evil/x\"}]"));

        Assert.Equal(3, result.GetProperty("total").GetInt32());
        Assert.Equal(0, result.GetProperty("passed").GetInt32());
        var results = result.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(0, results[0].GetProperty("index").GetInt32());
        Assert.Contains("must be an object", results[0].GetProperty("error").GetString());
        Assert.Contains("relative", results[1].GetProperty("error").GetString());
        Assert.Contains("relative", results[2].GetProperty("error").GetString());
    }

    private static Dictionary<string, object> Args(params string[] pairs)
    {
        var args = new Dictionary<string, object>();
        for (var i = 0; i < pairs.Length; i += 2) args[pairs[i]] = pairs[i + 1];
        return args;
    }
}

// The snapshot store is process-global: seed it only from this non-parallel collection.
[CollectionDefinition("SnapshotStore", DisableParallelization = true)]
public sealed class SnapshotStoreCollection
{
}

[Collection("SnapshotStore")]
public class SnapshotComparisonTests
{
    // compare_snapshots sorted its anonymous change objects dynamically, which throws
    // "Failed to compare two elements in the array" as soon as a numeric delta and a metric
    // that only exists in one snapshot (null delta) occur together.
    [Fact]
    public void CompareSnapshotsSortsMixedNumericAndNonNumericChanges()
    {
        var older = new RuntimeSnapshot("test-old", DateTimeOffset.UtcNow.AddSeconds(-1), new Dictionary<string, object>
        {
            ["process.thread_count"] = 10,
            ["only.before"] = 5,
        });
        var newer = new RuntimeSnapshot("test-new", DateTimeOffset.UtcNow, new Dictionary<string, object>
        {
            ["process.thread_count"] = 25,
            ["only.after"] = 7,
        });
        SnapshotInspector.StoreSnapshots(older, newer);

        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        var args = new Dictionary<string, object> { ["snapshot1_id"] = "test-old", ["snapshot2_id"] = "test-new" };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(registry.Execute("compare_snapshots", args)));

        Assert.False(json.RootElement.TryGetProperty("error", out _), json.RootElement.GetRawText());
        Assert.Equal(3, json.RootElement.GetProperty("changed_metrics").GetInt32());
        var changes = json.RootElement.GetProperty("changes").EnumerateArray().ToList();
        Assert.Equal("process.thread_count", changes[0].GetProperty("metric").GetString()); // largest |delta| first
        Assert.Equal(15, changes[0].GetProperty("delta").GetDouble());
        Assert.Equal(
            new[] { "only.after", "only.before" },
            changes.Skip(1).Select(c => c.GetProperty("metric").GetString()).OrderBy(m => m, StringComparer.Ordinal));
        Assert.All(changes.Skip(1), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("delta").ValueKind));
        Assert.All(changes.Skip(1), c => Assert.Equal("changed", c.GetProperty("direction").GetString()));
    }
}
