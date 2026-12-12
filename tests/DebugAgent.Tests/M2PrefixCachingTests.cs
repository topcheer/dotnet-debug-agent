using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace DebugAgent.Tests;

// Regression tests for M2 (per-turn prefix stability, prompt deduplication, and caching):
// (a) Tool schemas are sorted by tool name regardless of registration order.
// (b) Consecutive requests produce byte-for-byte identical tool schemas and system prompts,
//     reusing cached instances while the registry is unchanged.
// (c) System prompt contains sorted category names and contains no tool names.
// (d) Registering a new tool (or toggling mutating tools) invalidates both caches.
[Collection("MutatingFlag")]
public class M2PrefixCachingTests
{
    private readonly ITestOutputHelper _output;

    public M2PrefixCachingTests(ITestOutputHelper output) => _output = output;

    private static ToolDefinition DummyTool(string name, string desc = "dummy", bool mutating = false,
        Dictionary<string, ToolParamInfo>? paramMap = null) => new()
    {
        Name = name,
        Description = desc,
        Mutating = mutating,
        Func = _ => new { ok = true },
        Params = paramMap ?? new Dictionary<string, ToolParamInfo>(),
    };

    [Fact]
    public void ToolSchemas_AreSortedByName_RegardlessOfRegistrationOrder()
    {
        var orderA = new[] { "z_tool", "a_tool", "m_tool", "b_tool", "get_alpha", "get_beta" };
        var orderB = new[] { "get_beta", "m_tool", "z_tool", "get_alpha", "b_tool", "a_tool" };

        var regA = new ToolRegistry();
        foreach (var n in orderA)
        {
            regA.Register(DummyTool(n, $"desc {n}", paramMap: new Dictionary<string, ToolParamInfo>
            {
                ["zeta"] = new() { Type = "string", Description = "z", Required = true },
                ["alpha"] = new() { Type = "integer", Description = "a", Required = true },
            }));
        }

        var regB = new ToolRegistry();
        foreach (var n in orderB)
        {
            regB.Register(DummyTool(n, $"desc {n}", paramMap: new Dictionary<string, ToolParamInfo>
            {
                ["zeta"] = new() { Type = "string", Description = "z", Required = true },
                ["alpha"] = new() { Type = "integer", Description = "a", Required = true },
            }));
        }

        var expectedNames = orderA.OrderBy(n => n, StringComparer.Ordinal).ToList();
        var namesA = JsonSerializer.SerializeToElement(regA.AllSchemas())
            .EnumerateArray()
            .Select(s => s.GetProperty("function").GetProperty("name").GetString()!)
            .ToList();
        var namesB = JsonSerializer.SerializeToElement(regB.AllSchemas())
            .EnumerateArray()
            .Select(s => s.GetProperty("function").GetProperty("name").GetString()!)
            .ToList();

        Assert.Equal(expectedNames, namesA);
        Assert.Equal(expectedNames, namesB);
        Assert.Equal(expectedNames, regA.OfferedNames());
        Assert.Equal(expectedNames, regA.Names());

        // Serialized tool schema JSON must be byte-for-byte identical regardless of registration order.
        var jsonA = JsonSerializer.Serialize(regA.AllSchemas());
        var jsonB = JsonSerializer.Serialize(regB.AllSchemas());
        Assert.Equal(jsonA, jsonB);
    }

