using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Regression tests for M5 (tool timeouts, bounded execution, timeout-wins semantics,
// in-tool I/O caps, parameter clamping, health-check non-execution, GC cooldown,
// and concurrent read-only / serial mutating execution through engine and middleware).
[Collection("MutatingFlag")]
public class M5TimeoutAndConcurrencyTests
{
    private static JsonElement Execute(string tool, Dictionary<string, object>? args = null)
    {
        var registry = GlobalRegistry.Instance;
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        return JsonSerializer.SerializeToElement(
            registry.Execute(tool, args ?? new Dictionary<string, object>()));
    }

    private static JsonElement ExecuteRaw(string tool, string jsonArgs) =>
        Execute(tool, JsonSerializer.Deserialize<Dictionary<string, object>>(jsonArgs) ?? new Dictionary<string, object>());

    private static string? ErrorOf(object result)
    {
        var el = JsonSerializer.SerializeToElement(result);
        return el.ValueKind == JsonValueKind.Object && el.TryGetProperty("error", out var e) ? e.GetString() : null;
    }

    // ── 1 & 2. Registry timeout backstop, CancellationToken & timeout-wins semantics ──

    [Fact]
    public async Task TimeoutBackstop_SlowToolRespectingToken_ReturnsExactTimeoutError()
    {
        var reg = new ToolRegistry { DefaultTimeoutOverride = TimeSpan.FromMilliseconds(80) };
        var sawCancel = false;
        reg.Register(new ToolDefinition
        {
            Name = "slow_cancellable",
            Description = "waits until cancelled",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { sawCancel = true; throw; }
                return new { ok = true };
            },
        });

        var sw = Stopwatch.StartNew();
        var result = await reg.ExecuteAsync("slow_cancellable", new Dictionary<string, object>());
        sw.Stop();

        Assert.Equal("tool 'slow_cancellable' timed out after 0.08 seconds", ErrorOf(result));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected fast timeout, took {sw.ElapsedMilliseconds}ms");
        // Wait briefly for worker cleanup and verify slot returned to 0.
        await SpinWaitUntilAsync(() => reg.InFlightCount == 0 && sawCancel, 1000);
        Assert.True(sawCancel, "CancellationToken was not propagated to the tool");
        Assert.Equal(0, reg.InFlightCount);
    }

    [Fact]
    public async Task TimeoutBackstop_ToolThrowsOnCancel_AlwaysReturnsExactTimeoutError()
    {
        var reg = new ToolRegistry { DefaultTimeoutOverride = TimeSpan.FromMilliseconds(40) };
        reg.Register(new ToolDefinition
        {
            Name = "throw_oce_on_cancel",
            Description = "throws OperationCanceledException when cancelled",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                return new { ok = true };
            },
        });
        reg.Register(new ToolDefinition
        {
            Name = "throw_other_on_cancel",
            Description = "throws InvalidOperationException when cancelled",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw new InvalidOperationException("custom abort error"); }
                return new { ok = true };
            },
        });

        // Run repeatedly to ensure no race between deadline timer and worker exception path.
        for (var i = 0; i < 20; i++)
        {
            var r1 = await reg.ExecuteAsync("throw_oce_on_cancel", new Dictionary<string, object>());
            Assert.Equal("tool 'throw_oce_on_cancel' timed out after 0.04 seconds", ErrorOf(r1));

            var r2 = await reg.ExecuteAsync("throw_other_on_cancel", new Dictionary<string, object>());
            Assert.Equal("tool 'throw_other_on_cancel' timed out after 0.04 seconds", ErrorOf(r2));
        }
    }

    [Fact]
    public async Task TimeoutBackstop_ToolReturnsNormallyOnCancel_AlwaysReturnsExactTimeoutError()
    {
        var reg = new ToolRegistry { DefaultTimeoutOverride = TimeSpan.FromMilliseconds(40) };
        reg.Register(new ToolDefinition
        {
            Name = "return_on_cancel",
            Description = "catches cancellation and returns normally",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new { cancelled = true }; }
                return new { ok = true };
            },
        });

        for (var i = 0; i < 20; i++)
        {
            var r = await reg.ExecuteAsync("return_on_cancel", new Dictionary<string, object>());
            Assert.Equal("tool 'return_on_cancel' timed out after 0.04 seconds", ErrorOf(r));
        }
    }

    [Fact]
    public async Task TimeoutBackstop_CallerCancellationBeforeDeadline_PreservesToolResultOrError()
    {
        var reg = new ToolRegistry { DefaultTimeoutOverride = TimeSpan.FromSeconds(10) };
        reg.Register(new ToolDefinition
        {
            Name = "return_on_caller_cancel",
            Description = "returns cancelled marker on caller cancel",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new { cancelled_by_caller = true }; }
                return new { ok = true };
            },
        });
        reg.Register(new ToolDefinition
        {
            Name = "throw_on_caller_cancel",
            Description = "throws custom message on caller cancel",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw new InvalidOperationException("client disconnected"); }
                return new { ok = true };
            },
        });

        using var cts1 = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        var r1 = JsonSerializer.SerializeToElement(
            await reg.ExecuteAsync("return_on_caller_cancel", new Dictionary<string, object>(), cts1.Token));
        Assert.False(r1.TryGetProperty("error", out _), $"Caller cancellation must not report timeout: {r1}");
        Assert.True(r1.GetProperty("cancelled_by_caller").GetBoolean());

        using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        var r2 = await reg.ExecuteAsync("throw_on_caller_cancel", new Dictionary<string, object>(), cts2.Token);
        Assert.Equal("client disconnected", ErrorOf(r2));
    }

    [Fact]
    public async Task TimeoutBackstop_UncancellableHungTools_AreBoundedWithoutThreadOrTaskGrowth()
    {
        var reg = new ToolRegistry
        {
            DefaultTimeoutOverride = TimeSpan.FromMilliseconds(50),
            MaxInFlight = 8,
        };
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unobservedFaults = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> faultHandler = (_, e) =>
        {
            Interlocked.Increment(ref unobservedFaults);
            e.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += faultHandler;

        reg.Register(new ToolDefinition
        {
            Name = "hung_uncancellable",
            Description = "ignores cancellation until gate is released",
            IsAsync = true,
            AsyncFunc = async (_, _) =>
            {
                await releaseGate.Task.ConfigureAwait(false);
                throw new InvalidOperationException("late fault after timeout");
            },
        });

        var threadsBefore = Process.GetCurrentProcess().Threads.Count;
        try
        {
            var tasks = Enumerable.Range(0, 24)
                .Select(_ => reg.ExecuteAsync("hung_uncancellable", new Dictionary<string, object>()))
                .ToArray();
            var results = await Task.WhenAll(tasks);

            var timedOut = results.Count(r => ErrorOf(r) == "tool 'hung_uncancellable' timed out after 0.05 seconds");
            var rejected = results.Count(r => (ErrorOf(r) ?? "").Contains("rejected: too many tools already running"));

            Assert.Equal(8, timedOut);
            Assert.Equal(16, rejected);
            Assert.True(reg.InFlightCount <= 8, $"In-flight exceeded cap: {reg.InFlightCount}");

            var threadsAfter = Process.GetCurrentProcess().Threads.Count;
            Assert.True(threadsAfter - threadsBefore < 16,
                $"Thread count grew unexpectedly: before={threadsBefore}, after={threadsAfter}");
        }
        finally
        {
            releaseGate.TrySetResult();
            await SpinWaitUntilAsync(() => reg.InFlightCount == 0, 2000);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            TaskScheduler.UnobservedTaskException -= faultHandler;
        }

        Assert.Equal(0, reg.InFlightCount);
        Assert.Equal(0, Volatile.Read(ref unobservedFaults));
    }

    [Fact]
    public async Task TimeoutBackstop_SyncStuckBurst_NeverQueuesAcceptedHealthyToolsAndRecoversInOneStuckDuration()
    {
        // Use a bound larger than ProcessorCount (or at least 16) so a ThreadPool-queued
        // implementation would starve and queue accepted calls behind stuck ones.
        var bound = Math.Max(16, Environment.ProcessorCount + 6);
        const int stuckMs = 500;
        var reg = new ToolRegistry
        {
            DefaultTimeoutOverride = TimeSpan.FromMilliseconds(120),
            MaxInFlight = bound,
        };

        var startedCount = 0;
        reg.Register(new ToolDefinition
        {
            Name = "sync_stuck",
            Description = "synchronously blocks ignoring cancellation",
            IsAsync = false,
            Func = _ =>
            {
                Interlocked.Increment(ref startedCount);
                Thread.Sleep(stuckMs);
                return new { stuck = true };
            },
        });
        reg.Register(new ToolDefinition
        {
            Name = "sync_trivial",
            Description = "fast synchronous tool",
            IsAsync = false,
            Func = _ => new { ok = true },
        });

        // Warm-up with 1 trivial call (far fewer live workers than the bound).
        var warm = JsonSerializer.SerializeToElement(await reg.ExecuteAsync("sync_trivial", new Dictionary<string, object>()));
        Assert.True(warm.GetProperty("ok").GetBoolean());

        // Part A: (bound - 1) sync stuck calls + 1 healthy trivial call into the last slot.
        // The accepted healthy tool must start immediately and succeed well before its 120ms deadline
        // (never timing out from queue wait behind stuck calls).
        var partATasks = Enumerable.Range(0, bound - 1)
            .Select(_ => reg.ExecuteAsync("sync_stuck", new Dictionary<string, object>()))
            .ToArray();

        // Give the stuck calls a brief moment to enter execution, then issue the healthy tool.
        await SpinWaitUntilAsync(() => Volatile.Read(ref startedCount) >= bound - 1, 500);
        Assert.Equal(bound - 1, Volatile.Read(ref startedCount));

        var healthySw = Stopwatch.StartNew();
        var healthyResult = JsonSerializer.SerializeToElement(await reg.ExecuteAsync("sync_trivial", new Dictionary<string, object>()));
        healthySw.Stop();
        Assert.False(healthyResult.TryGetProperty("error", out _), $"Accepted healthy tool must not time out in a queue: {healthyResult}");
        Assert.True(healthyResult.GetProperty("ok").GetBoolean());
        Assert.True(healthySw.ElapsedMilliseconds < 120, $"Healthy tool waited in queue: {healthySw.ElapsedMilliseconds}ms");

        await Task.WhenAll(partATasks);
        await SpinWaitUntilAsync(() => reg.InFlightCount == 0, stuckMs + 1000);
        Assert.Equal(0, reg.InFlightCount);

        // Part B: Full saturation burst of `bound` stuck calls + 4 overflow calls.
        // All `bound` accepted calls must start immediately and recover within ~1x stuck duration.
        Interlocked.Exchange(ref startedCount, 0);
        var burstSw = Stopwatch.StartNew();
        var burstTasks = Enumerable.Range(0, bound + 4)
            .Select(_ => reg.ExecuteAsync("sync_stuck", new Dictionary<string, object>()))
            .ToArray();
        var burstResults = await Task.WhenAll(burstTasks);

        var timedOut = burstResults.Count(r => ErrorOf(r) == "tool 'sync_stuck' timed out after 0.12 seconds");
        var rejected = burstResults.Count(r => (ErrorOf(r) ?? "").Contains("rejected: too many tools already running"));
        Assert.Equal(bound, timedOut);
        Assert.Equal(4, rejected);
        Assert.Equal(bound, Volatile.Read(ref startedCount));

        // Healthy tool must recover within ~1x stuck duration (not multiples of stuckMs).
        await SpinWaitUntilAsync(() => reg.InFlightCount < bound, stuckMs + 400);
        var recovered = JsonSerializer.SerializeToElement(await reg.ExecuteAsync("sync_trivial", new Dictionary<string, object>()));
        burstSw.Stop();

        Assert.True(recovered.GetProperty("ok").GetBoolean(), $"Expected healthy recovery, got {recovered}");
        Assert.True(burstSw.ElapsedMilliseconds < stuckMs * 2,
            $"Recovery took {burstSw.ElapsedMilliseconds}ms (expected ~1x stuck duration {stuckMs}ms, < {stuckMs * 2}ms)");

        await SpinWaitUntilAsync(() => reg.InFlightCount == 0, 1000);
        Assert.Equal(0, reg.InFlightCount);
    }

    [Fact]
    public async Task TimeoutBackstop_ConfigEnvAndPerToolOverride()
    {
        var prevA = Environment.GetEnvironmentVariable("DEBUG_AGENT_TOOL_TIMEOUT_SECONDS");
        var prevB = Environment.GetEnvironmentVariable("DEBUG_AGENT__TOOL_TIMEOUT_SECONDS");
        try
        {
            Environment.SetEnvironmentVariable("DEBUG_AGENT__TOOL_TIMEOUT_SECONDS", null);
            Environment.SetEnvironmentVariable("DEBUG_AGENT_TOOL_TIMEOUT_SECONDS", null);
            Assert.Equal(30, AgentConfig.FromEnvironment().ToolTimeoutSeconds);

            Environment.SetEnvironmentVariable("DEBUG_AGENT_TOOL_TIMEOUT_SECONDS", "45");
            Assert.Equal(45, AgentConfig.FromEnvironment().ToolTimeoutSeconds);

            Environment.SetEnvironmentVariable("DEBUG_AGENT__TOOL_TIMEOUT_SECONDS", "0");
            Assert.Equal(30, AgentConfig.FromEnvironment().ToolTimeoutSeconds); // <= 0 falls back to default 30

            Environment.SetEnvironmentVariable("DEBUG_AGENT_TOOL_TIMEOUT_SECONDS", null);
            Environment.SetEnvironmentVariable("DEBUG_AGENT__TOOL_TIMEOUT_SECONDS", null);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DebugAgent:ToolTimeoutSeconds"] = "55" })
                .Build();
            var services = new ServiceCollection();
            services.AddDebugAgent(config);
            Assert.Equal(55, services.BuildServiceProvider().GetRequiredService<AgentConfig>().ToolTimeoutSeconds);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEBUG_AGENT_TOOL_TIMEOUT_SECONDS", prevA);
            Environment.SetEnvironmentVariable("DEBUG_AGENT__TOOL_TIMEOUT_SECONDS", prevB);
            GlobalRegistry.SetDefaultToolTimeoutSeconds(ToolRegistry.DefaultToolTimeoutSeconds);
        }

        // Built-in take_heap_snapshot declares a 120s per-tool timeout.
        var prod = GlobalRegistry.Instance;
        prod.DiscoverTools(typeof(DebugEngine).Assembly);
        var snapTool = prod.Get("take_heap_snapshot");
        Assert.NotNull(snapTool);
        Assert.Equal(120, snapTool!.TimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(120), prod.EffectiveTimeout(snapTool));

        // A tool with a longer per-tool override succeeds even when registry default is short.
        var reg = new ToolRegistry { DefaultTimeoutOverride = TimeSpan.FromMilliseconds(40) };
        reg.Register(new ToolDefinition
        {
            Name = "custom_limit_tool",
            Description = "needs 120ms, declares 500ms",
            TimeoutOverride = TimeSpan.FromMilliseconds(500),
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                return new { done = true };
            },
        });
        var res = JsonSerializer.SerializeToElement(await reg.ExecuteAsync("custom_limit_tool", new Dictionary<string, object>()));
        Assert.True(res.GetProperty("done").GetBoolean());
    }

    // ── 3, 4, 5, 6. In-tool timeouts, health check non-execution, caps & GC cooldown ──

    [Fact]
    public void HealthCheck_GetRegisteredHealthChecks_NeverExecutesChecks()
    {
        var executions = 0;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddHealthChecks()
            .AddCheck("probe_check", () =>
            {
                Interlocked.Increment(ref executions);
                return HealthCheckResult.Healthy("ok");
            });
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        using var app = builder.Build();
        app.MapDebugAgent();

        var res = Execute("get_registered_health_checks");
        Assert.Equal(0, Volatile.Read(ref executions));
        Assert.Equal(1, res.GetProperty("total").GetInt32());
        var names = res.GetProperty("health_checks").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("probe_check", names);
    }

    [Fact]
    public void HealthCheck_GetHealthStatus_TimesOutOnHungCheck()
    {
        var prevTimeout = HealthCheckInspector.HealthCheckTimeout;
        HealthCheckInspector.HealthCheckTimeout = TimeSpan.FromMilliseconds(100);
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddHealthChecks()
                .AddAsyncCheck("hung_check", async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return HealthCheckResult.Healthy();
                });
            builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
            using var app = builder.Build();
            app.MapDebugAgent();

            var sw = Stopwatch.StartNew();
            var res = Execute("get_health_status");
            sw.Stop();

            Assert.Contains("timed out", res.GetProperty("error").GetString() ?? "");
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected fast health check timeout, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            HealthCheckInspector.HealthCheckTimeout = prevTimeout;
        }
    }

    [Fact]
    public void CpuProfile_StartClampsDurationTo120Seconds()
    {
        try
        {
            Execute("stop_cpu_profile");
            var res = ExecuteRaw("start_cpu_profile", "{\"duration_seconds\":9999}");
            Assert.Equal(120, res.GetProperty("duration_seconds").GetInt32());
        }
        finally
        {
            Execute("stop_cpu_profile");
        }
    }

    [Fact]
    public async Task BatchTestEndpoints_CapsTestCountAt20AndEnforcesTotalBudget()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = builder.Build();
        app.MapGet("/ok", () => "ok");
        app.MapGet("/slow", async (CancellationToken ct) =>
        {
            await Task.Delay(120, ct);
            return "slow";
        });
        app.MapDebugAgent();
        await app.StartAsync();
        app.Services.GetRequiredService<IConfiguration>()["Urls"] = app.Urls.First();

        // 1. Count cap: 25 tests -> truncated to 20.
        var items25 = Enumerable.Range(0, 25)
            .Select(_ => new { method = "GET", path = "/ok", expected_status = 200 })
            .ToArray();
        var res25 = Execute("batch_test_endpoints", new Dictionary<string, object>
        {
            ["tests"] = JsonSerializer.Serialize(items25),
        });
        Assert.Equal(20, res25.GetProperty("total").GetInt32());
        Assert.True(res25.GetProperty("truncated").GetBoolean());
        Assert.Equal(20, res25.GetProperty("max_tests").GetInt32());

        // 2. Total budget cap: 6 * 120ms under 200ms total budget triggers budget_exceeded.
        var prevBudget = EndpointTestingInspector.BatchTotalBudget;
        EndpointTestingInspector.BatchTotalBudget = TimeSpan.FromMilliseconds(200);
        try
        {
            var slowItems = Enumerable.Range(0, 6)
                .Select(_ => new { method = "GET", path = "/slow", expected_status = 200 })
                .ToArray();
            var sw = Stopwatch.StartNew();
            var budgetRes = Execute("batch_test_endpoints", new Dictionary<string, object>
            {
                ["tests"] = JsonSerializer.Serialize(slowItems),
            });
            sw.Stop();

            Assert.True(budgetRes.GetProperty("budget_exceeded").GetBoolean());
            Assert.True(sw.ElapsedMilliseconds < 2000);
            Assert.Contains(budgetRes.GetProperty("results").EnumerateArray(),
                r => r.TryGetProperty("error", out var e) && (e.GetString() ?? "").Contains("budget"));
        }
        finally
        {
            EndpointTestingInspector.BatchTotalBudget = prevBudget;
        }
    }

    [Fact]
    public void TriggerGc_EnforcesCooldown()
    {
        RuntimeInspector.ResetGcCooldownForTests();
        GlobalRegistry.SetAllowMutatingTools(true);
        try
        {
            var first = Execute("trigger_gc");
            Assert.False(first.TryGetProperty("error", out _), first.GetRawText());

            var second = Execute("trigger_gc");
            Assert.Contains("cooldown", second.GetProperty("error").GetString() ?? "");
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
            RuntimeInspector.ResetGcCooldownForTests();
        }
    }

    [Fact]
    public void FileHandle_SubprocessTimeoutKillsHungCommand()
    {
        if (OperatingSystem.IsWindows()) return;

        var sw = Stopwatch.StartNew();
        var (output, timedOut) = FileHandleInspector.RunCommandWithTimeout(
            new[] { "/bin/sh", "-c", "sleep 30" },
            TimeSpan.FromMilliseconds(100),
            CancellationToken.None);
        sw.Stop();

        Assert.True(timedOut);
        Assert.Null(output);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"Hung subprocess should be killed promptly, took {sw.ElapsedMilliseconds}ms");
    }

    // ── 7. Concurrency: Engine + ASP.NET Core Middleware on TestServer ──

    [Fact]
    public async Task EngineConcurrency_SixReadOnlyCallsRunConcurrentlyMaxFourInCallOrder()
    {
        const int callDelayMs = 180;
        var inFlight = 0;
        var peakInFlight = 0;
        var reg = new ToolRegistry();

        for (var i = 0; i < 6; i++)
        {
            var idx = i;
            reg.Register(new ToolDefinition
            {
                Name = $"ro_{idx}",
                Description = "read-only delayed tool",
                IsAsync = true,
                AsyncFunc = async (_, ct) =>
                {
                    var current = Interlocked.Increment(ref inFlight);
                    UpdateMax(ref peakInFlight, current);
                    try
                    {
                        await Task.Delay(callDelayMs, ct).ConfigureAwait(false);
                        return new { idx };
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlight);
                    }
                },
            });
        }

        var capturedBodies = new ConcurrentQueue<string>();
        await using var mockLlm = await StartMockLlmAsync(capturedBodies, Enumerable.Range(0, 6).Select(i => ($"call_{i}", $"ro_{i}")).ToArray());

        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.LLM.BaseUrl = mockLlm.Urls.First();
            c.LLM.Model = "test-model";
            c.LLM.ApiKey = "test-key";
            c.LLM.MaxToolRounds = 5;
        });
        var engine = new DebugEngine(cfg, reg);

        var sw = Stopwatch.StartNew();
        var observedOrder = new List<string>();
        await engine.ChatAsync("run 6", "m5-conc-ro", new ChatCallback
        {
            OnToolResult = (name, _) => observedOrder.Add(name),
        });
        sw.Stop();

        Assert.True(peakInFlight >= 2, $"Expected concurrent execution (peak >= 2), got peak={peakInFlight}");
        Assert.True(peakInFlight <= 4, $"Expected concurrency cap <= 4, got peak={peakInFlight}");
        Assert.True(sw.ElapsedMilliseconds < 850, $"Expected concurrent completion < 850ms, took {sw.ElapsedMilliseconds}ms");
        Assert.Equal(new[] { "ro_0", "ro_1", "ro_2", "ro_3", "ro_4", "ro_5" }, observedOrder);

        var secondBody = capturedBodies.ToArray()[1];
        using var doc = JsonDocument.Parse(secondBody);
        var toolMsgs = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToList();
        Assert.Equal(6, toolMsgs.Count);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal($"call_{i}", toolMsgs[i].GetProperty("tool_call_id").GetString());
            Assert.Contains($"\"idx\":{i}", toolMsgs[i].GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task EngineConcurrency_MutatingCallsStayStrictlySerialInMixedBatch()
    {
        GlobalRegistry.SetAllowMutatingTools(true);
        try
        {
            var activeTotal = 0;
            var maxDuringMutating = 0;
            var mutatingOrder = new ConcurrentQueue<string>();
            var reg = new ToolRegistry();

            foreach (var name in new[] { "ro_a", "ro_b", "ro_c", "ro_d" })
            {
                var n = name;
                reg.Register(new ToolDefinition
                {
                    Name = n,
                    Description = "read-only tool",
                    IsAsync = true,
                    AsyncFunc = async (_, ct) =>
                    {
                        Interlocked.Increment(ref activeTotal);
                        try
                        {
                            await Task.Delay(80, ct).ConfigureAwait(false);
                            return new { tool = n };
                        }
                        finally { Interlocked.Decrement(ref activeTotal); }
                    },
                });
            }

            foreach (var name in new[] { "mut_1", "mut_2" })
            {
                var n = name;
                reg.Register(new ToolDefinition
                {
                    Name = n,
                    Description = "mutating tool",
                    Mutating = true,
                    IsAsync = true,
                    AsyncFunc = async (_, ct) =>
                    {
                        var current = Interlocked.Increment(ref activeTotal);
                        UpdateMax(ref maxDuringMutating, current);
                        mutatingOrder.Enqueue($"{n}:start");
                        try
                        {
                            await Task.Delay(80, ct).ConfigureAwait(false);
                            mutatingOrder.Enqueue($"{n}:end");
                            return new { tool = n };
                        }
                        finally { Interlocked.Decrement(ref activeTotal); }
                    },
                });
            }

            var plan = new[]
            {
                ("c0", "ro_a"), ("c1", "ro_b"), ("c2", "mut_1"),
                ("c3", "mut_2"), ("c4", "ro_c"), ("c5", "ro_d"),
            };
            var captured = new ConcurrentQueue<string>();
            await using var mockLlm = await StartMockLlmAsync(captured, plan);

            var cfg = TestHostFactory.HardeningConfig(c =>
            {
                c.AllowMutatingTools = true;
                c.LLM.BaseUrl = mockLlm.Urls.First();
                c.LLM.Model = "test-model";
                c.LLM.ApiKey = "test-key";
                c.LLM.MaxToolRounds = 5;
            });
            var engine = new DebugEngine(cfg, reg);
            var observedOrder = new List<string>();
            await engine.ChatAsync("mixed", "m5-mixed", new ChatCallback
            {
                OnToolResult = (name, _) => observedOrder.Add(name),
            });

            Assert.Equal(1, maxDuringMutating);
            Assert.Equal(new[] { "mut_1:start", "mut_1:end", "mut_2:start", "mut_2:end" }, mutatingOrder.ToArray());
            Assert.Equal(new[] { "ro_a", "ro_b", "mut_1", "mut_2", "ro_c", "ro_d" }, observedOrder);
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public async Task MiddlewareEndToEnd_TestServer_ConcurrentReadOnlyAndTimedOutToolKeepServerResponsive()
    {
        var reg = new ToolRegistry { DefaultTimeoutOverride = TimeSpan.FromMilliseconds(150) };
        var inFlight = 0;
        var peakInFlight = 0;

        for (var i = 0; i < 6; i++)
        {
            var idx = i;
            reg.Register(new ToolDefinition
            {
                Name = $"mw_ro_{idx}",
                Description = "read-only tool for middleware test",
                IsAsync = true,
                AsyncFunc = async (_, ct) =>
                {
                    var cur = Interlocked.Increment(ref inFlight);
                    UpdateMax(ref peakInFlight, cur);
                    try
                    {
                        await Task.Delay(80, ct).ConfigureAwait(false);
                        return new { idx };
                    }
                    finally { Interlocked.Decrement(ref inFlight); }
                },
            });
        }
        reg.Register(new ToolDefinition
        {
            Name = "mw_slow",
            Description = "slow tool that hits deadline",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                return new { ok = true };
            },
        });

        var plan = Enumerable.Range(0, 6).Select(i => ($"c{i}", $"mw_ro_{i}"))
            .Append(("c6", "mw_slow"))
            .ToArray();
        var captured = new ConcurrentQueue<string>();
        await using var mockLlm = await StartMockLlmAsync(captured, plan);

        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.MaxBodyBytes = 4096;
            c.LLM.BaseUrl = mockLlm.Urls.First();
            c.LLM.Model = "test-model";
            c.LLM.ApiKey = "test-key";
            c.LLM.MaxToolRounds = 5;
        });

        // Build an ASP.NET Core TestServer hosting the real MapDebugAgent middleware with our isolated registry engine.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(cfg);
        builder.Services.AddSingleton(new DebugEngine(cfg, reg));
        await using var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        using var client = app.GetTestClient();

        var chatTask = client.PostAsync("/agent/api/chat",
            new StringContent("{\"message\":\"run all\",\"sessionId\":\"mw-m5\"}", Encoding.UTF8, "application/json"));

        // Concurrently probe /agent/api/health while tools are running to verify no thread starvation.
        var healthSw = Stopwatch.StartNew();
        var healthResp = await client.GetAsync("/agent/api/health");
        healthSw.Stop();
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        Assert.True(healthSw.ElapsedMilliseconds < 1000, $"Health check lagged during tool execution: {healthSw.ElapsedMilliseconds}ms");

        var chatResp = await chatTask;
        Assert.Equal(HttpStatusCode.OK, chatResp.StatusCode);
        var sseBody = await chatResp.Content.ReadAsStringAsync();

        // Extract tool_result lines from the SSE stream and confirm call order + exact timeout text.
        var resultLines = sseBody.Split('\n')
            .Where(l => l.StartsWith("data: mw_", StringComparison.Ordinal) && l.Contains(": {"))
            .ToList();
        Assert.Equal(7, resultLines.Count);
        for (var i = 0; i < 6; i++)
            Assert.StartsWith($"data: mw_ro_{i}: {{\"idx\":{i}}}", resultLines[i]);
        var slowJsonText = resultLines[6].Substring("data: mw_slow: ".Length);
        using (var slowDoc = JsonDocument.Parse(slowJsonText))
        {
            Assert.Equal("tool 'mw_slow' timed out after 0.15 seconds", slowDoc.RootElement.GetProperty("error").GetString());
        }
        Assert.Contains("event: done", sseBody);
        Assert.True(peakInFlight >= 2 && peakInFlight <= 4, $"Expected peak in 2..4, got {peakInFlight}");
    }

    // ── Helpers ──

    private static async Task<WebApplication> StartMockLlmAsync(
        ConcurrentQueue<string> capturedBodies,
        (string Id, string Name)[] round1ToolCalls)
    {
        var round = 0;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/chat/completions", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            capturedBodies.Enqueue(await reader.ReadToEndAsync());
            var r = Interlocked.Increment(ref round);
            ctx.Response.ContentType = "text/event-stream";

            if (r == 1)
            {
                var calls = round1ToolCalls.Select((c, i) => new
                {
                    index = i,
                    id = c.Id,
                    type = "function",
                    function = new { name = c.Name, arguments = "{}" },
                }).ToArray();
                var chunk = JsonSerializer.Serialize(new
                {
                    choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = "tool_calls" } },
                });
                await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
            }
            else
            {
                var chunk = JsonSerializer.Serialize(new
                {
                    choices = new[] { new { delta = new { content = "Done." }, finish_reason = "stop" } },
                });
                await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
            }
        });
        await app.StartAsync();
        return app;
    }

    private static async Task SpinWaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10).ConfigureAwait(false);
    }

    private static void UpdateMax(ref int target, int value)
    {
        int prev;
        do
        {
            prev = Volatile.Read(ref target);
            if (value <= prev) return;
        }
        while (Interlocked.CompareExchange(ref target, value, prev) != prev);
    }
}
