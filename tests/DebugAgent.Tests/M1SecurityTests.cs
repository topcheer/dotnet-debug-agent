using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Regression tests for M1 security & correctness audit:
// 1. Endpoint testing target validation (final URL loopback / DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS),
//    redirect blocking (no auto-redirect to unvalidated hosts), and response body read cap.
// 2. Consistent secret masking across environment, configuration, and auth config tools,
//    plus verifying no model-controllable unmasking parameter exists.
[Collection("MutatingFlag")]
public class M1SecurityTests
{
    private const int ExpectedMaxBodyReadBytes = 1024 * 1024;

    private static JsonElement Execute(string tool, Dictionary<string, object>? args = null)
    {
        var registry = GlobalRegistry.Instance;
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        return JsonSerializer.SerializeToElement(
            registry.Execute(tool, args ?? new Dictionary<string, object>()));
    }

    private static JsonElement ExecuteRaw(string tool, string jsonArgs) =>
        Execute(tool, JsonSerializer.Deserialize<Dictionary<string, object>>(jsonArgs) ?? new Dictionary<string, object>());

    private static string? Error(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("error", out var e) ? e.GetString() : null;

    [Fact]
    public async Task TestEndpoint_RejectsNonLoopbackResolvedUrl_AndRespectsAllowedHosts()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = builder.Build();
        app.MapGet("/ping", () => "pong");
        app.MapDebugAgent();
        await app.StartAsync();

        var config = app.Services.GetRequiredService<IConfiguration>();
        using var clearAllowed = new EnvironmentScope("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", null);
        using var clearAllowedDouble = new EnvironmentScope("DEBUG_AGENT__ENDPOINT_ALLOWED_HOSTS", null);

        // Non-loopback host in Urls must be rejected before any HTTP request is issued.
        config["Urls"] = "http://169.254.169.254:80";
        var metadata = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/latest/meta-data/\"}");
        Assert.Contains("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", Error(metadata) ?? "");
        Assert.False(metadata.TryGetProperty("status", out _));

