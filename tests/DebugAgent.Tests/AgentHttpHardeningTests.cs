using System.Net;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DebugAgent.Tests;

public class AgentHttpHardeningTests
{
    // ── Enabled ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task DisabledAgentIsNotMappedAndAnswers404()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.Enabled = false);

        foreach (var path in new[] { "/agent", "/agent/api/health", "/agent/api/tools" })
        {
            var response = await agent.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        // Even OPTIONS (which normally short-circuits to 204) is not handled.
        var options = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Options, "/agent/api/chat");
        Assert.Equal(HttpStatusCode.NotFound, options.StatusCode);
    }

    [Fact]
    public async Task EnabledAgentServesUiAndHealth()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        var ui = await agent.Client.GetAsync("/agent");
        Assert.Equal(HttpStatusCode.OK, ui.StatusCode);
        Assert.Equal("text/html", ui.Content.Headers.ContentType?.MediaType);

        var health = await agent.Client.GetAsync("/agent/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    // ── Auth ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task KeyConfiguredRequiresItOnUiAndEveryApiRoute()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.ApiKey = TestHostFactory.Key);

        var checks = new (HttpMethod Method, string Path, string? Body, string? Header, string? Value)[]
        {
            (HttpMethod.Get, "/agent", null, null, null),
            (HttpMethod.Get, "/agent/api/health", null, null, null),
            (HttpMethod.Get, "/agent/api/tools", null, null, null),
            (HttpMethod.Post, "/agent/api/clear", "{\"sessionId\":\"x\"}", null, null),
            (HttpMethod.Post, "/agent/api/chat", "{\"message\":\"hi\"}", null, null),
            // Wrong key on each channel
            (HttpMethod.Get, "/agent/api/health", null, "Authorization", "Bearer wrong"),
            (HttpMethod.Get, "/agent/api/health", null, "X-API-Key", "wrong"),
            (HttpMethod.Get, "/agent/api/health?api_key=wrong", null, null, null),
            // Malformed scheme is not accepted either
            (HttpMethod.Get, "/agent/api/health", null, "Authorization", "Basic secret"),
        };

        foreach (var check in checks)
        {
            var response = await TestHostFactory.SendAsync(agent.Client, check.Method, check.Path, check.Body, request =>
            {
                if (check.Header != null) request.Headers.Add(check.Header, check.Value);
            });

            Assert.True(
                response.StatusCode == HttpStatusCode.Unauthorized,
                $"{check.Method} {check.Path} ({check.Header}: {check.Value}) = {(int)response.StatusCode}, want 401");
            Assert.Equal("unauthorized", await TestHostFactory.ErrorAsync(response));
        }
    }

    [Fact]
    public async Task KeyConfiguredAcceptsBearerHeaderXApiKeyAndQuery()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.ApiKey = TestHostFactory.Key);

        var checks = new (string Path, string? Header, string? Value)[]
        {
            ("/agent/api/health", "Authorization", "Bearer " + TestHostFactory.Key),
            ("/agent/api/health", "X-API-Key", TestHostFactory.Key),
            ("/agent/api/health?api_key=" + TestHostFactory.Key, null, null),
            ("/agent?api_key=" + TestHostFactory.Key, null, null),
        };

        foreach (var check in checks)
        {
            var response = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Get, check.Path, null, request =>
            {
                if (check.Header != null) request.Headers.Add(check.Header, check.Value);
            });

            Assert.True(response.IsSuccessStatusCode,
                $"GET {check.Path} ({check.Header}: {check.Value}) = {(int)response.StatusCode}, want 2xx");
        }
    }

    [Fact]
    public async Task ChatUiSendsTheQueryKeyAsBearerOnEveryFetch()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.ApiKey = TestHostFactory.Key);

        var html = await agent.Client.GetStringAsync("/agent?api_key=" + TestHostFactory.Key);

        Assert.Contains("new URLSearchParams(location.search).get('api_key')", html);
        Assert.Contains("h['Authorization'] = 'Bearer ' + AGENT_KEY", html);
        // Both fetch calls must carry it, and they are the only two fetch calls.
        Assert.Matches("fetch\\(BASE_PATH \\+ '/api/clear', \\{\\s*method: 'POST', headers: agentHeaders\\(\\),", html);
        Assert.Matches("fetch\\(BASE_PATH \\+ '/api/chat', \\{\\s*method: 'POST',\\s*headers: agentHeaders\\(\\),", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, @"fetch\(BASE_PATH").Count);
        // No call sends a bare Content-Type header map any more.
        Assert.DoesNotContain("headers: {'Content-Type': 'application/json'}", html);
        Assert.DoesNotContain("headers: {'Content-Type':'application/json'}", html);
    }

    [Fact]
    public async Task EmptyKeyMeansNoAuth()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.ApiKey = "");

        Assert.Equal(HttpStatusCode.OK, (await agent.Client.GetAsync("/agent")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.Client.GetAsync("/agent/api/health")).StatusCode);

        // A stray wrong key does not lock anyone out when no key is configured.
        var wrong = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Get, "/agent/api/health", null,
            request => request.Headers.Add("X-API-Key", "wrong"));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
    }

    // ── CORS ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CorsWildcardWithoutAuthKeepsLegacyBehaviour()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        var response = await agent.Client.GetAsync("/agent/api/health");

        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("GET, POST, OPTIONS", response.Headers.GetValues("Access-Control-Allow-Methods").Single());
        Assert.Contains("X-API-Key", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
        Assert.False(response.Headers.Contains("Vary"));
    }

    [Fact]
    public async Task CorsWildcardIsDroppedOnceAuthIsEnabled()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.ApiKey = TestHostFactory.Key);

        var response = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Get, "/agent/api/health", null,
            request => request.Headers.Add("X-API-Key", TestHostFactory.Key));

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Methods"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Headers"));
    }

    [Fact]
    public async Task CorsExplicitOriginIsEchoedWithVary()
    {
        await using var agent = await TestHostFactory.CreateAsync(c =>
        {
            c.ApiKey = TestHostFactory.Key;
            c.CorsOrigin = "https://ops.example.com";
        });

        var response = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Get, "/agent/api/health", null,
            request => request.Headers.Add("X-API-Key", TestHostFactory.Key));

        Assert.Equal("https://ops.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.True(response.Headers.GetValues("Vary").Any(v => v.Split(',').Select(s => s.Trim()).Contains("Origin")),
            "Vary must include Origin");
        Assert.Contains("X-API-Key", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
        Assert.Contains("Authorization", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
    }

    [Fact]
    public async Task CorsPreflightNeedsNoCredentials()
    {
        await using var agent = await TestHostFactory.CreateAsync(c =>
        {
            c.ApiKey = TestHostFactory.Key;
            c.CorsOrigin = "https://ops.example.com";
        });

        var response = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Options, "/agent/api/chat");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("https://ops.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    // ── Body limits ──────────────────────────────────────────────────────────

    [Fact]
    public async Task OversizedBodyIsRejectedOnEveryPostEndpoint()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        foreach (var path in new[] { "/agent/api/chat", "/agent/api/clear" })
        {
            var response = await agent.Client.PostAsync(path, new StringContent(TestHostFactory.OversizedBody(), Encoding.UTF8, "application/json"));

            Assert.True(response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
                $"POST {path} oversized = {(int)response.StatusCode}, want 413");
            Assert.Equal("request body too large", await TestHostFactory.ErrorAsync(response));
        }
    }

    [Fact]
    public async Task OversizedChunkedBodyIsRejectedByTheBoundedRead()
    {
        // No Content-Length here: the limit has to be enforced while reading.
        await using var agent = await TestHostFactory.CreateAsync();
        using var content = new StreamContent(new NonSeekableStream(Encoding.UTF8.GetBytes(TestHostFactory.OversizedBody())));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/agent/api/clear") { Content = content };
        var response = await agent.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("request body too large", await TestHostFactory.ErrorAsync(response));
    }

    [Fact]
    public async Task BodyWithinTheLimitIsAccepted()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        var response = await agent.Client.PostAsync("/agent/api/clear", new StringContent("{\"sessionId\":\"ok\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task MalformedBodyIsRejected()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        var malformed = await agent.Client.PostAsync("/agent/api/clear", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        // Empty, non-object and wrongly typed bodies are equally invalid.
        foreach (var body in new[] { "", "[1,2]", "{\"sessionId\": 123}", "null" })
        {
            var response = await agent.Client.PostAsync("/agent/api/clear", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
                $"POST /api/clear with body '{body}' = {(int)response.StatusCode}, want 400");
        }

        var chat = await agent.Client.PostAsync("/agent/api/chat", new StringContent("{\"message\": 42}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, chat.StatusCode);
    }

    // ── Method ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task WrongMethodIsRejected()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await agent.Client.GetAsync("/agent/api/chat")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await agent.Client.GetAsync("/agent/api/clear")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed,
            (await agent.Client.PostAsync("/agent/api/health", new StringContent(""))).StatusCode);
    }

    // ── Rate limit ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ChatRateLimitPerClientIpCountsEveryAttempt()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.RateLimitPerMinute = 2);

        // Oversized bodies answer 413 but still consume budget — the limit runs
        // before the body is read.
        var expected = new[] { HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.TooManyRequests };
        for (var i = 0; i < expected.Length; i++)
        {
            var response = await agent.Client.PostAsync("/agent/api/chat",
                new StringContent(TestHostFactory.OversizedBody(), Encoding.UTF8, "application/json"));

            Assert.True(response.StatusCode == expected[i], $"request {i + 1} = {(int)response.StatusCode}, want {(int)expected[i]}");
        }

        var limited = await agent.Client.PostAsync("/agent/api/chat",
            new StringContent(TestHostFactory.OversizedBody(), Encoding.UTF8, "application/json"));
        Assert.Equal("rate limit exceeded, retry later", await TestHostFactory.ErrorAsync(limited));
    }

    [Fact]
    public async Task OtherClientIpHasItsOwnBudget()
    {
        // Requests arrive through a trusted loopback reverse proxy.
        await using var agent = await TestHostFactory.CreateAsync(c => c.RateLimitPerMinute = 2, peerIp: IPAddress.Loopback);

        for (var i = 0; i < 3; i++)
        {
            await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
                TestHostFactory.OversizedBody(), request => request.Headers.Add("X-Forwarded-For", "198.51.100.1"));
        }

        var other = await TestHostFactory.SendAsync(agent.Client, HttpMethod.Post, "/agent/api/chat",
            TestHostFactory.OversizedBody(), request => request.Headers.Add("X-Forwarded-For", "203.0.113.9"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, other.StatusCode);
    }

    [Fact]
    public async Task RateLimitIsNotAppliedToOtherEndpoints()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.RateLimitPerMinute = 1);

        for (var i = 0; i < 3; i++)
        {
            var response = await agent.Client.PostAsync("/agent/api/clear", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task ZeroRateLimitIsUnlimited()
    {
        await using var agent = await TestHostFactory.CreateAsync(c => c.RateLimitPerMinute = 0);

        for (var i = 0; i < 5; i++)
        {
            var response = await agent.Client.PostAsync("/agent/api/chat",
                new StringContent(TestHostFactory.OversizedBody(), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }
    }

    // ── Request guard unit tests ─────────────────────────────────────────────

    [Theory]
    [InlineData("10.0.0.2", "203.0.113.5, 10.0.0.1", "203.0.113.5")]
    [InlineData("10.0.0.2", "203.0.113.5", "203.0.113.5")]
    [InlineData("10.0.0.2", "", "10.0.0.2")]
    [InlineData("10.0.0.2", null, "10.0.0.2")]
    [InlineData("198.51.100.7", "203.0.113.5", "198.51.100.7")]
    public void ClientIpHonoursXffOnlyFromTrustedProxyPeers(string peer, string? forwarded, string expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwarded != null) ctx.Request.Headers["X-Forwarded-For"] = forwarded;

        Assert.Equal(expected, RequestGuard.ClientIp(ctx.Request));
    }

    [Fact]
    public void AuthorizationRequiresTheExactKey()
    {
        var ctx = new DefaultHttpContext();

        ctx.Request.Headers.Authorization = "Bearer " + new string('a', 100_000);
        Assert.False(RequestGuard.IsAuthorized(ctx.Request, TestHostFactory.Key), "different key of another length");
        Assert.True(RequestGuard.IsAuthorized(ctx.Request, new string('a', 100_000)), "same key, another length");

        // The Bearer token is trimmed (as in the Go agent), so surrounding
        // whitespace is tolerated; every other difference must be rejected.
        foreach (var presented in new[] { "secre", "secretx", "Secret", "SECRET" })
        {
            ctx.Request.Headers.Authorization = "Bearer " + presented;
            Assert.False(RequestGuard.IsAuthorized(ctx.Request, TestHostFactory.Key), $"'{presented}' must not match");
        }

        ctx.Request.Headers.Authorization = "Bearer " + TestHostFactory.Key + "\t";
        Assert.True(RequestGuard.IsAuthorized(ctx.Request, TestHostFactory.Key), "whitespace around the token is trimmed");
    }

    [Fact]
    public async Task EmptyStringIsNotAValidBody()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        var response = await agent.Client.PostAsync("/agent/api/clear", new StringContent("", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
