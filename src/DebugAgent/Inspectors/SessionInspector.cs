using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// One active session of the host application, as the host's session store reports it to the agent.
/// </summary>
public sealed record ActiveSession(
    string SessionId,
    string? User = null,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? ExpiresAt = null);

/// <summary>
/// What a session store tells <c>get_active_sessions</c> about the sessions it holds. ASP.NET Core's
/// <c>ISession</c> is per-request and the built-in distributed stores cannot enumerate sessions, so the host
/// registers a view of its store with <see cref="SessionInspector.RegisterSessionStore"/>.
/// </summary>
public interface ISessionStoreInspector
{
    /// <summary>The active sessions, or null when the store cannot enumerate them (it may still count them).</summary>
    IReadOnlyList<ActiveSession>? ListSessions();

    /// <summary>How many active sessions the store holds, or null when it cannot count them.</summary>
    int? CountSessions();
}

/// <summary>
/// Session inspector (M8 contract `get_active_sessions`): the active user sessions of the host application,
/// from the session stores the host registered; session IDs are reported as an 8-character hash.
/// </summary>
public static class SessionInspector
{
    private static readonly Dictionary<string, ISessionStoreInspector> Stores = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>Registers a view of a session store for <c>get_active_sessions</c>; a second registration under the same name replaces the first.</summary>
    public static void RegisterSessionStore(string name, ISessionStoreInspector store)
    {
        if (string.IsNullOrWhiteSpace(name) || store == null) return;
        lock (Gate) Stores[name] = store;
    }

    /// <summary>Removes a registered session store.</summary>
    public static void UnregisterSessionStore(string name)
    {
        lock (Gate) Stores.Remove(name);
    }

    internal static void ResetForTests()
    {
        lock (Gate) Stores.Clear();
    }

    // M3 rule 6: an 8-character SHA-256 prefix instead of the raw session ID, in the sha256:xxxxxxxx form
    // the egress redactor recognises and keeps (the same form as Go, Ruby, Python and Node).
    internal static string HashSessionId(string sessionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant()[..8];
    }

    [DebugTool("get_active_sessions", "Active user sessions from the session stores the host registered with SessionInspector.RegisterSessionStore; session IDs are hashed (ASP.NET Core's own session stores cannot be enumerated)")]
    public static object GetActiveSessions([ToolParam("Only this store; omitted: every registered store", Required = false)] string? store_name = null)
    {
        List<(string Name, ISessionStoreInspector Store)> stores;
        lock (Gate)
        {
            stores = Stores
                .Where(s => string.IsNullOrEmpty(store_name) || s.Key == store_name)
                .OrderBy(s => s.Key, StringComparer.Ordinal)
                .Select(s => (s.Key, s.Value))
                .ToList();
        }

        var reported = new List<Dictionary<string, object?>>();
        var total = 0;
        int? counted = 0;
        var anyDisposed = false;
        foreach (var (name, store) in stores)
        {
            try
            {
                var sessions = store.ListSessions();
                var count = store.CountSessions() ?? sessions?.Count;
                if (sessions != null)
                {
                    total += sessions.Count;
                }
                else if (count.HasValue)
                {
                    total += count.Value;
                }
                counted = count.HasValue ? (counted ?? 0) + count.Value : null;
                reported.Add(new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["active_count"] = count,
                    ["sessions"] = sessions?.Select(s => new
                    {
                        session_id = HashSessionId(s.SessionId),
                        user = s.User is null ? null : SecretMasker.RedactString(s.User),
                        created_at = s.CreatedAt?.ToString("yyyy-MM-dd'T'HH:mm:sszzz"),
                        expires_at = s.ExpiresAt?.ToString("yyyy-MM-dd'T'HH:mm:sszzz"),
                    }).ToList(),
                    ["error"] = null,
                    ["message"] = null,
                });
            }
            catch (ObjectDisposedException)
            {
                anyDisposed = true;
                reported.Add(new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["active_count"] = null,
                    ["sessions"] = null,
                    ["error"] = null,
                    ["message"] = "Registered session store is unavailable (disposed); re-register an active store or unregister the disposed one.",
                });
            }
            catch (Exception e)
            {
                reported.Add(new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["active_count"] = null,
                    ["sessions"] = null,
                    ["error"] = e.Message,
                    ["message"] = null,
                });
            }
        }

        string? topMessage = null;
        if (Stores.Count == 0)
        {
            topMessage = "No session store registered: ASP.NET Core's own stores cannot enumerate sessions, so register a view of yours with SessionInspector.RegisterSessionStore(name, store) (ISessionStoreInspector: ListSessions, CountSessions).";
        }
        else if (anyDisposed)
        {
            topMessage = "One or more registered session stores are unavailable (disposed).";
        }

        return new Dictionary<string, object?>
        {
            ["total_sessions"] = total,
            ["stores"] = reported,
            ["message"] = topMessage,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["session_options"] = SessionOptionsInfo(),
                ["session_count"] = counted,
            },
        };
    }

    private static object? SessionOptionsInfo()
    {
        var services = AgentContext.Services;
        if (services == null) return null;
        Microsoft.AspNetCore.Builder.SessionOptions? options;
        try
        {
            options = services.GetService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.SessionOptions>>()?.Value;
        }
        catch
        {
            return null;
        }
        if (options == null) return null;

        // The store cannot be activated without its cache (a host that registers sessions but no
        // IDistributedCache); then only its type is unknown, the options are still reported.
        string? storeType;
        try { storeType = services.GetService<Microsoft.AspNetCore.Session.ISessionStore>()?.GetType().Name; }
        catch { storeType = null; }

        return new Dictionary<string, object?>
        {
            ["idle_timeout_seconds"] = options.IdleTimeout.TotalSeconds,
            ["cookie_name"] = options.Cookie.Name ?? ".AspNetCore.Session",
            ["is_essential"] = options.Cookie.IsEssential,
            ["store_type"] = storeType,
        };
    }
}
