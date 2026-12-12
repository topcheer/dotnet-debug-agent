using System.Net;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DebugAgent.Tests;

/// <summary>
/// Builds an in-memory host with the agent mapped. Configs are built in code (never from
/// the environment) and no test sends a request that reaches a real LLM.
/// </summary>
internal static class TestHostFactory
{
    public const string Key = "secret";

    /// <summary>
    /// Deterministic config with a tiny body limit so the hardening paths can be
    /// exercised without touching an LLM.
    /// </summary>
    public static AgentConfig HardeningConfig(Action<AgentConfig>? mutate = null)
    {
        var cfg = new AgentConfig
        {
            Enabled = true,
            BasePath = "/agent",
            ApiKey = "",
            CorsOrigin = "*",
            MaxSessions = 0,
            SessionTtlSeconds = 0,
            MaxHistoryMessages = 0,
            MaxBodyBytes = 64,
            RateLimitPerMinute = 0,
            LLM = new LLMConfig { MaxToolRounds = 1 },
        };
        mutate?.Invoke(cfg);
        return cfg;
    }

    public static async Task<AgentApp> CreateAsync(
        Action<AgentConfig>? mutate = null,
        string? basePath = null,
        IPAddress? peerIp = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddDebugAgent(HardeningConfig(mutate));

        var app = builder.Build();
        if (peerIp != null)
        {
            app.Use(async (ctx, next) =>
            {
                ctx.Connection.RemoteIpAddress = peerIp;
                await next();
            });
        }
        app.MapDebugAgent(basePath);
        await app.StartAsync();
        return new AgentApp(app, app.GetTestClient());
    }

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string uri,
        string? body = null,
        Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body != null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        configure?.Invoke(request);
        return await client.SendAsync(request);
    }

    public static async Task<string> ErrorAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString() ?? "";
    }

    // A body larger than the 64-byte test limit.
    public static string OversizedBody() => "{\"sessionId\":\"" + new string('x', 200) + "\"}";
}

internal sealed class AgentApp(WebApplication app, HttpClient client) : IAsyncDisposable
{
    public HttpClient Client { get; } = client;

    /// <summary>The host, for tests that drive its lifecycle (StopAsync) explicitly.</summary>
    internal WebApplication App => app;

    public ValueTask DisposeAsync() => app.DisposeAsync();
}
