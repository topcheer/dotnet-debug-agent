using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_gc_stats` (docs/design/m8-rules.md): every common key with default arguments,
// the .NET platform keys under `dotnet`, and numbers that agree with the runtime.
[Collection("ContractTools")]
public class M8GcStatsTests
{
    private static readonly string[] Common = { "collection_count", "generation_counts", "pause_total_ms", "heap_size_bytes", "last_gc", "error" };
    private static readonly string[] Dotnet = { "gen0_collections", "gen1_collections", "gen2_collections", "max_generation", "generation_sizes", "fragmented_bytes", "pinned_object_count", "finalization_pending", "server_gc", "latency_mode", "pause_time_percentage", "total_allocated_bytes" };

    [Fact]
    public void get_gc_stats_returns_every_common_and_platform_key_with_default_arguments()
    {
        var result = ContractTool.Call("get_gc_stats");
        ContractTool.AssertKeys(result, Common);
        ContractTool.AssertKeys(result.GetProperty("dotnet"), Dotnet);

        Assert.Equal(JsonValueKind.Null, result.GetProperty("pause_total_ms").ValueKind); // .NET has no cumulative pause counter
        Assert.Equal(JsonValueKind.Null, result.GetProperty("last_gc").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
    }

    [Fact]
    public void get_gc_stats_counts_agree_with_the_runtime()
    {
        var result = ContractTool.Call("get_gc_stats");
        var generations = result.GetProperty("generation_counts");
        var sum = 0;
        for (var gen = 0; gen <= GC.MaxGeneration; gen++)
        {
            var expected = GC.CollectionCount(gen);
            Assert.Equal(expected, generations.GetProperty($"gen{gen}").GetInt32());
            Assert.Equal(expected, result.GetProperty("dotnet").GetProperty($"gen{gen}_collections").GetInt32());
            sum += expected;
        }
        Assert.Equal(sum, result.GetProperty("collection_count").GetInt32());
        Assert.True(result.GetProperty("heap_size_bytes").GetInt64() > 0);
        Assert.Equal(GC.MaxGeneration, result.GetProperty("dotnet").GetProperty("max_generation").GetInt32());
        Assert.True(result.GetProperty("dotnet").GetProperty("total_allocated_bytes").GetInt64() > 0);
    }
}