    [Fact]
    public void ToolSchemas_CacheReusesResultAndInvalidatesOnRegisterAndMutatingToggle()
    {
        GlobalRegistry.SetAllowMutatingTools(false);
        try
        {
            var reg = new ToolRegistry();
            reg.Register(DummyTool("b_read"));
            reg.Register(DummyTool("a_read"));
            reg.Register(DummyTool("c_mutate", mutating: true));

            var first = reg.AllSchemas();
            var second = reg.AllSchemas();
            Assert.True(ReferenceEquals(first, second), "AllSchemas should reuse cached list when registry is unchanged");
            Assert.Equal(2, first.Count);

            // Registering a new tool invalidates the cache and inserts in sorted order.
            reg.Register(DummyTool("ab_read"));
            var afterRegister = reg.AllSchemas();
            Assert.False(ReferenceEquals(first, afterRegister), "Register must invalidate AllSchemas cache");
            var namesAfterRegister = JsonSerializer.SerializeToElement(afterRegister)
                .EnumerateArray()
                .Select(s => s.GetProperty("function").GetProperty("name").GetString()!)
                .ToList();
            Assert.Equal(new[] { "a_read", "ab_read", "b_read" }, namesAfterRegister);

            // Toggling mutating tools invalidates the cache.
            GlobalRegistry.SetAllowMutatingTools(true);
            var afterMutatingOn = reg.AllSchemas();
            Assert.False(ReferenceEquals(afterRegister, afterMutatingOn), "Mutating toggle must invalidate AllSchemas cache");
            var namesWithMutating = JsonSerializer.SerializeToElement(afterMutatingOn)
                .EnumerateArray()
                .Select(s => s.GetProperty("function").GetProperty("name").GetString()!)
                .ToList();
            Assert.Equal(new[] { "a_read", "ab_read", "b_read", "c_mutate" }, namesWithMutating);
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public void ProductionRegistry_SchemasAreSortedAndPromptHasNoToolNamesAndSortedCategories()
    {
        GlobalRegistry.SetAllowMutatingTools(false);
        try
        {
            var engine = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));
            var schemas = GlobalRegistry.Instance.AllSchemas();
            var schemaBytes = JsonSerializer.SerializeToUtf8Bytes(schemas);
            var prompt = engine.SystemPrompt;
            var promptBytes = Encoding.UTF8.GetByteCount(prompt);

            _output.WriteLine($"[M2 MEASURE] default(77): schemas={schemaBytes.Length} bytes, prompt={promptBytes} bytes");

            // (a) Production tool schemas are sorted by tool name.
            var schemaNames = JsonSerializer.SerializeToElement(schemas)
                .EnumerateArray()
                .Select(s => s.GetProperty("function").GetProperty("name").GetString()!)
                .ToList();
            Assert.Equal(schemaNames.OrderBy(n => n, StringComparer.Ordinal).ToList(), schemaNames);

            // (b) Consecutive reads reuse cached instances and match byte-for-byte.
            Assert.True(ReferenceEquals(schemas, GlobalRegistry.Instance.AllSchemas()));
            Assert.True(ReferenceEquals(prompt, engine.SystemPrompt));

            // (c) System prompt contains NO registered tool name (offered or gated).
            foreach (var toolName in GlobalRegistry.Instance.Names())
            {
                Assert.DoesNotContain(toolName, prompt, StringComparison.OrdinalIgnoreCase);
            }

            // Prompt includes sorted category list without the old duplicated bullet list.
            Assert.DoesNotContain("Key capabilities include:", prompt);
            Assert.Contains("diagnostic categories (", prompt);

            // Verify categories listed inside parentheses are sorted alphabetically.
            var match = System.Text.RegularExpressions.Regex.Match(prompt, @"diagnostic categories \(([^)]+)\)");
            Assert.True(match.Success, "SystemPrompt should include sorted category list in parentheses");
            var listedCategories = match.Groups[1].Value.Split(", ", StringSplitOptions.RemoveEmptyEntries);
            Assert.NotEmpty(listedCategories);
            Assert.Equal(listedCategories.OrderBy(c => c, StringComparer.Ordinal).ToArray(), listedCategories);

            // Also measure with mutating tools enabled (80 tools).
            var engineAll = new DebugEngine(TestHostFactory.HardeningConfig(c => c.AllowMutatingTools = true));
            var allSchemaBytes = JsonSerializer.SerializeToUtf8Bytes(GlobalRegistry.Instance.AllSchemas());
            var allPromptBytes = Encoding.UTF8.GetByteCount(engineAll.SystemPrompt);
            _output.WriteLine($"[M2 MEASURE] mutating-on(80): schemas={allSchemaBytes.Length} bytes, prompt={allPromptBytes} bytes");
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public void SystemPrompt_CacheReusesResultAndInvalidatesOnRegisterAndMutatingToggle()
    {
        GlobalRegistry.SetAllowMutatingTools(false);
        try
        {
            var reg = new ToolRegistry();
            reg.Register(DummyTool("get_redis_info"));
            reg.Register(DummyTool("get_cache_keys"));
            reg.Register(DummyTool("trigger_gc", mutating: true));

            var engine = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }), reg);

            var p1 = engine.SystemPrompt;
            var p2 = engine.SystemPrompt;
            Assert.True(ReferenceEquals(p1, p2), "SystemPrompt should reuse cached string when registry is unchanged");
            Assert.Contains("You have 2 tools available across 2 diagnostic categories (Cache, Redis).", p1);
            Assert.DoesNotContain("get_redis_info", p1);
            Assert.DoesNotContain("get_cache_keys", p1);
            Assert.DoesNotContain("trigger_gc", p1);

            // Registering a new tool invalidates the SystemPrompt cache.
            reg.Register(DummyTool("get_auth_config"));
            var pAfterRegister = engine.SystemPrompt;
            Assert.False(ReferenceEquals(p1, pAfterRegister), "Register must invalidate SystemPrompt cache");
            Assert.Contains("You have 3 tools available across 3 diagnostic categories (Cache, Redis, Security).", pAfterRegister);
            Assert.DoesNotContain("get_auth_config", pAfterRegister);

            // Toggling mutating tools invalidates the SystemPrompt cache.
            GlobalRegistry.SetAllowMutatingTools(true);
            var pAfterMutating = engine.SystemPrompt;
            Assert.False(ReferenceEquals(pAfterRegister, pAfterMutating), "Mutating toggle must invalidate SystemPrompt cache");
            Assert.Contains("You have 4 tools available across 4 diagnostic categories (Cache, Memory & GC, Redis, Security).", pAfterMutating);
            Assert.DoesNotContain("trigger_gc", pAfterMutating);
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    [Fact]
    public async Task ConsecutiveLlmRequests_HaveByteIdenticalSystemPromptAndToolsPrefix()
    {
        GlobalRegistry.SetAllowMutatingTools(false);
        var capturedBodies = new ConcurrentQueue<string>();
        var callCount = 0;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var mockLlm = builder.Build();
        mockLlm.MapPost("/chat/completions", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            capturedBodies.Enqueue(body);

            var n = Interlocked.Increment(ref callCount);
            ctx.Response.ContentType = "text/event-stream";
            if (n == 1)
            {
                // Round 1: request one read-only tool call so RunToolLoop executes a 2nd LLM round.
                var chunk = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new
                                    {
                                        index = 0,
                                        id = "call_1",
                                        type = "function",
                                        function = new { name = "get_runtime_info", arguments = "{}" },
                                    },
                                },
                            },
                            finish_reason = "tool_calls",
                        },
                    },
                });
                await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
            }
            else
            {
                var chunk = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new { content = "Done." },
                            finish_reason = "stop",
                        },
                    },
                });
                await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
            }
        });
        await mockLlm.StartAsync();

        try
        {
            var cfg = TestHostFactory.HardeningConfig(c =>
            {
                c.LLM.BaseUrl = mockLlm.Urls.First();
                c.LLM.Model = "test-model";
                c.LLM.ApiKey = "test-key";
                c.LLM.MaxToolRounds = 5;
            });
            var engine = new DebugEngine(cfg);

            string? err = null;
            var completed = false;
            await engine.ChatAsync("check runtime", "m2-prefix-session", new ChatCallback
            {
                OnError = e => err = e,
                OnComplete = () => completed = true,
            });

            Assert.Null(err);
            Assert.True(completed);
            Assert.Equal(2, capturedBodies.Count);

            var requests = capturedBodies.ToArray();
            using var doc1 = JsonDocument.Parse(requests[0]);
            using var doc2 = JsonDocument.Parse(requests[1]);

            var sys1 = doc1.RootElement.GetProperty("messages")[0].GetRawText();
            var sys2 = doc2.RootElement.GetProperty("messages")[0].GetRawText();
            var tools1 = doc1.RootElement.GetProperty("tools").GetRawText();
            var tools2 = doc2.RootElement.GetProperty("tools").GetRawText();

            Assert.True(tools1.Length > 1000, "Both rounds must send the full tool definitions");
            Assert.Equal(sys1, sys2);
            Assert.Equal(tools1, tools2);
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }
}
