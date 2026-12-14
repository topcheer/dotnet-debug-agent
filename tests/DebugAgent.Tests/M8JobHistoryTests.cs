using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_job_history`. IHostedService keeps no execution record, so the host registers its jobs
// and records each run; with nothing recorded the tool says so with every common key.
[Collection("MutatingFlag")]
public class M8JobHistoryTests : IDisposable
{
    public M8JobHistoryTests() { AgentContext.ResetForTests(); BackgroundServiceInspector.ResetForTests(); }
    public void Dispose() { BackgroundServiceInspector.ResetForTests(); AgentContext.ResetForTests(); }

    [Fact]
    public void get_job_history_with_nothing_recorded_returns_every_common_key()
    {
        var result = ContractTool.Call("get_job_history");
        ContractTool.AssertKeys(result, "job_count", "jobs", "available", "message");
        Assert.Equal(0, result.GetProperty("job_count").GetInt32());
        Assert.Empty(result.GetProperty("jobs").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("available").ValueKind);
        Assert.Contains("RecordJobExecution", result.GetProperty("message").GetString());
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "service_type", "state");
    }

    [Fact]
    public void get_job_history_reports_recorded_runs_newest_first()
    {
        BackgroundServiceInspector.RegisterJob("cleanup");
        BackgroundServiceInspector.RecordJobExecution("cleanup", TimeSpan.FromMilliseconds(120), true, startedAt: new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        BackgroundServiceInspector.RecordJobExecution("cleanup", TimeSpan.FromMilliseconds(180), false, "boom", new DateTimeOffset(2026, 12, 14, 10, 5, 0, TimeSpan.Zero));
        BackgroundServiceInspector.RecordJobExecution("cleanup", TimeSpan.FromMilliseconds(300), true, startedAt: new DateTimeOffset(2026, 12, 14, 10, 10, 0, TimeSpan.Zero));
        BackgroundServiceInspector.RecordJobExecution("reports", TimeSpan.FromSeconds(2), true);

        var result = ContractTool.Call("get_job_history");
        Assert.Equal(2, result.GetProperty("job_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
        var jobs = result.GetProperty("jobs").EnumerateArray().ToDictionary(j => j.GetProperty("job_name").GetString()!);

        var cleanup = jobs["cleanup"];
        ContractTool.AssertKeys(cleanup, "job_name", "total_runs", "successful", "failed", "avg_duration_ms", "last_run", "last_status", "last_error", "history", "service_type", "state");
        Assert.Equal(3, cleanup.GetProperty("total_runs").GetInt32());
        Assert.Equal(2, cleanup.GetProperty("successful").GetInt32());
        Assert.Equal(1, cleanup.GetProperty("failed").GetInt32());
        Assert.Equal(200.0, cleanup.GetProperty("avg_duration_ms").GetDouble());
        Assert.Equal("2026-12-14T10:10:00.000+00:00", cleanup.GetProperty("last_run").GetString());
        Assert.Equal("success", cleanup.GetProperty("last_status").GetString());
        Assert.Equal(JsonValueKind.Null, cleanup.GetProperty("last_error").ValueKind);
        var history = cleanup.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(3, history.Count);
        Assert.Equal("2026-12-14T10:10:00.000+00:00", history[0].GetProperty("started_at").GetString());
        Assert.Equal("failed", history[1].GetProperty("status").GetString());
        Assert.Equal("boom", history[1].GetProperty("error").GetString());
        Assert.Equal(180.0, history[1].GetProperty("duration_ms").GetDouble());

        var reports = jobs["reports"];
        Assert.Equal(1, reports.GetProperty("total_runs").GetInt32());
        Assert.Equal(JsonValueKind.Null, reports.GetProperty("last_error").ValueKind);
    }

    [Fact]
    public void get_job_history_limits_entries_and_lists_registered_jobs_without_runs()
    {
        BackgroundServiceInspector.RegisterJob("idle");
        for (var i = 0; i < 600; i++) BackgroundServiceInspector.RecordJobExecution("busy", TimeSpan.FromMilliseconds(1), true);

        var all = ContractTool.Call("get_job_history");
        var busy = all.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("job_name").GetString() == "busy");
        Assert.Equal(600, busy.GetProperty("total_runs").GetInt32());
        Assert.Equal(50, busy.GetProperty("history").GetArrayLength());       // default limit
        var idle = all.GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("job_name").GetString() == "idle");
        Assert.Equal(0, idle.GetProperty("total_runs").GetInt32());
        Assert.Empty(idle.GetProperty("history").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, idle.GetProperty("avg_duration_ms").ValueKind);

        // The tool's own bound (the contract's 500) is visible before the budget; through the engine path
        // the M6 budget then trims the long history array to its first 20 entries.
        var limited = ContractTool.CallRaw("get_job_history", new() { ["job_name"] = "busy", ["limit"] = 1000 });
        Assert.Equal(500, limited.GetProperty("jobs")[0].GetProperty("history").GetArrayLength());
        Assert.Equal(1, limited.GetProperty("job_count").GetInt32());
        var budgeted = ContractTool.Call("get_job_history", new() { ["job_name"] = "busy", ["limit"] = 1000 });
        var trimmed = budgeted.GetProperty("jobs")[0];
        Assert.Equal(20, trimmed.GetProperty("history").GetArrayLength());
        Assert.Equal(480, trimmed.GetProperty("history_truncated").GetInt32());   // of the 500 the tool kept
        Assert.Equal(600, trimmed.GetProperty("total_runs").GetInt32());
    }

    [Fact]
    public void get_job_history_names_the_registered_jobs_for_an_unknown_name()
    {
        BackgroundServiceInspector.RegisterJob("cleanup");
        var result = ContractTool.Call("get_job_history", new() { ["job_name"] = "nope" });
        ContractTool.AssertKeys(result, "job_count", "jobs", "available", "message");
        Assert.Equal("No job named 'nope'", result.GetProperty("error").GetString());
        Assert.Equal(new[] { "cleanup" }, result.GetProperty("available").EnumerateArray().Select(a => a.GetString()).ToArray());
    }
}
