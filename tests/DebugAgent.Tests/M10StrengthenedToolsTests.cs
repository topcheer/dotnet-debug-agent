using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M10-D1: the six tools the other ports answer and .NET answered only in pieces or not at all. Every new key
// is asserted; a key the platform cannot give is asserted null together with the reason that is reported.
[Collection("MutatingFlag")]
public class M10StrengthenedToolsTests
{
    // ── get_system_info ───────────────────────────────────────────────────────────────

    [Fact]
    public void get_system_info_answers_host_os_cpu_memory_and_load_with_the_reason_for_every_missing_figure()
    {
        var result = ContractTool.Call("get_system_info");

        ContractTool.AssertKeys(result, "hostname", "os", "arch", "cpu_count", "cpu_model", "total_memory_gb", "free_memory_gb",
            "load_average", "system_uptime", "process_uptime_seconds", "message", "dotnet");
        Assert.False(string.IsNullOrEmpty(result.GetProperty("hostname").GetString()));
        Assert.Equal(Environment.ProcessorCount, result.GetProperty("cpu_count").GetInt32());
        Assert.True(result.GetProperty("process_uptime_seconds").GetInt64() >= 0);
        var dotnet = result.GetProperty("dotnet");
        ContractTool.AssertKeys(dotnet, "runtime_version", "framework_description", "os_description", "processor_count", "memory_source", "load_average_source", "uptime_source", "note");

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(JsonValueKind.Null, result.GetProperty("load_average").ValueKind);
            Assert.Contains("load average", dotnet.GetProperty("note").GetString());
        }
        else
        {
            // getloadavg on macOS and Linux: one, five and fifteen minutes.
            Assert.Equal(3, result.GetProperty("load_average").GetArrayLength());
            Assert.True(result.GetProperty("load_average")[0].GetDouble() >= 0);
            Assert.True(result.GetProperty("total_memory_gb").GetDouble() > 0);
            Assert.Equal(OperatingSystem.IsLinux() ? "procfs:/proc/meminfo" : "sysctl:hw.memsize", dotnet.GetProperty("memory_source").GetString());
        }
        if (OperatingSystem.IsMacOS())
        {
            // The BCL exposes no free-memory figure on macOS: null, and the note says so.
            Assert.Equal(JsonValueKind.Null, result.GetProperty("free_memory_gb").ValueKind);
            Assert.Contains("free_memory_gb", dotnet.GetProperty("note").GetString());
        }
    }

    // ── get_metric_value ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task get_metric_value_reads_a_flight_recorder_metric_by_name()
    {
        MetricHistory.ResetForTests();
        MetricHistory.Record(new MetricSample { Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), RssBytes = 123 * 1024 * 1024, ThreadCount = 17 });

        var result = ContractTool.Call("get_metric_value", new() { ["metric_name"] = "rss_bytes" });

        ContractTool.AssertKeys(result, "metric_name", "found", "matches", "available_metrics", "message", "error", "dotnet");
        Assert.True(result.GetProperty("found").GetBoolean());
        var match = Assert.Single(result.GetProperty("matches").EnumerateArray());
        ContractTool.AssertKeys(match, "name", "source", "type", "unit", "value", "sampled_at", "description");
        Assert.Equal("flight_recorder", match.GetProperty("source").GetString());
        Assert.Equal("gauge", match.GetProperty("type").GetString());
        Assert.Equal("bytes", match.GetProperty("unit").GetString());
        Assert.Equal(123 * 1024 * 1024, match.GetProperty("value").GetDouble());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("available_metrics").ValueKind);
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "sources_searched", "flight_recorder_sample_count", "instrument_count", "event_counter_count", "match_count");
        Assert.Equal(1, result.GetProperty("dotnet").GetProperty("match_count").GetInt32());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task get_metric_value_reads_a_diagnostics_metrics_instrument_and_lists_every_name_when_not_found()
    {
        MetricHistory.ResetForTests();
        using var meter = new Meter("M10.Test");
        var counter = meter.CreateCounter<long>("m10_requests_total", "requests", "requests counted by the test");
        // The listener only sees measurements made while it runs, so the test keeps counting during the call.
        using var stop = new CancellationTokenSource();
        var recording = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                counter.Add(1);
                await Task.Delay(20);
            }
        });

        var found = ContractTool.Call("get_metric_value", new() { ["metric_name"] = "M10_REQUESTS_TOTAL" }); // case-insensitive like the other ports' lookups
        stop.Cancel();
        await recording;
        Assert.True(found.GetProperty("found").GetBoolean());
        var match = Assert.Single(found.GetProperty("matches").EnumerateArray());
        ContractTool.AssertKeys(match, "name", "source", "type", "unit", "value", "meter_name", "measurement_count", "description");
        Assert.Equal("meter", match.GetProperty("source").GetString());
        Assert.Equal("Counter`1", match.GetProperty("type").GetString());
        Assert.Equal(1, match.GetProperty("value").GetInt64());
        Assert.True(match.GetProperty("measurement_count").GetInt32() >= 1);
        Assert.Equal("M10.Test", match.GetProperty("meter_name").GetString());

        var missing = ContractTool.Call("get_metric_value", new() { ["metric_name"] = "no_such_metric" });
        ContractTool.AssertKeys(missing, "metric_name", "found", "matches", "available_metrics", "message", "error", "dotnet");
        Assert.False(missing.GetProperty("found").GetBoolean());
        Assert.Empty(missing.GetProperty("matches").EnumerateArray());
        var available = missing.GetProperty("available_metrics").EnumerateArray().Select(m => m.GetString()).ToList();
        Assert.Contains("rss_bytes", available);
        Assert.Contains("m10_requests_total", available);
        Assert.Contains("No metric named 'no_such_metric'", missing.GetProperty("message").GetString());

        var empty = ContractTool.Call("get_metric_value", new() { ["metric_name"] = "   " });
        Assert.False(empty.GetProperty("found").GetBoolean());
        Assert.Contains("required", empty.GetProperty("message").GetString());
        await Task.CompletedTask;
    }

    // ── get_migration_history ─────────────────────────────────────────────────────────

    [Fact]
    public void get_migration_history_without_ef_core_answers_every_key_and_says_so()
    {
        var result = ContractTool.Call("get_migration_history");

        ContractTool.AssertKeys(result, "configured", "current", "count", "history", "contexts", "message", "error", "dotnet");
        Assert.False(result.GetProperty("configured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("current").ValueKind);
        Assert.Equal(0, result.GetProperty("count").GetInt32());
        Assert.Empty(result.GetProperty("history").EnumerateArray());
        // The test process has no EF Core; whether a host is set depends on the other tests, so the message is
        // one of the three honest ones.
        var message = result.GetProperty("message").GetString() ?? "";
        Assert.True(new[] { "EF Core not loaded", "Service provider not available", "No DbContext registered" }.Any(message.Contains), message);
        Assert.Contains("migration IDs", result.GetProperty("dotnet").GetProperty("note").GetString());
    }

    [Fact]
    public void get_migration_history_lists_applied_ids_in_order_with_null_time_and_duration_and_the_reason()
    {
        var result = JsonSerializer.SerializeToElement(EfCoreInspector.BuildMigrationHistory(
        [
            ("OrdersContext", ["20240101000000_Init", "20240201000000_AddOrders"], null),
            ("AuditContext", [], "migration query timed out after 10s"),
        ], efLoaded: true, servicesAvailable: true, disposed: false));

        Assert.True(result.GetProperty("configured").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("current").ValueKind);
        Assert.Equal(2, result.GetProperty("count").GetInt32());
        var history = result.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal("20240101000000_Init", history[0].GetProperty("version").GetString());
        Assert.Equal("20240201000000_AddOrders", history[1].GetProperty("version").GetString());
        foreach (var entry in history)
        {
            Assert.Equal("OrdersContext", entry.GetProperty("context").GetString());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("applied_at").ValueKind);
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("duration").ValueKind);
        }
        var contexts = result.GetProperty("contexts").EnumerateArray().ToList();
        Assert.Equal(2, contexts[0].GetProperty("applied_count").GetInt32());
        Assert.Equal("20240201000000_AddOrders", contexts[0].GetProperty("last_applied").GetString());
        Assert.Equal("migration query timed out after 10s", contexts[1].GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
        Assert.Equal("__EFMigrationsHistory", result.GetProperty("dotnet").GetProperty("history_table").GetString());
        Assert.Contains("applied_at and duration are not stored", result.GetProperty("dotnet").GetProperty("note").GetString());
    }

    // ── get_pool_details ──────────────────────────────────────────────────────────────

    [Fact]
    public void get_pool_details_answers_size_in_use_idle_waiting_and_wait_figures_per_registered_pool()
    {
        ConnectionPoolInspector.ResetForTests();
        try
        {
            ConnectionPoolInspector.RegisterPool("orders", "Npgsql", () => new ConnectionPoolSnapshot(Total: 20, Idle: 6, Active: 14, Waiting: 3, Max: 100, WaitCount: 11, TimeoutCount: 1));
            ConnectionPoolInspector.RegisterPool("reporting", "SqlClient");
            foreach (var wait in new[] { 2.0, 4.0, 6.0 }) ConnectionPoolInspector.RecordAcquire("orders", wait);
            ConnectionPoolInspector.RecordAcquire("reporting", 1.0, timedOut: true);
            ConnectionPoolInspector.RecordCheckout("reporting", "c1");
            ConnectionPoolInspector.RecordCheckout("reporting", "c2");
            ConnectionPoolInspector.RecordReturn("reporting", "c1");

            var result = ContractTool.Call("get_pool_details");

            ContractTool.AssertKeys(result, "count", "pools", "message", "error", "dotnet");
            Assert.Equal(2, result.GetProperty("count").GetInt32());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            var pools = result.GetProperty("pools").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
            var orders = pools["orders"];
            ContractTool.AssertKeys(orders, "name", "provider", "max_open_connections", "open_connections", "in_use", "idle", "waiting", "wait_count", "wait_duration_ms",
                "avg_wait_ms", "p95_wait_ms", "max_wait_ms", "timeout_count", "max_idle_closed", "max_lifetime_closed", "utilization_pct", "idle_pct", "sample_count",
                "checkouts_in_use", "message");
            Assert.Equal("Npgsql", orders.GetProperty("provider").GetString());
            Assert.Equal(100, orders.GetProperty("max_open_connections").GetInt32());
            Assert.Equal(20, orders.GetProperty("open_connections").GetInt32());
            Assert.Equal(14, orders.GetProperty("in_use").GetInt32());
            Assert.Equal(6, orders.GetProperty("idle").GetInt32());
            Assert.Equal(3, orders.GetProperty("waiting").GetInt32());
            Assert.Equal(11, orders.GetProperty("wait_count").GetInt32());
            Assert.Equal(12.0, orders.GetProperty("wait_duration_ms").GetDouble());
            Assert.Equal(4.0, orders.GetProperty("avg_wait_ms").GetDouble());
            Assert.Equal(6.0, orders.GetProperty("max_wait_ms").GetDouble());
            Assert.Equal(JsonValueKind.Null, orders.GetProperty("p95_wait_ms").ValueKind); // fewer than 20 samples
            Assert.Equal(1, orders.GetProperty("timeout_count").GetInt32());
            Assert.Equal(JsonValueKind.Null, orders.GetProperty("max_idle_closed").ValueKind);
            Assert.Equal(JsonValueKind.Null, orders.GetProperty("max_lifetime_closed").ValueKind);
            Assert.Equal(14.0, orders.GetProperty("utilization_pct").GetDouble());
            Assert.Equal(6.0, orders.GetProperty("idle_pct").GetDouble());

            // Without a snapshot the in-use count is the checkouts not yet returned, and the wait figures come from RecordAcquire.
            var reporting = pools["reporting"];
            Assert.Equal(JsonValueKind.Null, reporting.GetProperty("max_open_connections").ValueKind);
            Assert.Equal(JsonValueKind.Null, reporting.GetProperty("open_connections").ValueKind);
            Assert.Equal(1, reporting.GetProperty("in_use").GetInt32());
            Assert.Equal("RecordCheckout", reporting.GetProperty("in_use_source").GetString());
            Assert.Equal(1, reporting.GetProperty("checkouts_in_use").GetInt32());
            Assert.Equal(JsonValueKind.Null, reporting.GetProperty("idle").ValueKind);
            Assert.Equal(1, reporting.GetProperty("wait_count").GetInt32());
            Assert.Equal(1, reporting.GetProperty("timeout_count").GetInt32());
            Assert.Equal(JsonValueKind.Null, reporting.GetProperty("utilization_pct").ValueKind);

            var dotnet = result.GetProperty("dotnet");
            Assert.Equal(2, dotnet.GetProperty("registered_pool_count").GetInt32());
            Assert.Equal(1, dotnet.GetProperty("pools_with_snapshot").GetInt32());
            Assert.Equal(1, dotnet.GetProperty("pools_with_timed_acquisitions").GetInt32()); // the timed-out acquisition is not a wait sample
            Assert.Contains("exposes no pool counters", dotnet.GetProperty("note").GetString());
        }
        finally
        {
            ConnectionPoolInspector.ResetForTests();
        }
    }

    [Fact]
    public void get_pool_details_without_a_registered_pool_says_how_to_register_one()
    {
        ConnectionPoolInspector.ResetForTests();
        try
        {
            var result = ContractTool.Call("get_pool_details");
            Assert.Equal(0, result.GetProperty("count").GetInt32());
            Assert.Empty(result.GetProperty("pools").EnumerateArray());
            Assert.Contains("RegisterPool", result.GetProperty("message").GetString());

            ConnectionPoolInspector.RegisterPool("orders", "Npgsql");
            var unknown = ContractTool.Call("get_pool_details", new() { ["pool_name"] = "nope" });
            Assert.Equal("No pool named 'nope'", unknown.GetProperty("error").GetString());
            Assert.Equal(new[] { "orders" }, unknown.GetProperty("available").EnumerateArray().Select(n => n.GetString()).ToArray());
        }
        finally
        {
            ConnectionPoolInspector.ResetForTests();
        }
    }

    // ── get_error_patterns ────────────────────────────────────────────────────────────

    [Fact]
    public void get_error_patterns_groups_errors_by_normalized_message_with_first_and_last_seen()
    {
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        ErrorTracker.RecordError(new InvalidOperationException("Order 42 not found"), "/orders/42");
        ErrorTracker.RecordError(new InvalidOperationException("Order 4242 not found"), "/orders/4242");
        ErrorTracker.RecordError(new KeyNotFoundException("Order 42 not found"), "/orders/42");
        ErrorTracker.RecordError(new InvalidOperationException("Connection 'server=prod' timed out after 30 seconds"), "/api/save");

        var result = ContractTool.Call("get_error_patterns");

        ContractTool.AssertKeys(result, "total_errors", "in_buffer", "total_patterns", "pattern_count", "patterns", "message", "dotnet");
        Assert.Equal(result.GetProperty("total_patterns").GetInt32(), result.GetProperty("pattern_count").GetInt32());
        var patterns = result.GetProperty("patterns").EnumerateArray().ToList();
        Assert.Equal(result.GetProperty("total_patterns").GetInt32(), patterns.Count);

        var orderPattern = Assert.Single(patterns, p => p.GetProperty("type").GetString() == "InvalidOperationException" && p.GetProperty("pattern").GetString() == "Order {n} not found");
        ContractTool.AssertKeys(orderPattern, "pattern", "type", "error_name", "signature", "count", "first_seen", "last_seen", "example", "sources", "sample_stack");
        Assert.Equal(2, orderPattern.GetProperty("count").GetInt32());
        Assert.Equal("InvalidOperationException", orderPattern.GetProperty("error_name").GetString());
        Assert.Equal("Order 42 not found", orderPattern.GetProperty("example").GetString());
        Assert.Equal(new[] { "/orders/42", "/orders/4242" }, orderPattern.GetProperty("sources").EnumerateArray().Select(s => s.GetString()).ToArray());
        Assert.True(DateTimeOffset.Parse(orderPattern.GetProperty("first_seen").GetString()!) <= DateTimeOffset.Parse(orderPattern.GetProperty("last_seen").GetString()!));
        Assert.True(DateTimeOffset.Parse(orderPattern.GetProperty("first_seen").GetString()!) >= t0);

        var quoted = Assert.Single(patterns, p => p.GetProperty("pattern").GetString() == "Connection {str} timed out after {n} seconds");
        Assert.Equal(1, quoted.GetProperty("count").GetInt32());
        // A different exception type is a different pattern even with the same words.
        Assert.Single(patterns, p => p.GetProperty("type").GetString() == "KeyNotFoundException");
        Assert.True(patterns[0].GetProperty("count").GetInt32() >= patterns[^1].GetProperty("count").GetInt32());
        Assert.Contains("first_last_seen_from", result.GetProperty("dotnet").EnumerateObject().Select(p => p.Name));
    }

    [Theory]
    [InlineData("Order 42 not found", "Order {n} not found")]
    [InlineData("user 3f2a9c1d-8e7b-4c2a-9f1e-7d6b5a4c3e2f missing", "user {guid} missing")]
    [InlineData("token a1b2c3d4e5f6 rejected", "token {hex} rejected")]
    [InlineData("cannot open '/var/log/app/error.log'", "cannot open {str}")]
    [InlineData("failed reading /etc/app/config.json:12", "failed reading {path}:{n}")]
    [InlineData("retry   3\n times", "retry {n} times")]
    [InlineData("nothing variable here", "nothing variable here")]
    public void normalize_message_replaces_ids_numbers_quoted_values_and_paths(string message, string expected)
        => Assert.Equal(expected, ErrorTrackingInspector.NormalizeMessage(message));

    // ── get_scheduled_jobs ────────────────────────────────────────────────────────────

    [Fact]
    public void get_scheduled_jobs_lists_registered_jobs_with_schedule_next_run_and_last_run()
    {
        BackgroundServiceInspector.ResetForTests();
        try
        {
            var next = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
            BackgroundServiceInspector.RegisterScheduledJob("OrderCleanupService", "every 60 s", () => next);
            BackgroundServiceInspector.RegisterScheduledJob("NightlyReport", "0 2 * * *");
            BackgroundServiceInspector.RecordJobExecution("OrderCleanupService", TimeSpan.FromMilliseconds(120), success: true, startedAt: DateTimeOffset.UtcNow.AddSeconds(-60));
            BackgroundServiceInspector.RecordJobExecution("OrderCleanupService", TimeSpan.FromMilliseconds(80), success: false, error: "db down");

            var result = ContractTool.Call("get_scheduled_jobs");

            ContractTool.AssertKeys(result, "count", "job_count", "jobs", "message", "dotnet");
            Assert.Equal(2, result.GetProperty("count").GetInt32());
            Assert.Equal(2, result.GetProperty("job_count").GetInt32());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            var jobs = result.GetProperty("jobs").EnumerateArray().ToDictionary(j => j.GetProperty("name").GetString()!);

            var cleanup = jobs["OrderCleanupService"];
            ContractTool.AssertKeys(cleanup, "name", "schedule", "next_run", "next_run_in_seconds", "next_run_note", "last_run", "last_status", "last_error", "last_duration_ms",
                "runs", "successful", "failed", "status", "registered_at", "service_type");
            Assert.Equal("every 60 s", cleanup.GetProperty("schedule").GetString());
            Assert.Equal("2026-12-31T12:00:00.000+00:00", cleanup.GetProperty("next_run").GetString());
            Assert.Equal(JsonValueKind.Null, cleanup.GetProperty("next_run_note").ValueKind);
            Assert.Equal("failed", cleanup.GetProperty("last_status").GetString());
            Assert.Equal("db down", cleanup.GetProperty("last_error").GetString());
            Assert.Equal(80.0, cleanup.GetProperty("last_duration_ms").GetDouble());
            Assert.Equal(2, cleanup.GetProperty("runs").GetInt32());
            Assert.Equal(1, cleanup.GetProperty("successful").GetInt32());
            Assert.Equal(1, cleanup.GetProperty("failed").GetInt32());
            Assert.Equal("failed", cleanup.GetProperty("status").GetString());

            var nightly = jobs["NightlyReport"];
            Assert.Equal(JsonValueKind.Null, nightly.GetProperty("next_run").ValueKind);
            Assert.Contains("RegisterScheduledJob", nightly.GetProperty("next_run_note").GetString());
            Assert.Equal("never_run", nightly.GetProperty("status").GetString());
            Assert.Equal(0, nightly.GetProperty("runs").GetInt32());

            // The scheduled job is also known to get_job_history.
            var history = ContractTool.Call("get_job_history", new() { ["job_name"] = "OrderCleanupService" });
            Assert.Equal(1, history.GetProperty("job_count").GetInt32());
        }
        finally
        {
            BackgroundServiceInspector.ResetForTests();
        }
    }

    [Fact]
    public void get_scheduled_jobs_without_a_registered_job_points_at_the_hosted_services()
    {
        BackgroundServiceInspector.ResetForTests();
        try
        {
            var result = ContractTool.Call("get_scheduled_jobs");
            Assert.Equal(0, result.GetProperty("count").GetInt32());
            Assert.Empty(result.GetProperty("jobs").EnumerateArray());
            Assert.Contains("RegisterScheduledJob", result.GetProperty("message").GetString());
            Assert.Contains("RegisterScheduledJob", result.GetProperty("dotnet").GetProperty("schedule_source").GetString());
        }
        finally
        {
            BackgroundServiceInspector.ResetForTests();
        }
    }

    [Fact]
    public void unregistering_a_scheduled_job_removes_it_and_its_runs()
    {
        BackgroundServiceInspector.ResetForTests();
        try
        {
            BackgroundServiceInspector.RegisterScheduledJob("temp", "every 5 s");
            BackgroundServiceInspector.RecordJobExecution("temp", TimeSpan.FromMilliseconds(1), true);
            BackgroundServiceInspector.UnregisterScheduledJob("temp");
            Assert.Equal(0, ContractTool.Call("get_scheduled_jobs").GetProperty("count").GetInt32());
            Assert.Equal(0, ContractTool.Call("get_job_history", new() { ["job_name"] = "temp" }).GetProperty("job_count").GetInt32());
        }
        finally
        {
            BackgroundServiceInspector.ResetForTests();
        }
    }
}
