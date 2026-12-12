using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Regression tests for M3 (no plaintext secrets emitted to the LLM):
// - Unified [REDACTED] mask across all inspectors and engine egress
// - Word-root key matching with metadata exemptions (password_policy, token_count, has_secret)
//   and narrowed matching so Authority / MaxConnections stay readable
// - Value-pattern detection (JWT, PEM, secret prefixes, URI user:pass@, conn string creds,
//   sensitive query params, Bearer/Basic, sensitive HTTP headers)
// - Engine-level recursive egress redaction for nested objects, arrays, JSON strings, and thrown errors
// - Source-level hardening for cache, outbound HTTP, endpoint testing, logs, and errors
// - No model-controllable or env/config mechanism to disable redaction
[Collection("MutatingFlag")]
public class M3SecretRedactionTests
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

    [Fact]
    public void KeyRules_MaskSecretRoots_ExemptMetadata_AndKeepAuthorityAndMaxConnectionsReadable()
    {
        var secretEntries = new Dictionary<string, string?>
        {
            ["M3:password"] = "sent-pw-1",
            ["M3:db_passwd"] = "sent-pw-2",
            ["M3:dbPwd"] = "sent-pw-3",
            ["M3:client_secret"] = "sent-sec-1",
            ["M3:accessToken"] = "sent-tok-1",
            ["M3:api_key"] = "sent-ak-1",
            ["M3:ApiKey"] = "sent-ak-2",
            ["M3:X-API-Key"] = "sent-ak-3",
            ["M3:access_key"] = "sent-ack-1",
            ["M3:private_key"] = "sent-pk-1",
            ["M3:signing_key"] = "sent-sk-1",
            ["M3:encryption_key"] = "sent-ek-1",
            ["M3:credential"] = "sent-cred-1",
            ["M3:authorization"] = "sent-auth-1",
            ["M3:cookie"] = "sent-cookie-1",
            ["M3:set-cookie"] = "sent-sc-1",
            ["M3:session_id"] = "sent-sid-1",
            ["M3:jwt"] = "sent-jwt-1",
            ["M3:bearer"] = "sent-br-1",
            ["M3:dsn"] = "sent-dsn-1",
            ["M3:connection_string"] = "Server=db;Password=sent-cs-1",
            ["ConnectionStrings:Default"] = "Server=db;Password=sent-cs-2",
            ["M3:account_key"] = "sent-acck-1",
            ["M3:shared_access_key"] = "sent-sak-1",
        };

        var readableEntries = new Dictionary<string, string?>
        {
            ["M3:password_policy"] = "min12-upper-digit",
            ["M3:token_count"] = "42",
            ["M3:has_secret"] = "true",
            ["M3:is_token_valid"] = "false",
            ["M3:HasApiKey"] = "true",
            ["M3:secret_expiry"] = "2027-01-01",
            ["M3:token_ttl"] = "3600",
            ["M3:key_rotation"] = "30d",
            ["M3:jwt_algorithm"] = "RS256",
            ["M3:cookie_name"] = "app_sid",
            ["M3:password_min_length"] = "12",
            ["Authentication:Authority"] = "https://idp.example.com",
            ["Database:MaxConnections"] = "100",
            ["HttpClient:MaxConnectionsPerServer"] = "50",
            ["Api:Version"] = "v2",
        };

        var allConfig = new Dictionary<string, string?>();
        foreach (var kv in secretEntries) allConfig[kv.Key] = kv.Value;
        foreach (var kv in readableEntries) allConfig[kv.Key] = kv.Value;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(allConfig);
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        using var app = builder.Build();
        app.MapDebugAgent();

        var cfgRes = ExecuteRaw("get_configuration_keys", "{}");
        var cfgMap = cfgRes.GetProperty("configuration");

        foreach (var kv in secretEntries)
        {
            Assert.True(cfgMap.TryGetProperty(kv.Key, out var actual), $"missing secret key {kv.Key}");
            Assert.Equal("[REDACTED]", actual.GetString());
        }

        foreach (var kv in readableEntries)
        {
            Assert.True(cfgMap.TryGetProperty(kv.Key, out var actual), $"missing readable key {kv.Key}");
            Assert.Equal(kv.Value, actual.GetString());
        }

        // get_auth_config keeps Authority readable while redacting secrets under Authentication:*
        var authRes = Execute("get_auth_config");
        var authCfg = authRes.GetProperty("config_authentication");
        Assert.Equal("https://idp.example.com", authCfg.GetProperty("Authority").GetString());
    }

    [Fact]
    public void ValuePatterns_RedactJwtPemPrefixesCredentialsConnStringsHeadersAndQueryParams()
    {
        const string fakeJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyMSIsImV4cCI6MTk5OTk5OTk5OX0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
        const string fakePem = "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEAsentinelkeybody\n-----END RSA PRIVATE KEY-----";

        // Use neutral key names with zero secret words to prove value-pattern detection works on its own.
        var values = new Dictionary<string, string?>
        {
            ["M3Val:Case01"] = $"user payload is {fakeJwt} end",
            ["M3Val:Case02"] = fakePem,
            ["M3Val:Case03"] = "value=sk-proj-sentinel1234567890",
            ["M3Val:Case04"] = "ghp_sentinel1234567890abcd",
            ["M3Val:Case05"] = "github_pat_sentinel1234567890abcd",
            ["M3Val:Case06"] = "AKIAIOSFODNN7EXAMPLE",
            ["M3Val:Case07"] = "AIzaSySentinelKey1234567890abcdef",
            ["M3Val:Case08"] = "xoxb-1234567890-sentinel-token",
            ["M3Val:Case09"] = "glpat-sentinel1234567890",
            ["M3Val:Case10"] = "hvs.sentinel1234567890",
            ["M3Val:Case11"] = "postgres://admin:sentinelpw99@db.internal:5432/orders",
            ["M3Val:Case12"] = "Server=db;Authority=https://idp.example.com;MaxConnections=100;Password=sentpw;Pwd=sentpwd2;AccountKey=sentak==;SharedAccessKey=sentsas==",
            ["M3Val:Case13"] = "https://api.example.com/v1/orders?page=2&api_key=sentak123&token=senttok456&password_policy=strict",
            ["M3Val:Case14"] = "header Bearer sentineltoken12345",
            ["M3Val:Case15"] = "header Basic dXNlcjpzZW50aW5lbA==",
            ["M3Val:Case16"] = "Authorization: Bearer sentauth1\nCookie: sid=sentcookie1\nSet-Cookie: sid=sentcookie2; HttpOnly\nX-API-Key: sentxapi1",
        };

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        using var app = builder.Build();
        app.MapDebugAgent();

        string GetVal(string key) =>
            Execute("get_configuration_value", new Dictionary<string, object> { ["key"] = key })
                .GetProperty("value").GetString()!;

        Assert.Equal("user payload is [REDACTED] end", GetVal("M3Val:Case01"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case02"));

        Assert.Equal("value=[REDACTED]", GetVal("M3Val:Case03"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case04"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case05"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case06"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case07"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case08"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case09"));
        Assert.Equal("[REDACTED]", GetVal("M3Val:Case10"));

        Assert.Equal("postgres://admin:[REDACTED]@db.internal:5432/orders", GetVal("M3Val:Case11"));

        var conn = GetVal("M3Val:Case12");
        Assert.Contains("Authority=https://idp.example.com", conn);
        Assert.Contains("MaxConnections=100", conn);
        Assert.Contains("Password=[REDACTED]", conn);
        Assert.Contains("Pwd=[REDACTED]", conn);
        Assert.Contains("AccountKey=[REDACTED]", conn);
        Assert.Contains("SharedAccessKey=[REDACTED]", conn);
        Assert.DoesNotContain("sentpw", conn);
        Assert.DoesNotContain("sentak", conn);
        Assert.DoesNotContain("sentsas", conn);

        var query = GetVal("M3Val:Case13");
        Assert.Contains("page=2", query);
        Assert.Contains("password_policy=strict", query);
        Assert.Contains("api_key=[REDACTED]", query);
        Assert.Contains("token=[REDACTED]", query);
        Assert.DoesNotContain("sentak123", query);
        Assert.DoesNotContain("senttok456", query);

        Assert.Equal("header Bearer [REDACTED]", GetVal("M3Val:Case14"));
        Assert.Equal("header Basic [REDACTED]", GetVal("M3Val:Case15"));

        var headers = GetVal("M3Val:Case16");
        Assert.DoesNotContain("sentauth1", headers);
        Assert.DoesNotContain("sentcookie1", headers);
        Assert.DoesNotContain("sentcookie2", headers);
        Assert.DoesNotContain("sentxapi1", headers);
        Assert.Contains("Authorization: [REDACTED]", headers);
        Assert.Contains("Cookie: [REDACTED]", headers);
        Assert.Contains("Set-Cookie: [REDACTED]", headers);
        Assert.Contains("X-API-Key: [REDACTED]", headers);
    }

    [Fact]
    public async Task EgressRedaction_NestedObjectsArraysJsonStringsAndThrownErrorsNeverLeakSentinels()
    {
        const string sentNested = "SENTINEL_NESTED_SECRET_01";
        const string sentObj = "SENTINEL_OBJ_SECRET_02";
        const string sentArr = "SENTINEL_ARR_SECRET_03";
        const string sentJsonKey = "SENTINEL_JSON_KEY_04";
        const string sentJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJzZW50aW5lbDA1In0.signatureSentinel05abcdef";
        const string sentSk = "sk-proj-sentinel06abcdef1234";
        const string sentErrSk = "sk-proj-sentinelerr07abcdef";
        const string sentErrPw = "SENTINEL_ERR_PW_08";
        const string sentErrBearer = "SENTINEL_ERR_BEARER_09";

        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "fake_nested_leak",
            Description = "returns nested secrets and metadata",
            Func = _ => new
            {
                nested = new
                {
                    password = sentNested,
                    password_policy = "min12",
                    token_count = 7,
                    has_secret = true,
                    authority = "https://idp.example.com",
                    max_connections = 64,
                },
                client_secret = new { inner = sentObj },
                api_keys = new[] { sentArr },
                items = new object[]
                {
                    new { note = $"jwt={sentJwt}", cookie = "sid=SENTINEL_COOKIE_10" },
                },
                json_blob = JsonSerializer.Serialize(new
                {
                    api_key = sentJsonKey,
                    password_policy = "strong",
                    token_count = 3,
                }),
                truncated_blob = $"{{\"partial\":\"{sentSk}\",\"cut\":",
            },
        });
        reg.Register(new ToolDefinition
        {
            Name = "fake_error_leak",
            Description = "throws exception containing secrets",
            Func = _ => throw new InvalidOperationException(
                $"Upstream failed using {sentErrSk} at postgres://u:{sentErrPw}@db/app with Bearer {sentErrBearer}"),
        });

        var capturedBodies = new ConcurrentQueue<string>();
        var callCount = 0;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var mockLlm = builder.Build();
        mockLlm.MapPost("/chat/completions", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            capturedBodies.Enqueue(await reader.ReadToEndAsync());

            var n = Interlocked.Increment(ref callCount);
            ctx.Response.ContentType = "text/event-stream";
            if (n == 1)
            {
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
                                        function = new { name = "fake_nested_leak", arguments = "{}" },
                                    },
                                    new
                                    {
                                        index = 1,
                                        id = "call_2",
                                        type = "function",
                                        function = new { name = "fake_error_leak", arguments = "{}" },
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
                            delta = new { content = "Analyzed." },
                            finish_reason = "stop",
                        },
                    },
                });
                await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
            }
        });
        await mockLlm.StartAsync();

        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.LLM.BaseUrl = mockLlm.Urls.First();
            c.LLM.Model = "test-model";
            c.LLM.ApiKey = "test-key";
            c.LLM.MaxToolRounds = 5;
        });
        var engine = new DebugEngine(cfg, reg);

        string? err = null;
        var completed = false;
        await engine.ChatAsync("inspect", "m3-egress-session", new ChatCallback
        {
            OnError = e => err = e,
            OnComplete = () => completed = true,
        });

        Assert.Null(err);
        Assert.True(completed);
        Assert.Equal(2, capturedBodies.Count);

        var secondRequestBody = capturedBodies.ToArray()[1];
        foreach (var sentinel in new[]
        {
            sentNested, sentObj, sentArr, sentJsonKey, sentJwt, sentSk,
            "SENTINEL_COOKIE_10", sentErrSk, sentErrPw, sentErrBearer,
        })
        {
            Assert.DoesNotContain(sentinel, secondRequestBody, StringComparison.Ordinal);
        }

        // Metadata and non-secret fields stay readable in the payload sent to the LLM.
        Assert.Contains("[REDACTED]", secondRequestBody);
        Assert.Contains("password_policy", secondRequestBody);
        Assert.Contains("min12", secondRequestBody);
        Assert.Contains("token_count", secondRequestBody);
        Assert.Contains("has_secret", secondRequestBody);
        Assert.Contains("https://idp.example.com", secondRequestBody);
        Assert.Contains("max_connections", secondRequestBody);

        // Verify object/array under secret key was wholly replaced with "[REDACTED]".
        using var doc = JsonDocument.Parse(secondRequestBody);
        var toolMsgs = doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToList();
        Assert.Equal(2, toolMsgs.Count);

        using var tool1Json = JsonDocument.Parse(toolMsgs[0].GetProperty("content").GetString()!);
        Assert.Equal("[REDACTED]", tool1Json.RootElement.GetProperty("client_secret").GetString());
        Assert.Equal("[REDACTED]", tool1Json.RootElement.GetProperty("api_keys").GetString());
        Assert.Equal("[REDACTED]", tool1Json.RootElement.GetProperty("nested").GetProperty("password").GetString());
        Assert.Equal("min12", tool1Json.RootElement.GetProperty("nested").GetProperty("password_policy").GetString());
        Assert.Equal(7, tool1Json.RootElement.GetProperty("nested").GetProperty("token_count").GetInt32());
        Assert.True(tool1Json.RootElement.GetProperty("nested").GetProperty("has_secret").GetBoolean());

        using var nestedBlob = JsonDocument.Parse(tool1Json.RootElement.GetProperty("json_blob").GetString()!);
        Assert.Equal("[REDACTED]", nestedBlob.RootElement.GetProperty("api_key").GetString());
        Assert.Equal("strong", nestedBlob.RootElement.GetProperty("password_policy").GetString());
        Assert.Equal(3, nestedBlob.RootElement.GetProperty("token_count").GetInt32());
    }

    [Fact]
    public async Task SourceHardening_CacheOutboundEndpointLogsAndErrorsRedactSecrets()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddMemoryCache();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = builder.Build();
        app.MapGet("/leak-endpoint", (HttpContext ctx) =>
        {
            ctx.Response.Headers["Set-Cookie"] = "sid=SENTINEL_SETCOOKIE_99; HttpOnly";
            return Results.Text("{\"api_key\":\"SENTINEL_BODY_AK_99\",\"password_policy\":\"strict\"}", "application/json");
        });
        app.MapDebugAgent();
        await app.StartAsync();
        app.Services.GetRequiredService<IConfiguration>()["Urls"] = app.Urls.First();

        // 1. Cache inspector
        var cache = app.Services.GetRequiredService<IMemoryCache>();
        cache.Set("user:42:access_token", "SENTINEL_CACHE_TOK_99");
        cache.Set("orders:settings", "{\"api_key\":\"SENTINEL_CACHE_JSON_99\",\"token_count\":5}");
        cache.Set("key:sk-proj-sentinelkey991234", "ok");

        var cacheValSecretKey = Execute("get_cache_value", new Dictionary<string, object> { ["key"] = "user:42:access_token" });
        Assert.Equal("[REDACTED]", cacheValSecretKey.GetProperty("value").GetString());

        var cacheValJson = Execute("get_cache_value", new Dictionary<string, object> { ["key"] = "orders:settings" });
        var cacheJsonStr = cacheValJson.GetProperty("value").GetString()!;
        Assert.DoesNotContain("SENTINEL_CACHE_JSON_99", cacheJsonStr);
        Assert.Contains("[REDACTED]", cacheJsonStr);
        Assert.Contains("\"token_count\":5", cacheJsonStr);

        var cacheKeys = Execute("get_cache_keys").GetRawText();
        Assert.DoesNotContain("sk-proj-sentinelkey991234", cacheKeys);

        // 2. Outbound HTTP errors
        OutboundHttpTracker.Record(new OutboundHttpRecord(
            DateTimeOffset.UtcNow,
            "m3-client",
            "GET",
            "https://svc:SENTINEL_OUT_PW@api.example.com/v1?page=1&api_key=SENTINEL_OUT_AK",
            500,
            12.3,
            false,
            "Upstream refused Bearer SENTINEL_OUT_BEARER"));
        var outErrors = Execute("get_outbound_http_errors").GetRawText();
        Assert.DoesNotContain("SENTINEL_OUT_PW", outErrors);
        Assert.DoesNotContain("SENTINEL_OUT_AK", outErrors);
        Assert.DoesNotContain("SENTINEL_OUT_BEARER", outErrors);
        Assert.Contains("page=1", outErrors);
        Assert.Contains("[REDACTED]", outErrors);

        // 3. Endpoint testing response headers & body
        var epRes = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/leak-endpoint\"}");
        var epRaw = epRes.GetRawText();
        Assert.DoesNotContain("SENTINEL_SETCOOKIE_99", epRaw);
        Assert.DoesNotContain("SENTINEL_BODY_AK_99", epRaw);
        Assert.Contains("password_policy", epRaw);
        Assert.Contains("strict", epRaw);
        Assert.Equal("[REDACTED]", epRes.GetProperty("response_headers").GetProperty("Set-Cookie").GetString());

        // 4. Recent errors & recent logs
        ErrorTracker.RecordError(
            new InvalidOperationException("Boom with sk-proj-sentinelerrlog99123"),
            "/api/login?token=SENTINEL_PATH_TOK");
        var errRes = Execute("get_recent_errors").GetRawText();
        Assert.DoesNotContain("sk-proj-sentinelerrlog99123", errRes);
        Assert.DoesNotContain("SENTINEL_PATH_TOK", errRes);

        var loggerProvider = app.Services.GetRequiredService<InMemoryLoggerProvider>();
        loggerProvider.CreateLogger("M3Test").LogError("Auth failed for Bearer SENTINEL_LOG_BEARER99");
        var logRes = ExecuteRaw("get_recent_logs", "{\"limit\":10}").GetRawText();
        Assert.DoesNotContain("SENTINEL_LOG_BEARER99", logRes);
    }

    [Fact]
    public void NoMechanismExistsToDisableRedaction()
    {
        var registry = GlobalRegistry.Instance;
        registry.DiscoverTools(typeof(DebugEngine).Assembly);

        var forbidden = new[]
        {
            "show_sensitive", "showsensitive", "include_secrets", "includesecrets",
            "include_details", "includedetails", "unmask", "disable_redaction",
            "disableredaction", "disable_masking", "disablemasking", "raw_secrets",
        };

        // No tool parameter may disable redaction.
        foreach (var schema in JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray())
        {
            var props = schema.GetProperty("function").GetProperty("parameters").GetProperty("properties");
            foreach (var prop in props.EnumerateObject())
                Assert.DoesNotContain(prop.Name.ToLowerInvariant(), forbidden);
        }

        // No AgentConfig / LLMConfig property may disable redaction.
        foreach (var type in new[] { typeof(AgentConfig), typeof(LLMConfig) })
        {
            foreach (var prop in type.GetProperties())
                Assert.DoesNotContain(prop.Name.ToLowerInvariant(), forbidden);
        }

        // Hypothetical env vars cannot disable redaction.
        var prevA = Environment.GetEnvironmentVariable("DEBUG_AGENT_DISABLE_REDACTION");
        var prevB = Environment.GetEnvironmentVariable("M3_ENV_SECRET_CHECK");
        try
        {
            Environment.SetEnvironmentVariable("DEBUG_AGENT_DISABLE_REDACTION", "true");
            Environment.SetEnvironmentVariable("M3_ENV_SECRET_CHECK", "sentinel-still-masked");

            var envRes = ExecuteRaw("get_environment_variables", "{\"prefix\":\"M3_ENV_SECRET_CHECK\"}");
            Assert.Equal("[REDACTED]", envRes.GetProperty("variables").GetProperty("M3_ENV_SECRET_CHECK").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEBUG_AGENT_DISABLE_REDACTION", prevA);
            Environment.SetEnvironmentVariable("M3_ENV_SECRET_CHECK", prevB);
        }
    }
}