        // Malformed base URL that concatenates with "/evil.com" into "http:/evil.com" (host evil.com) must be rejected.
        config["Urls"] = "http://";
        var malformed = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/evil.com\"}");
        Assert.Contains("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", Error(malformed) ?? "");
        Assert.False(malformed.TryGetProperty("status", out _));

        // Non-HTTP scheme must be rejected.
        config["Urls"] = "ftp://localhost:5000";
        var nonHttp = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/ping\"}");
        Assert.Contains("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", Error(nonHttp) ?? "");
        Assert.False(nonHttp.TryGetProperty("status", out _));

        // Userinfo / relative bypass attempt x@evil.com/ is rejected.
        config["Urls"] = app.Urls.First();
        var userInfoPath = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"x@evil.com/\"}");
        Assert.NotNull(Error(userInfoPath));
        Assert.False(userInfoPath.TryGetProperty("status", out _));

        // Loopback host succeeds.
        var ok = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/ping\"}");
        Assert.Null(Error(ok));
        Assert.Equal(200, ok.GetProperty("status").GetInt32());

        // Explicit allowlist allows matching non-loopback host (case-insensitive, exact match only).
        using var allowHost = new EnvironmentScope("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", "Allowed.Example.Invalid, 10.9.8.7 ");
        config["Urls"] = "http://other.example.invalid:9";
        var stillRejected = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/ping\"}");
        Assert.Contains("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", Error(stillRejected) ?? "");

        config["Urls"] = "http://sub.allowed.example.invalid:9";
        var subdomainRejected = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/ping\"}");
        Assert.Contains("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", Error(subdomainRejected) ?? "");

        config["Urls"] = "http://allowed.example.invalid:9";
        var allowedAttempt = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/ping\"}");
        // Passes host validation and reaches the HTTP layer (fails with DNS/connect error, not target rejection).
        Assert.DoesNotContain("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", Error(allowedAttempt) ?? "");
    }

    [Fact]
    public async Task BatchTestEndpoints_RejectsNonLoopbackTargetsAndBypassPaths()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = builder.Build();
        app.MapDebugAgent();

        var config = app.Services.GetRequiredService<IConfiguration>();
        using var clearAllowed = new EnvironmentScope("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", null);
        using var clearAllowedDouble = new EnvironmentScope("DEBUG_AGENT__ENDPOINT_ALLOWED_HOSTS", null);

        config["Urls"] = "http://169.254.169.254:80";

        // Even if expected_status is 0, a rejected target must fail with passed=false and target rejection error.
        var batch = ExecuteRaw("batch_test_endpoints",
            "{\"tests\":[{\"method\":\"GET\",\"path\":\"/latest/meta-data/\",\"expected_status\":0},{\"method\":\"GET\",\"path\":\"x@evil.com/\"}]}");
        Assert.Null(Error(batch));
        Assert.Equal(2, batch.GetProperty("total").GetInt32());
        Assert.Equal(0, batch.GetProperty("passed").GetInt32());

        var results = batch.GetProperty("results").EnumerateArray().ToList();
        Assert.False(results[0].GetProperty("passed").GetBoolean());
        Assert.Contains("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", results[0].GetProperty("error").GetString() ?? "");
        Assert.False(results[1].GetProperty("passed").GetBoolean());
        Assert.Contains("relative", results[1].GetProperty("error").GetString() ?? "");
    }

    [Fact]
    public async Task TestEndpoint_DoesNotFollowRedirects()
    {
        // Trap server that must NEVER be contacted via redirect.
        var trapHits = 0;
        var trapBuilder = WebApplication.CreateBuilder();
        trapBuilder.Logging.ClearProviders();
        trapBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var trapApp = trapBuilder.Build();
        trapApp.MapGet("/secret", () =>
        {
            Interlocked.Increment(ref trapHits);
            return "leaked-secret";
        });
        await trapApp.StartAsync();
        var trapUrl = trapApp.Urls.First();

        // Main app server whose endpoint issues a 302 redirect to the trap server.
        var appBuilder = WebApplication.CreateBuilder();
        appBuilder.Logging.ClearProviders();
        appBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        appBuilder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = appBuilder.Build();
        app.MapGet("/redirect", () => Results.Redirect($"{trapUrl}/secret"));
        app.MapDebugAgent();
        await app.StartAsync();
        app.Services.GetRequiredService<IConfiguration>()["Urls"] = app.Urls.First();

        var res = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/redirect\"}");
        Assert.Null(Error(res));
        Assert.Equal(302, res.GetProperty("status").GetInt32());
        Assert.Equal(0, Volatile.Read(ref trapHits));
    }

    [Fact]
    public async Task TestEndpoint_CapsResponseBodyRead()
    {
        const int totalBytesToServe = 3 * 1024 * 1024; // 3 MiB > 1 MiB cap
        var appBuilder = WebApplication.CreateBuilder();
        appBuilder.Logging.ClearProviders();
        appBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        appBuilder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        await using var app = appBuilder.Build();
        app.MapGet("/huge", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/plain";
            var chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)'A');
            var remaining = totalBytesToServe;
            while (remaining > 0 && !ctx.RequestAborted.IsCancellationRequested)
            {
                var n = Math.Min(chunk.Length, remaining);
                await ctx.Response.Body.WriteAsync(chunk.AsMemory(0, n), ctx.RequestAborted);
                remaining -= n;
            }
        });
        app.MapDebugAgent();
        await app.StartAsync();
        app.Services.GetRequiredService<IConfiguration>()["Urls"] = app.Urls.First();

        var res = ExecuteRaw("test_endpoint", "{\"method\":\"GET\",\"path\":\"/huge\"}");
        Assert.Null(Error(res));
        Assert.Equal(200, res.GetProperty("status").GetInt32());
        Assert.True(res.GetProperty("body_length").GetInt32() <= ExpectedMaxBodyReadBytes,
            $"Expected body_length <= {ExpectedMaxBodyReadBytes}, got {res.GetProperty("body_length").GetInt32()}");
        Assert.EndsWith("... (truncated)", res.GetProperty("body").GetString() ?? "");
    }

    [Fact]
    public void EnvironmentAndConfigurationTools_MaskCommonSecretKeysConsistently()
    {
        var secrets = new Dictionary<string, string>
        {
            ["M1MASK_PASSWORD"] = "val-password",
            ["M1MASK_DB_PASSWD"] = "val-passwd",
            ["M1MASK_DB_PWD"] = "val-pwd",
            ["M1MASK_SECRET"] = "val-secret",
            ["M1MASK_TOKEN"] = "val-token",
            ["M1MASK_API_KEY"] = "val-apikey",
            ["M1MASK_PRIVATE_KEY"] = "val-privkey",
            ["M1MASK_CREDENTIAL"] = "val-cred",
            ["M1MASK_CONNECTION_STRING"] = "Server=db;Password=inline-secret",
            ["M1MASK_AUTHORIZATION"] = "Basic dXNlcjpwYXNz",
        };
        const string nonSecretKey = "M1MASK_PUBLIC_NAME";
        const string nonSecretVal = "demo-service";

        var scopes = new List<IDisposable>();
        try
        {
            foreach (var kv in secrets)
                scopes.Add(new EnvironmentScope(kv.Key, kv.Value));
            scopes.Add(new EnvironmentScope(nonSecretKey, nonSecretVal));

            var configData = new Dictionary<string, string?>();
            foreach (var kv in secrets)
                configData[kv.Key] = kv.Value;
            configData[nonSecretKey] = nonSecretVal;

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(configData);
            builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
            using var app = builder.Build();
            app.MapDebugAgent();

            // 1. get_environment_variables via registry
            var envRes = ExecuteRaw("get_environment_variables", "{\"prefix\":\"M1MASK_\"}");
            var envVars = envRes.GetProperty("variables");
            foreach (var kv in secrets)
            {
                Assert.True(envVars.TryGetProperty(kv.Key, out var actual), $"missing env key {kv.Key}");
                Assert.Equal("[REDACTED]", actual.GetString());
            }
            Assert.Equal(nonSecretVal, envVars.GetProperty(nonSecretKey).GetString());

            // 2. get_configuration_keys via registry
            var cfgRes = ExecuteRaw("get_configuration_keys", "{}");
            var cfgMap = cfgRes.GetProperty("configuration");
            foreach (var kv in secrets)
            {
                Assert.True(cfgMap.TryGetProperty(kv.Key, out var actual), $"missing config key {kv.Key}");
                Assert.Equal("[REDACTED]", actual.GetString());
            }
            Assert.Equal(nonSecretVal, cfgMap.GetProperty(nonSecretKey).GetString());

            // 3. get_configuration_value via registry
            foreach (var kv in secrets)
            {
                var valRes = Execute("get_configuration_value", new Dictionary<string, object> { ["key"] = kv.Key });
                Assert.Equal("[REDACTED]", valRes.GetProperty("value").GetString());
            }
            var publicValRes = Execute("get_configuration_value", new Dictionary<string, object> { ["key"] = nonSecretKey });
            Assert.Equal(nonSecretVal, publicValRes.GetProperty("value").GetString());
        }
        finally
        {
            foreach (var s in scopes) s.Dispose();
        }
    }

    [Fact]
    public void SecurityInspector_GetAuthConfig_MasksSensitiveAuthenticationConfigValues()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:DefaultScheme"] = "Bearer",
            ["Authentication:ClientSecret"] = "super-secret-oauth",
            ["Authentication:ApiKey"] = "ak-live-999",
            ["Authentication:Password"] = "pw-999",
            ["Authentication:SigningToken"] = "tok-999",
        });
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
        using var app = builder.Build();
        app.MapDebugAgent();

        var res = Execute("get_auth_config");
        Assert.Null(Error(res));
        var cfg = res.GetProperty("config_authentication");
        Assert.Equal("Bearer", cfg.GetProperty("DefaultScheme").GetString());
        Assert.Equal("[REDACTED]", cfg.GetProperty("ClientSecret").GetString());
        Assert.Equal("[REDACTED]", cfg.GetProperty("ApiKey").GetString());
        Assert.Equal("[REDACTED]", cfg.GetProperty("Password").GetString());
        Assert.Equal("[REDACTED]", cfg.GetProperty("SigningToken").GetString());
    }

    [Fact]
    public void ConfigAndEnvTools_ExposeNoModelControllableUnmaskParameter()
    {
        var registry = GlobalRegistry.Instance;
        registry.DiscoverTools(typeof(DebugEngine).Assembly);

        var schemas = JsonSerializer.SerializeToElement(registry.AllSchemas());
        var forbiddenParams = new[] { "show_sensitive", "include_secrets", "unmask", "reveal_secrets", "raw_secrets" };

        foreach (var schema in schemas.EnumerateArray())
        {
            var fn = schema.GetProperty("function");
            var props = fn.GetProperty("parameters").GetProperty("properties");
            foreach (var prop in props.EnumerateObject())
            {
                Assert.DoesNotContain(prop.Name.ToLowerInvariant(), forbiddenParams);
            }
        }
    }

    [Theory]
    [InlineData("http://localhost:5000/ping", true)]
    [InlineData("https://127.0.0.1:5001/ping", true)]
    [InlineData("http://127.0.0.2:8080/ping", true)]
    [InlineData("http://[::1]:5000/ping", true)]
    [InlineData("http://0.0.0.0:5000/ping", false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false)]
    [InlineData("http://x@evil.com/", false)]
    [InlineData("http://user:pass@localhost:5000/ping", false)]
    [InlineData("http://localhost.evil.com/ping", false)]
    [InlineData("ftp://localhost:5000/ping", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("", false)]
    public void IsEndpointTargetAllowed_ValidatesSchemeLoopbackAndUserinfo(string url, bool expected)
    {
        using var clearAllowed = new EnvironmentScope("DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS", null);
        using var clearAllowedDouble = new EnvironmentScope("DEBUG_AGENT__ENDPOINT_ALLOWED_HOSTS", null);
        Assert.Equal(expected, EndpointTestingInspector.IsEndpointTargetAllowed(url));
    }

    [Fact]
    public void SecretMasker_MasksConnectionStringsAndUriPasswords()
    {
        Assert.Equal(
            "Server=db;User Id=sa;Password=[REDACTED];Encrypt=True",
            SecretMasker.MaskConnectionString("Server=db;User Id=sa;Password=MySecret!;Encrypt=True"));
        Assert.Equal(
            "Server=db;Pwd=[REDACTED];Password=[REDACTED]",
            SecretMasker.MaskConnectionString("Server=db;Pwd=first;Password=second"));
        Assert.Equal(
            "localhost:6379,password=[REDACTED],ssl=True",
            SecretMasker.MaskConnectionString("localhost:6379,password=redisSecret,ssl=True"));
        Assert.Equal(
            "postgres://admin:[REDACTED]@db.internal:5432/orders",
            SecretMasker.MaskConnectionString("postgres://admin:s3cr3t@db.internal:5432/orders"));
        Assert.Equal(
            "redis://:[REDACTED]@localhost:6379/0",
            SecretMasker.MaskConnectionString("redis://:myredispass@localhost:6379/0"));
        Assert.Equal(
            "Data Source=orders.db",
            SecretMasker.MaskConnectionString("Data Source=orders.db"));
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
