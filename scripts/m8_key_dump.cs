// M8 rule K9: key dump of the contracted tools of dotnet-debug-agent. Not shipped with the package.
//
// scripts/m8_key_dump.sh copies this file into the test project as ZzM8KeyDump.cs, runs only that class
// with M8_CONTRACTS and DEBUG_AGENT_KEYS_OUT set, prints the file it wrote, and removes the copy again.
//
// Every contracted tool this port has runs once with the sample_args of its contract (or {}), through the
// path the engine uses: DebugEngine.ChatAsync -> ToolRegistry (M5 timeout) -> M3 redaction -> M6 budget ->
// the tool message the model receives. A local mock model asks for exactly that one call and then ends the
// turn. The top-level keys of that tool message go into {"<tool name in this port>": ["key", ...]}; a tool
// that is not registered or did not answer is null. The names are this port's own names (the contract
// get_log_buffer is get_recent_logs here, through the contract's aliases).
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

public class ZzM8KeyDump
{
    private const string Repo = "dotnet-debug-agent";
    private const string Marker = "m8-key-dump ";

    [Fact]
    public async Task Dump()
    {
        var contractsPath = Environment.GetEnvironmentVariable("M8_CONTRACTS")
            ?? throw new InvalidOperationException("M8_CONTRACTS is not set (path to docs/design/probes/m8/contracts.json)");
        var outPath = Environment.GetEnvironmentVariable("DEBUG_AGENT_KEYS_OUT")
            ?? throw new InvalidOperationException("DEBUG_AGENT_KEYS_OUT is not set (file to write)");
        // Optional: gaps.json, for a tool the port has to add before the contract's port list names it.
        var gapsPath = Environment.GetEnvironmentVariable("M8_GAPS");

        var owned = new SortedDictionary<string, (string LocalName, string Args)>(StringComparer.Ordinal);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(contractsPath)))
        {
            foreach (var tool in doc.RootElement.EnumerateObject())
            {
                if (tool.Name.StartsWith('_')) continue;
                var contract = tool.Value;
                var ports = contract.GetProperty("ports").EnumerateArray().Select(p => p.GetString());
                if (!ports.Contains(Repo)) continue;
                Add(owned, tool.Name, contract);
            }
        }
        if (!string.IsNullOrEmpty(gapsPath) && File.Exists(gapsPath))
        {
            using var gaps = JsonDocument.Parse(await File.ReadAllTextAsync(gapsPath));
            if (gaps.RootElement.TryGetProperty(Repo, out var list))
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(contractsPath));
                foreach (var name in list.EnumerateArray())
                {
                    if (doc.RootElement.TryGetProperty(name.GetString()!, out var contract)) Add(owned, name.GetString()!, contract);
                }
            }
        }

        var captured = new ConcurrentQueue<string>();
        await using var llm = await StartMockLlmAsync(captured);

        var cfg = AgentConfig.FromEnvironment();
        cfg.LLM.BaseUrl = llm.Urls.First();
        cfg.LLM.Model = "m8-key-dump";
        cfg.LLM.ApiKey = "m8-key-dump";
        cfg.LLM.MaxToolRounds = 5;
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        var engine = new DebugEngine(cfg, registry);

        var results = new SortedDictionary<string, List<string>?>(StringComparer.Ordinal);
        foreach (var (name, (localName, args)) in owned)
        {
            if (registry.Get(localName) == null)
            {
                Console.Error.WriteLine($"{localName}: not in the registry");
                results[localName] = null;
                continue;
            }

            captured.Clear();
            List<string>? keys = null;
            try
            {
                await engine.ChatAsync(Marker + JsonSerializer.Serialize(new { name = localName, arguments = args }),
                    "m8-keys-" + localName, new ChatCallback()).ConfigureAwait(false);
                // The tool message is in the first request the model got after the tool ran.
                keys = captured.Skip(1).Select(ToolMessageOf).FirstOrDefault(m => m != null) is { } message
                    ? TopLevelKeys(message)
                    : null;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{localName}: no result ({e.GetType().Name}: {e.Message})");
            }
            results[localName] = keys;
            Console.Error.WriteLine($"{localName} ({name}): {(keys == null ? "null" : $"{keys.Count} keys")}");
        }

        var json = JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true, Encoder = ToolResultFormatter.Encoder });
        var directory = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(outPath, json + "\n", new UTF8Encoding(false)).ConfigureAwait(false);
    }

    private static void Add(SortedDictionary<string, (string, string)> owned, string name, JsonElement contract)
    {
        var localName = contract.TryGetProperty("aliases", out var aliases) && aliases.TryGetProperty(Repo, out var alias)
            ? alias.GetString()!
            : name;
        var args = contract.TryGetProperty("sample_args", out var sample) && sample.ValueKind == JsonValueKind.Object
            ? sample.GetRawText()
            : "{}";
        owned[name] = (localName, args);
    }

    // The content of the first message with the role "tool" in a request body, or null.
    private static string? ToolMessageOf(string requestBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(requestBody);
            foreach (var message in doc.RootElement.GetProperty("messages").EnumerateArray())
            {
                if (message.GetProperty("role").GetString() == "tool")
                    return message.GetProperty("content").GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    // Top-level keys of the tool message as the model receives it; null when it is not JSON, an empty
    // list when the JSON is not an object (a string, a number, an array).
    private static List<string>? TopLevelKeys(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.EnumerateObject().Select(p => p.Name).ToList()
                : new List<string>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A mock model that asks for the one tool call named in the user message ("m8-key-dump {name, arguments}")
    // and ends the turn with text once a tool message is in the history.
    private static async Task<WebApplication> StartMockLlmAsync(ConcurrentQueue<string> captured)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/chat/completions", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            captured.Enqueue(body);
            ctx.Response.ContentType = "text/event-stream";

            string chunk;
            using (var request = JsonDocument.Parse(body))
            {
                var last = request.RootElement.GetProperty("messages").EnumerateArray().Last();
                var text = last.GetProperty("role").GetString() == "user" ? last.GetProperty("content").GetString() : null;
                if (text is not null && text.StartsWith(Marker, StringComparison.Ordinal))
                {
                    using var call = JsonDocument.Parse(text[Marker.Length..]);
                    chunk = JsonSerializer.Serialize(new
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
                                            id = "m8_keys_1",
                                            type = "function",
                                            function = new
                                            {
                                                name = call.RootElement.GetProperty("name").GetString(),
                                                arguments = call.RootElement.GetProperty("arguments").GetString(),
                                            },
                                        },
                                    },
                                },
                                finish_reason = "tool_calls",
                            },
                        },
                    });
                }
                else
                {
                    chunk = JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { delta = new { content = "Done." }, finish_reason = "stop" } },
                    });
                }
            }
            await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
        });
        await app.StartAsync();
        return app;
    }
}
