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
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Regression tests for M4 (client IP resolution & trusted proxies) and M3 rule 9 (redaction identity).
[Collection("MutatingFlag")]
public class M4ClientIpAndIdentityTests
{
    private static async Task<AgentApp> CreateHostWithPeerAsync(
        IPAddress peerIp,
        Action<AgentConfig>? mutate = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(mutate));

        var app = builder.Build();
        // Inject a deterministic direct-peer RemoteIpAddress before the agent middleware runs.
        app.Use(async (ctx, next) =>
        {
            ctx.Connection.RemoteIpAddress = peerIp;
            await next();
        });
        app.MapDebugAgent();
        await app.StartAsync();
        return new AgentApp(app, app.GetTestClient());
    }

    [Fact]
    public void ClientIp_PublicPeerWithSpoofedXff_IgnoresHeader()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4";

        Assert.Equal("198.51.100.7", RequestGuard.ClientIp(ctx.Request));
    }

    [Fact]
    public void ClientIp_LoopbackPeerWithTwoHops_PicksRightmostUntrusted()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4, 5.6.7.8";

        Assert.Equal("5.6.7.8", RequestGuard.ClientIp(ctx.Request));
    }

    [Fact]
    public void ClientIp_PrivatePeerSkipsTrustedProxyHopsRightToLeft()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4, 10.0.0.1";

        Assert.Equal("1.2.3.4", RequestGuard.ClientIp(ctx.Request));
    }

    [Fact]
    public void ClientIp_InvalidEntryInXffStopsAndUsesLastValid()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4, not-an-ip, 10.0.0.1";

        Assert.Equal("10.0.0.1", RequestGuard.ClientIp(ctx.Request));
    }

    [Fact]
    public void ClientIp_HandlesIpv6BracketsPortAndZoneId()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        ctx.Request.Headers["X-Forwarded-For"] = "[2001:db8::9%eth0]:443, [::1]:1234";

        Assert.Equal("2001:db8::9", RequestGuard.ClientIp(ctx.Request));
    }

    [Fact]
    public async Task RateLimit_ThroughMiddleware_IsolatesClientsBehindTrustedProxyAndBlocksSpoofing()
    {
        // 1. Behind a trusted loopback proxy: two real clients get separate budgets,
        //    while spoofing the left side of X-Forwarded-For cannot gain extra budget.
        await using (var agent = await CreateHostWithPeerAsync(IPAddress.Loopback, c => c.RateLimitPerMinute = 2))
        {
            // Client A with different spoofed left-side entries: rightmost untrusted is always 198.51.100.10.
            var r1 = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "9.9.9.1, 198.51.100.10"));
            var r2 = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "9.9.9.2, 198.51.100.10"));
            var r3 = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "9.9.9.3, 198.51.100.10"));

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r1.StatusCode);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r2.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);

            // Client B through the same proxy gets its own budget.
            var otherClient = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "198.51.100.20"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, otherClient.StatusCode);
        }

        // 2. Direct public peer: spoofing X-Forwarded-For is completely ignored and cannot bypass rate limit.
        await using (var directAgent = await CreateHostWithPeerAsync(IPAddress.Parse("198.51.100.50"), c => c.RateLimitPerMinute = 2))
        {
            var d1 = await TestHostFactory.SendAsync(directAgent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "9.9.9.1"));
            var d2 = await TestHostFactory.SendAsync(directAgent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "9.9.9.2"));
            var d3 = await TestHostFactory.SendAsync(directAgent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "9.9.9.3"));

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, d1.StatusCode);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, d2.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, d3.StatusCode);
        }
    }

    [Fact]
    public void SecretMasker_RedactJson_IsIdentityForSecretFreeData_AndExecutePreservesStrongTypes()
    {
        // Includes non-ASCII, '+'/'<', decimal trailing zeros, scientific notation, nested JSON string, and specific key order.
        const string input = "{\"z_key\":1.50,\"a_key\":1e5,\"label\":\"中文 a+b <ok>\",\"nested\":{\"b\":2,\"a\":true,\"empty\":null},\"embedded\":\"{\\\"k2\\\":2,\\\"k1\\\":\\\"plain\\\"}\"}";

        var output = SecretMasker.RedactJson(input);

        // Identity: exact byte-for-byte match and same string reference when nothing was redacted.
        Assert.Equal(input, output);
        Assert.True(ReferenceEquals(input, output), "RedactJson should return the exact input string reference when no redaction occurs");

        // Strong CLR types returned by tools through ToolRegistry.Execute remain unchanged.
        var reg = new ToolRegistry();
        var originalMap = new Dictionary<string, int> { ["ESTABLISHED"] = 12, ["TIME_WAIT"] = 3 };
        var originalList = new List<string> { "alpha", "beta" };
        reg.Register(new ToolDefinition
        {
            Name = "typed_tool",
            Description = "returns strongly typed containers",
            Func = _ => new TypedResult(originalMap, originalList, 42),
        });

        var result = reg.Execute("typed_tool", new Dictionary<string, object>());
        var typed = Assert.IsType<TypedResult>(result);
        Assert.IsType<Dictionary<string, int>>(typed.ByState);
        Assert.Same(originalMap, typed.ByState);
        Assert.IsType<List<string>>(typed.Tags);
        Assert.Same(originalList, typed.Tags);
        Assert.Equal(42, typed.Count);
    }

    [Fact]
    public void ClientIp_NoHeaders_ReturnsPeerAddress()
    {
        var headers = new HeaderDictionary();
        Assert.Equal("203.0.113.42", ClientIpResolver.Resolve(IPAddress.Parse("203.0.113.42"), headers));
        Assert.Equal("127.0.0.1", ClientIpResolver.Resolve(IPAddress.Loopback, headers));
        Assert.Equal("10.0.0.2", ClientIpResolver.Resolve(IPAddress.Parse("::ffff:10.0.0.2"), headers));
        Assert.Equal("", ClientIpResolver.Resolve(null, headers));
    }

    [Fact]
    public void ClientIp_IgnoresNonXffForwardingHeadersEvenFromTrustedPeer()
    {
        var headers = new HeaderDictionary
        {
            ["X-Real-IP"] = "1.2.3.4",
            ["CF-Connecting-IP"] = "5.6.7.8",
        };

        Assert.Equal("127.0.0.1", ClientIpResolver.Resolve(IPAddress.Loopback, headers));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.99.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("192.167.1.1", false)]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fe80::1%eth0", true)]
    [InlineData("::ffff:10.0.0.2", true)]
    [InlineData("203.0.113.10", false)]
    [InlineData("2001:db8::1", false)]
    public void DefaultTrustedProxyRanges_CoverLoopbackAndPrivateOnly(string ipText, bool expected)
    {
        Assert.True(ClientIpResolver.TryParseIp(ipText, out var ip));
        Assert.Equal(expected, ClientIpResolver.IsTrustedProxy(ip));
    }

    [Fact]
    public async Task TrustedProxiesAllowlist_WorksForIpCidrConfigEnvAndMiddleware()
    {
        var peer = IPAddress.Parse("203.0.113.10");
        var headers = new HeaderDictionary { ["X-Forwarded-For"] = "198.51.100.7" };

        // Empty list: public peer is NOT trusted, XFF ignored.
        Assert.Equal("203.0.113.10", ClientIpResolver.Resolve(peer, headers, TrustedProxyList.Empty));

        // Explicit IP: peer IS trusted, XFF honoured.
        var byIp = TrustedProxyList.Parse("203.0.113.10");
        Assert.Equal("198.51.100.7", ClientIpResolver.Resolve(peer, headers, byIp));

        // Semicolon/comma CIDR list (including non-zero host bits & IPv6 CIDR).
        var byCidr = TrustedProxyList.Parse("198.51.100.99/24; 203.0.113.10/24, 2001:db8::/32, invalid-entry");
        Assert.Equal(3, byCidr.Count);
        Assert.Equal("198.51.100.7", ClientIpResolver.Resolve(IPAddress.Parse("203.0.113.55"), headers, byCidr));

        // Env var & IConfiguration binding.
        var prevA = Environment.GetEnvironmentVariable("DEBUG_AGENT_TRUSTED_PROXIES");
        var prevB = Environment.GetEnvironmentVariable("DEBUG_AGENT__TRUSTED_PROXIES");
        try
        {
            Environment.SetEnvironmentVariable("DEBUG_AGENT__TRUSTED_PROXIES", null);
            Environment.SetEnvironmentVariable("DEBUG_AGENT_TRUSTED_PROXIES", "203.0.113.10");
            Assert.Equal("203.0.113.10", AgentConfig.FromEnvironment().TrustedProxies);

            Environment.SetEnvironmentVariable("DEBUG_AGENT__TRUSTED_PROXIES", "203.0.113.0/24");
            Assert.Equal("203.0.113.0/24", AgentConfig.FromEnvironment().TrustedProxies);

            Environment.SetEnvironmentVariable("DEBUG_AGENT_TRUSTED_PROXIES", null);
            Environment.SetEnvironmentVariable("DEBUG_AGENT__TRUSTED_PROXIES", null);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DebugAgent:TrustedProxies"] = "203.0.113.10;2001:db8::/32" })
                .Build();
            var services = new ServiceCollection();
            services.AddDebugAgent(config);
            Assert.Equal("203.0.113.10;2001:db8::/32", services.BuildServiceProvider().GetRequiredService<AgentConfig>().TrustedProxies);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEBUG_AGENT_TRUSTED_PROXIES", prevA);
            Environment.SetEnvironmentVariable("DEBUG_AGENT__TRUSTED_PROXIES", prevB);
        }

        // End-to-end middleware path with DEBUG_AGENT_TRUSTED_PROXIES=203.0.113.10:
        // two clients behind public proxy 203.0.113.10 get separate rate-limit budgets.
        await using var agent = await CreateHostWithPeerAsync(peer, c =>
        {
            c.RateLimitPerMinute = 1;
            c.TrustedProxies = "203.0.113.10";
        });
        var c1a = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
            TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "198.51.100.7"));
        var c1b = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
            TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "198.51.100.7"));
        var c2 = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
            TestHostFactory.OversizedBody(), req => req.Headers.Add("X-Forwarded-For", "198.51.100.8"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, c1a.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, c1b.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, c2.StatusCode);
    }

    private sealed record TypedResult(Dictionary<string, int> ByState, List<string> Tags, int Count);
}
