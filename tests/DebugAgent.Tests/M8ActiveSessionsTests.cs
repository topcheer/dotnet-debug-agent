using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_active_sessions`. ASP.NET Core's ISession is per-request and the built-in stores cannot
// enumerate sessions, so the host registers a session store view; session IDs are reported as an 8-character hash.
[Collection("MutatingFlag")]
public class M8ActiveSessionsTests : IDisposable
{
    public M8ActiveSessionsTests() { AgentContext.ResetForTests(); SessionInspector.ResetForTests(); }
    public void Dispose() { SessionInspector.ResetForTests(); AgentContext.ResetForTests(); }

    private sealed class FakeStore(IReadOnlyList<ActiveSession>? sessions, int? count = null) : ISessionStoreInspector
    {
        public IReadOnlyList<ActiveSession>? ListSessions() => sessions;
        public int? CountSessions() => count;
    }

    [Fact]
    public void get_active_sessions_with_nothing_registered_returns_every_common_key()
    {
        var result = ContractTool.Call("get_active_sessions");
        ContractTool.AssertKeys(result, "total_sessions", "stores", "message");
        Assert.Equal(0, result.GetProperty("total_sessions").GetInt32());
        Assert.Empty(result.GetProperty("stores").EnumerateArray());
        Assert.Contains("RegisterSessionStore", result.GetProperty("message").GetString());
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "session_options", "session_count");
    }

    [Fact]
    public void get_active_sessions_lists_registered_sessions_with_hashed_ids()
    {
        var created = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        var expires = created.AddMinutes(30);
        SessionInspector.RegisterSessionStore("redis", new FakeStore(new[]
        {
            new ActiveSession("raw-session-id-1234567890", "alice", created, expires),
            new ActiveSession("raw-session-id-abcdefghij", null, null, null),
        }));

        var result = ContractTool.Call("get_active_sessions");
        Assert.Equal(2, result.GetProperty("total_sessions").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);

        var store = result.GetProperty("stores")[0];
        Assert.Equal("redis", store.GetProperty("name").GetString());
        Assert.Equal(2, store.GetProperty("active_count").GetInt32());
        var sessions = store.GetProperty("sessions").EnumerateArray().ToList();
        Assert.Equal(2, sessions.Count);

        var hash = sessions[0].GetProperty("session_id").GetString()!;
        Assert.Matches("^sha256:[0-9a-f]{8}$", hash);
        Assert.DoesNotContain("raw-session-id", result.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("alice", sessions[0].GetProperty("user").GetString());
        Assert.Equal("2026-12-14T10:00:00+00:00", sessions[0].GetProperty("created_at").GetString());
        Assert.Equal("2026-12-14T10:30:00+00:00", sessions[0].GetProperty("expires_at").GetString());
        Assert.Equal(JsonValueKind.Null, sessions[1].GetProperty("user").ValueKind);
    }

    [Fact]
    public void get_active_sessions_reports_a_store_that_only_counts_and_one_that_fails()
    {
        SessionInspector.RegisterSessionStore("memory", new FakeStore(null, count: 7));
        SessionInspector.RegisterSessionStore("broken", new ThrowingStore());

        var result = ContractTool.Call("get_active_sessions");
        Assert.Equal(7, result.GetProperty("total_sessions").GetInt32());
        var stores = result.GetProperty("stores").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);

        Assert.Equal(7, stores["memory"].GetProperty("active_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, stores["memory"].GetProperty("sessions").ValueKind);
        Assert.Equal(JsonValueKind.Null, stores["memory"].GetProperty("error").ValueKind);

        Assert.Equal(JsonValueKind.Null, stores["broken"].GetProperty("active_count").ValueKind);
        Assert.Equal(JsonValueKind.Null, stores["broken"].GetProperty("sessions").ValueKind);
        Assert.Equal("boom", stores["broken"].GetProperty("error").GetString());
        Assert.Equal(7, result.GetProperty("dotnet").GetProperty("session_count").GetInt32());

        var only = ContractTool.Call("get_active_sessions", new() { ["store_name"] = "memory" });
        Assert.Equal(1, only.GetProperty("stores").GetArrayLength());
    }

    [Fact]
    public void egress_redaction_keeps_a_hashed_session_id_but_masks_raw_ids_and_hash_shaped_secrets()
    {
        var redacted = SecretMasker.RedactJson(
            "{\"session_id\":\"sha256:0123abcd\",\"raw\":{\"session_id\":\"raw-id-123\"},\"password\":\"sha256:0123abcd\",\"id\":\"sha256:0123abcd\"}");
        using var doc = JsonDocument.Parse(redacted);
        var root = doc.RootElement;
        Assert.Equal("sha256:0123abcd", root.GetProperty("session_id").GetString());
        Assert.Equal("[REDACTED]", root.GetProperty("raw").GetProperty("session_id").GetString());
        Assert.Equal("[REDACTED]", root.GetProperty("password").GetString());
        Assert.Equal("sha256:0123abcd", root.GetProperty("id").GetString());   // not a session-id key: nothing to protect
    }

    [Fact]
    public async Task get_active_sessions_reads_the_session_middleware_options_from_the_host()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig());
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddSession(options => options.IdleTimeout = TimeSpan.FromMinutes(5));
        await using var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        try
        {
            var options = ContractTool.Call("get_active_sessions").GetProperty("dotnet").GetProperty("session_options");
            Assert.Equal(300, options.GetProperty("idle_timeout_seconds").GetDouble());
            Assert.Equal(".AspNetCore.Session", options.GetProperty("cookie_name").GetString());
            Assert.False(options.GetProperty("is_essential").GetBoolean());
            Assert.False(string.IsNullOrEmpty(options.GetProperty("store_type").GetString()));
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    private sealed class ThrowingStore : ISessionStoreInspector
    {
        public IReadOnlyList<ActiveSession>? ListSessions() => throw new InvalidOperationException("boom");
        public int? CountSessions() => throw new InvalidOperationException("boom");
    }
}
