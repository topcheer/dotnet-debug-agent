using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Server-side tests for M7 stop generating (C1.4-C1.7): RequestAborted cancel flag,
// 15s ": ping" SSE heartbeat + write-failure cancellation, engine checkpoints without
// interrupting in-flight tools/model calls, paired history with {"error": "cancelled by user"},
// and unchanged behavior for library callers passing no CancellationToken.
[Collection("MutatingFlag")]
public class M7StopGenerationTests
{
    private const string CancelledJson = "{\"error\": \"cancelled by user\"}";

    [Fact]
    public void C1_5_DefaultHeartbeatIntervalIs15Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), new AgentConfig().SseHeartbeatInterval);
    }

    [Fact]
    public async Task C1_4_C1_6_C1_7_ClientDisconnectDuringToolBatchStopsFurtherToolsAndModelCallsWithPairedHistory()
    {
        const int batchCount = 12;
        var started = 0;
        var completed = 0;
        var interrupted = 0;
        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "m7_batch_tool",
            Description = "delayed read-only mock tool",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                var n = Interlocked.Increment(ref started);
                try
                {
                    await Task.Delay(90, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref interrupted);
                    throw;
                }
                Interlocked.Increment(ref completed);
                return new { n };
            },
        });

        var capturedBodies = new ConcurrentQueue<string>();
        var requestCount = 0;
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            capturedBodies.Enqueue(await reader.ReadToEndAsync());
            var n = Interlocked.Increment(ref requestCount);
            ctx.Response.ContentType = "text/event-stream";
            if (n == 1)
            {
                var calls = Enumerable.Range(0, batchCount).Select(i => new
                {
                    index = i,
                    id = $"call_{i}",
                    type = "function",
                    function = new { name = "m7_batch_tool", arguments = "{}" },
                }).ToArray();
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = "tool_calls" } },
                });
            }
            else
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[] { new { delta = new { content = "ok-after-stop" }, finish_reason = "stop" } },
                });
            }
        });

        await using var host = await StartRealAgentHostAsync(mockLlm.Urls.First(), reg, maxToolRounds: 5);
        using var client = NewImmediateCloseClient(host.BaseUrl);

        const string sid = "m7-stop-batch";
        using (var reqCts = new CancellationTokenSource())
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/agent/api/chat")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = "run batch", sessionId = sid }), Encoding.UTF8, "application/json"),
            };
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sawToolStart = false;
            while (await reader.ReadLineAsync(reqCts.Token) is { } line)
            {
                if (line == "event: tool_start")
                {
                    sawToolStart = true;
                    break;
                }
            }
            Assert.True(sawToolStart, "Expected at least one tool_start event before disconnecting");
            reqCts.Cancel();
        }

        // Wait for the session to record all 12 tool results (executed + cancelled) and settle.
        await SpinWaitUntilAsync(() =>
        {
            var session = host.Engine.GetOrCreateSession(sid);
            return session.GetMessages().Count(m => m.Role == "tool") == batchCount;
        }, 4000);
        await Task.Delay(200);

        Assert.Equal(0, Volatile.Read(ref interrupted));
        Assert.Equal(Volatile.Read(ref started), Volatile.Read(ref completed));
        Assert.True(Volatile.Read(ref started) < batchCount, $"Expected stop before running all {batchCount} tools, ran {started}");
        Assert.Equal(1, Volatile.Read(ref requestCount));

        // Follow-up request in the same session must succeed and carry paired history.
        using var followUp = await client.PostAsync(
            "/agent/api/chat",
            new StringContent(JsonSerializer.Serialize(new { message = "still there?", sessionId = sid }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);
        var followUpBody = await followUp.Content.ReadAsStringAsync();
        Assert.Contains("ok-after-stop", followUpBody);
        Assert.Contains("event: done", followUpBody);
        Assert.DoesNotContain("event: error", followUpBody);

        var bodies = capturedBodies.ToArray();
        Assert.Equal(2, bodies.Length);
        using var doc = JsonDocument.Parse(bodies[1]);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var batchIdx = messages.FindIndex(m =>
            m.GetProperty("role").GetString() == "assistant"
            && m.TryGetProperty("tool_calls", out var tc)
            && tc.GetArrayLength() == batchCount);
        Assert.True(batchIdx >= 0, "Follow-up request must include assistant message with tool_calls");

        var expectedIds = messages[batchIdx].GetProperty("tool_calls").EnumerateArray()
            .Select(tc => tc.GetProperty("id").GetString()!)
            .ToList();

        var toolResults = new List<(string Id, string Content)>();
        var trailingRoles = new List<string>();
        for (var i = batchIdx + 1; i < messages.Count; i++)
        {
            var role = messages[i].GetProperty("role").GetString()!;
            if (role == "tool")
            {
                toolResults.Add((messages[i].GetProperty("tool_call_id").GetString()!, messages[i].GetProperty("content").GetString()!));
            }
            else
            {
                trailingRoles.Add(role);
            }
        }

        Assert.Equal(expectedIds, toolResults.Select(r => r.Id).ToList());
        var cancelledCount = toolResults.Count(r => r.Content == CancelledJson);
        Assert.Equal(batchCount - Volatile.Read(ref started), cancelledCount);
        Assert.True(cancelledCount > 0, "Expected at least one cancelled tool result");
        Assert.Equal(new[] { "user" }, trailingRoles);
    }

    [Fact]
    public async Task C1_6_C1_7_SingleToolThenClientLeaves_NoSecondModelRequestAndHistoryPaired()
    {
        var toolEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCompleted = 0;
        var toolInterrupted = 0;

        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "m7_single_tool",
            Description = "blocks until released",
            IsAsync = true,
            AsyncFunc = async (_, ct) =>
            {
                toolEntered.TrySetResult();
                try
                {
                    await releaseTool.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref toolInterrupted);
                    throw;
                }
                Interlocked.Increment(ref toolCompleted);
                return new { status = "finished" };
            },
        });

        var capturedBodies = new ConcurrentQueue<string>();
        var requestCount = 0;
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            capturedBodies.Enqueue(await reader.ReadToEndAsync());
            var n = Interlocked.Increment(ref requestCount);
            ctx.Response.ContentType = "text/event-stream";
            if (n == 1)
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new { index = 0, id = "single_1", type = "function", function = new { name = "m7_single_tool", arguments = "{}" } },
                                },
                            },
                            finish_reason = "tool_calls",
                        },
                    },
                });
            }
            else
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[] { new { delta = new { content = "follow-up ok" }, finish_reason = "stop" } },
                });
            }
        });

        await using var host = await StartRealAgentHostAsync(mockLlm.Urls.First(), reg, maxToolRounds: 5);
        using var client = NewImmediateCloseClient(host.BaseUrl);

        const string sid = "m7-single-tool";
        using (var reqCts = new CancellationTokenSource())
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/agent/api/chat")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = "call one tool", sessionId = sid }), Encoding.UTF8, "application/json"),
            };
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            await toolEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reqCts.Cancel();
        }

        // Wait briefly so Kestrel processes the client disconnect before the tool returns.
        await Task.Delay(120);
        releaseTool.TrySetResult();

        await SpinWaitUntilAsync(() => Volatile.Read(ref toolCompleted) == 1, 3000);
        await Task.Delay(250);

        Assert.Equal(1, Volatile.Read(ref toolCompleted));
        Assert.Equal(0, Volatile.Read(ref toolInterrupted));
        Assert.Equal(1, Volatile.Read(ref requestCount));

        // Follow-up in the same session confirms paired history.
        using var followUp = await client.PostAsync(
            "/agent/api/chat",
            new StringContent(JsonSerializer.Serialize(new { message = "next", sessionId = sid }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);
        Assert.Contains("follow-up ok", await followUp.Content.ReadAsStringAsync());

        var bodies = capturedBodies.ToArray();
        Assert.Equal(2, bodies.Length);
        using var doc = JsonDocument.Parse(bodies[1]);
        var roles = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("role").GetString()!)
            .ToList();
        Assert.Equal(new[] { "system", "user", "assistant", "tool", "user" }, roles);
    }

    [Fact]
    public async Task C1_6_C1_7_DisconnectDuringInFlightModelCall_SkipsAllReturnedToolCallsWithCancelledResults()
    {
        var modelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCallsExecuted = 0;

        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "m7_never_run",
            Description = "should never run when disconnected before tool execution",
            Func = _ =>
            {
                Interlocked.Increment(ref toolCallsExecuted);
                return new { ran = true };
            },
        });

        var requestCount = 0;
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            Interlocked.Increment(ref requestCount);
            modelEntered.TrySetResult();
            await releaseModel.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctx.Response.ContentType = "text/event-stream";
            await WriteSseChunkAsync(ctx.Response, new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new { index = 0, id = "c_a", type = "function", function = new { name = "m7_never_run", arguments = "{}" } },
                                new { index = 1, id = "c_b", type = "function", function = new { name = "m7_never_run", arguments = "{}" } },
                            },
                        },
                        finish_reason = "tool_calls",
                    },
                },
            });
        });

        await using var host = await StartRealAgentHostAsync(mockLlm.Urls.First(), reg, maxToolRounds: 5);
        using var client = NewImmediateCloseClient(host.BaseUrl);

        const string sid = "m7-during-model";
        using (var reqCts = new CancellationTokenSource())
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/agent/api/chat")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = "wait then call tools", sessionId = sid }), Encoding.UTF8, "application/json"),
            };
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            await modelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reqCts.Cancel();
        }

        await Task.Delay(120);
        releaseModel.TrySetResult();

        await SpinWaitUntilAsync(() =>
        {
            var msgs = host.Engine.GetOrCreateSession(sid).GetMessages();
            return msgs.Count(m => m.Role == "tool") == 2;
        }, 4000);
        await Task.Delay(150);

        Assert.Equal(0, Volatile.Read(ref toolCallsExecuted));
        Assert.Equal(1, Volatile.Read(ref requestCount));
        var history = host.Engine.GetOrCreateSession(sid).GetMessages();
        var toolMsgs = history.Where(m => m.Role == "tool").ToList();
        Assert.Equal(2, toolMsgs.Count);
        Assert.Equal("c_a", toolMsgs[0].ToolCallId);
        Assert.Equal(CancelledJson, toolMsgs[0].Content);
        Assert.Equal("c_b", toolMsgs[1].ToolCallId);
        Assert.Equal(CancelledJson, toolMsgs[1].Content);
    }

    [Fact]
    public async Task C1_6_C1_7_DisconnectBeforeFinalSummary_SkipsFinalSummaryModelCall()
    {
        var toolEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "m7_last_round_tool",
            Description = "tool on final allowed round",
            IsAsync = true,
            AsyncFunc = async (_, _) =>
            {
                toolEntered.TrySetResult();
                await releaseTool.Task.ConfigureAwait(false);
                return new { ok = true };
            },
        });

        var requestCount = 0;
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            var n = Interlocked.Increment(ref requestCount);
            ctx.Response.ContentType = "text/event-stream";
            if (n == 1)
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new { index = 0, id = "last_1", type = "function", function = new { name = "m7_last_round_tool", arguments = "{}" } },
                                },
                            },
                            finish_reason = "tool_calls",
                        },
                    },
                });
            }
            else
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[] { new { delta = new { content = "should not happen" }, finish_reason = "stop" } },
                });
            }
        });

        // MaxToolRounds = 1 so after round 0's tool completes, the engine would normally issue a final summary call.
        await using var host = await StartRealAgentHostAsync(mockLlm.Urls.First(), reg, maxToolRounds: 1);
        using var client = NewImmediateCloseClient(host.BaseUrl);

        const string sid = "m7-no-final-summary";
        using (var reqCts = new CancellationTokenSource())
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/agent/api/chat")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = "max rounds", sessionId = sid }), Encoding.UTF8, "application/json"),
            };
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            await toolEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reqCts.Cancel();
        }

        await Task.Delay(120);
        releaseTool.TrySetResult();

        await SpinWaitUntilAsync(() => host.Engine.GetOrCreateSession(sid).GetMessages().Any(m => m.Role == "tool"), 3000);
        await Task.Delay(250);

        Assert.Equal(1, Volatile.Read(ref requestCount));
    }

    [Fact]
    public async Task C1_5_SilentModelYieldsHeartbeatPingWithinIntervalAndDeliversAnswer()
    {
        var reg = new ToolRegistry();
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            await Task.Delay(320);
            ctx.Response.ContentType = "text/event-stream";
            await WriteSseChunkAsync(ctx.Response, new
            {
                choices = new[] { new { delta = new { content = "late answer" }, finish_reason = "stop" } },
            });
        });

        await using var host = await StartRealAgentHostAsync(
            mockLlm.Urls.First(),
            reg,
            maxToolRounds: 3,
            heartbeatInterval: TimeSpan.FromMilliseconds(80));
        using var client = NewImmediateCloseClient(host.BaseUrl);

        var sw = Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/agent/api/chat")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { message = "slow model", sessionId = "m7-ping" }), Encoding.UTF8, "application/json"),
        };
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var pingTimesMs = new List<long>();
        long? contentTimeMs = null;
        var lines = new List<string>();
        using var stream = await resp.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync() is { } line)
        {
            lines.Add(line);
            if (line == ": ping")
                pingTimesMs.Add(sw.ElapsedMilliseconds);
            else if (contentTimeMs == null && line.Contains("late answer", StringComparison.Ordinal))
                contentTimeMs = sw.ElapsedMilliseconds;
        }

        Assert.NotEmpty(pingTimesMs);
        Assert.True(pingTimesMs[0] < 260, $"Expected first ': ping' within heartbeat interval while model is silent, saw at {pingTimesMs[0]}ms");
        Assert.NotNull(contentTimeMs);
        Assert.True(pingTimesMs[0] < contentTimeMs.Value, "Heartbeat ': ping' should arrive before the delayed model output");
        Assert.Contains("event: done", lines);
    }

    [Fact]
    public async Task C1_4_C1_5_FailedHeartbeatWriteSetsCancelFlagAndHandlesAsyncWriteException()
    {
        var toolRuns = 0;
        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "m7_after_broken_write",
            Description = "should not execute after write failure",
            Func = _ =>
            {
                Interlocked.Increment(ref toolRuns);
                return new { ok = true };
            },
        });

        var modelRequests = 0;
        var writeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            Interlocked.Increment(ref modelRequests);
            // Wait until the heartbeat write fails on the broken response stream (or timeout).
            await writeFailed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            ctx.Response.ContentType = "text/event-stream";
            await WriteSseChunkAsync(ctx.Response, new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new { index = 0, id = "wf_1", type = "function", function = new { name = "m7_after_broken_write", arguments = "{}" } },
                                new { index = 1, id = "wf_2", type = "function", function = new { name = "m7_after_broken_write", arguments = "{}" } },
                            },
                        },
                        finish_reason = "tool_calls",
                    },
                },
            });
        });

        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.MaxBodyBytes = 4096;
            c.SseHeartbeatInterval = TimeSpan.FromMilliseconds(50);
            c.LLM.BaseUrl = mockLlm.Urls.First();
            c.LLM.Model = "test-model";
            c.LLM.ApiKey = "test-key";
            c.LLM.MaxToolRounds = 5;
        });
        var engine = new DebugEngine(cfg, reg);

        var unobservedErrors = new ConcurrentQueue<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> unobservedHandler = (_, e) =>
        {
            unobservedErrors.Enqueue(e.Exception);
            e.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += unobservedHandler;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddDebugAgent(cfg);
            builder.Services.AddSingleton(engine);
            await using var app = builder.Build();
            // Swap the response body stream for /api/chat with one that fails on SSE writes
            // WITHOUT firing RequestAborted, proving C1.5 write-failure detection + exception handling.
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Path.StartsWithSegments("/agent/api/chat"))
                {
                    var original = ctx.Features.Get<IHttpResponseBodyFeature>()!;
                    ctx.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(new FailingSseStream(writeFailed)));
                    try
                    {
                        await next();
                    }
                    finally
                    {
                        ctx.Features.Set(original);
                    }
                    return;
                }
                await next();
            });
            app.MapDebugAgent();
            await app.StartAsync();

            using var client = app.GetTestClient();
            const string sid = "m7-write-fail";
            // Middleware must finish cleanly without propagating the write IOException.
            using var resp = await client.PostAsync(
                "/agent/api/chat",
                new StringContent(JsonSerializer.Serialize(new { message = "trigger broken write", sessionId = sid }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            Assert.True(writeFailed.Task.IsCompletedSuccessfully);
            Assert.Equal(0, Volatile.Read(ref toolRuns));
            Assert.Equal(1, Volatile.Read(ref modelRequests));

            var toolMsgs = engine.GetOrCreateSession(sid).GetMessages().Where(m => m.Role == "tool").ToList();
            Assert.Equal(2, toolMsgs.Count);
            Assert.All(toolMsgs, m => Assert.Equal(CancelledJson, m.Content));
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            TaskScheduler.UnobservedTaskException -= unobservedHandler;
        }
        Assert.Empty(unobservedErrors);
    }

    [Fact]
    public async Task C1_4_LibraryCallerWithoutCancellationTokenSeesNoChange()
    {
        var toolRuns = 0;
        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "m7_lib_tool",
            Description = "simple read-only tool",
            Func = _ =>
            {
                Interlocked.Increment(ref toolRuns);
                return new { answer = 42 };
            },
        });

        var modelRequests = 0;
        await using var mockLlm = await StartMockLlmAsync(async ctx =>
        {
            var n = Interlocked.Increment(ref modelRequests);
            ctx.Response.ContentType = "text/event-stream";
            if (n == 1)
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new { index = 0, id = "lib_1", type = "function", function = new { name = "m7_lib_tool", arguments = "{}" } },
                                },
                            },
                            finish_reason = "tool_calls",
                        },
                    },
                });
            }
            else
            {
                await WriteSseChunkAsync(ctx.Response, new
                {
                    choices = new[] { new { delta = new { content = "all good" }, finish_reason = "stop" } },
                });
            }
        });

        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.LLM.BaseUrl = mockLlm.Urls.First();
            c.LLM.Model = "test-model";
            c.LLM.ApiKey = "test-key";
            c.LLM.MaxToolRounds = 5;
        });
        var engine = new DebugEngine(cfg, reg);
        var chunks = new List<string>();
        var completed = false;
        // 3-argument call (default CancellationToken.None) — identical to existing library callers.
        await engine.ChatAsync("run tool", "m7-lib", new ChatCallback
        {
            OnContent = chunks.Add,
            OnComplete = () => completed = true,
        });

        Assert.Equal(1, toolRuns);
        Assert.Equal(2, modelRequests);
        Assert.True(completed);
        Assert.Equal("all good", string.Concat(chunks));
    }

    // ── Helpers ──

    private static async Task<WebApplication> StartMockLlmAsync(Func<HttpContext, Task> handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/chat/completions", handler);
        await app.StartAsync();
        return app;
    }

    private static async Task WriteSseChunkAsync(HttpResponse response, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        await response.WriteAsync($"data: {json}\n\ndata: [DONE]\n\n");
        await response.Body.FlushAsync();
    }

    private static async Task<RealAgentHost> StartRealAgentHostAsync(
        string mockLlmUrl,
        ToolRegistry registry,
        int maxToolRounds = 5,
        TimeSpan? heartbeatInterval = null)
    {
        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.MaxBodyBytes = 4096;
            c.LLM.BaseUrl = mockLlmUrl;
            c.LLM.Model = "test-model";
            c.LLM.ApiKey = "test-key";
            c.LLM.MaxToolRounds = maxToolRounds;
            if (heartbeatInterval.HasValue)
                c.SseHeartbeatInterval = heartbeatInterval.Value;
        });
        var engine = new DebugEngine(cfg, registry);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDebugAgent(cfg);
        builder.Services.AddSingleton(engine);
        var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        return new RealAgentHost(app, engine, app.Urls.First());
    }

    private static async Task SpinWaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(15).ConfigureAwait(false);
    }

    private static HttpClient NewImmediateCloseClient(string baseUrl) =>
        new(new SocketsHttpHandler
        {
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
            PooledConnectionLifetime = TimeSpan.Zero,
        })
        {
            BaseAddress = new Uri(baseUrl),
        };

    private sealed class RealAgentHost(WebApplication app, DebugEngine engine, string baseUrl) : IAsyncDisposable
    {
        public DebugEngine Engine { get; } = engine;
        public string BaseUrl { get; } = baseUrl;
        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    // Allows initial response-header FlushAsync to succeed, then throws IOException on the first
    // actual SSE payload write (e.g. ": ping\n\n") to simulate a broken socket without RequestAborted.
    private sealed class FailingSseStream(TaskCompletionSource writeFailed) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            writeFailed.TrySetResult();
            throw new IOException("simulated broken pipe");
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writeFailed.TrySetResult();
            return ValueTask.FromException(new IOException("simulated broken pipe"));
        }
    }
}
