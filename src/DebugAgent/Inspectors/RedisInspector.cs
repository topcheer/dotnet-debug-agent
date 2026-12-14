using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// Redis inspector — server info and connection pool stats from IConnectionMultiplexer.
/// Uses reflection to avoid a hard dependency on StackExchange.Redis.
/// </summary>
public static class RedisInspector
{
    private static Type? GetConnectionMultiplexerType()
    {
        try
        {
            return Type.GetType("StackExchange.Redis.IConnectionMultiplexer, StackExchange.Redis")
                ?? AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "StackExchange.Redis")
                    ?.GetType("StackExchange.Redis.IConnectionMultiplexer");
        }
        catch { return null; }
    }

    private static object? GetMultiplexer()
    {
        var services = AgentContext.Services;
        if (services == null) return null;
        var type = GetConnectionMultiplexerType();
        if (type == null) return null;
        try { return services.GetService(type); }
        catch { return null; }
    }

    /// <summary>Per-server timeout for Redis INFO queries.</summary>
    internal static TimeSpan RedisTimeout = TimeSpan.FromSeconds(10);

    [DebugTool("get_redis_info", "Get Redis server info (version, connected clients, memory, uptime; 10s timeout) if IConnectionMultiplexer is registered")]
    public static async Task<object> GetRedisInfo()
    {
        var muxer = GetMultiplexer();
        if (muxer == null)
            return new
            {
                available = false,
                error = "IConnectionMultiplexer not registered. Add StackExchange.Redis and register IConnectionMultiplexer in DI.",
            };

        try
        {
            var muxerType = muxer.GetType();

            // Get the raw configuration string
            string? config = null;
            try
            {
                var configProp = muxerType.GetProperty("Configuration");
                config = configProp?.GetValue(muxer)?.ToString();
            }
            catch { }

            // Database count is available via GetDatabase but requires additional API calls.
            // For pool stats, we focus on server connections.

            // Try to get server info
            var serverInfo = new Dictionary<string, object?>();
            try
            {
                // Get servers
                var getServers = muxerType.GetMethod("GetServers");
                if (getServers != null)
                {
                    var servers = getServers.Invoke(muxer, null) as System.Collections.IEnumerable;
                    if (servers != null)
                    {
                        var serverList = new List<object>();
                        foreach (var server in servers)
                        {
                            var sType = server.GetType();
                            var endpointProp = sType.GetProperty("EndPoint");
                            var isConnectedProp = sType.GetProperty("IsConnected");

                            // Try to get server info with a bounded timeout (prefer InfoAsync over sync Info)
                            var infoResult = new Dictionary<string, object?>();
                            try
                            {
                                using var timeoutCts = new CancellationTokenSource(RedisTimeout);
                                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);
                                var infoGroups = await InvokeServerInfoAsync(server, sType, linkedCts.Token).ConfigureAwait(false);
                                if (infoGroups != null)
                                {
                                    foreach (var group in infoGroups)
                                    {
                                        var groupType = group.GetType();
                                        var catProp = groupType.GetProperty("Key");
                                        var valsProp = groupType.GetProperty("Value");
                                        var cat = catProp?.GetValue(group)?.ToString() ?? "";
                                        var dict = valsProp?.GetValue(group) as System.Collections.IEnumerable;
                                        if (dict != null)
                                        {
                                            var infoDict = new Dictionary<string, string>();
                                            foreach (var kv in dict)
                                            {
                                                var kvType = kv.GetType();
                                                var keyProp = kvType.GetProperty("Key");
                                                var valProp = kvType.GetProperty("Value");
                                                infoDict[keyProp?.GetValue(kv)?.ToString() ?? ""] = valProp?.GetValue(kv)?.ToString() ?? "";
                                            }
                                            infoResult[cat] = infoDict;
                                        }
                                    }
                                }
                            }
                            catch { }

                            serverList.Add(new
                            {
                                endpoint = endpointProp?.GetValue(server)?.ToString() ?? "",
                                is_connected = isConnectedProp?.GetValue(server) as bool? ?? false,
                                info = infoResult.Count > 0 ? infoResult : null,
                            });
                        }
                        serverInfo["servers"] = serverList;
                    }
                }
            }
            catch { }

            // Extract key server info fields
            var extracted = new Dictionary<string, object?>();
            try
            {
                if (serverInfo.TryGetValue("servers", out var serversObj) && serversObj is System.Collections.IEnumerable servers)
                {
                    foreach (var s in servers)
                    {
                        dynamic srv = s;
                        if (srv.info is System.Collections.IDictionary infoDict)
                        {
                            if (infoDict.Contains("Server"))
                            {
                                var serverSection = infoDict["Server"] as System.Collections.IDictionary;
                                if (serverSection != null)
                                {
                                    extracted["redis_version"] = serverSection["redis_version"]?.ToString();
                                    extracted["uptime_in_days"] = serverSection["uptime_in_days"]?.ToString();
                                }
                            }
                            if (infoDict.Contains("Clients"))
                            {
                                var clientsSection = infoDict["Clients"] as System.Collections.IDictionary;
                                if (clientsSection != null)
                                    extracted["connected_clients"] = clientsSection["connected_clients"]?.ToString();
                            }
                            if (infoDict.Contains("Memory"))
                            {
                                var memSection = infoDict["Memory"] as System.Collections.IDictionary;
                                if (memSection != null)
                                {
                                    extracted["used_memory_human"] = memSection["used_memory_human"]?.ToString();
                                    extracted["used_memory_peak_human"] = memSection["used_memory_peak_human"]?.ToString();
                                }
                            }
                        }
                        break; // Just first server
                    }
                }
            }
            catch { }

            return new
            {
                available = true,
                configuration = config != null ? SecretMasker.MaskConnectionString(config) : null,
                key_info = extracted.Count > 0 ? extracted : null,
                servers = serverInfo.GetValueOrDefault("servers"),
            };
        }
        catch (Exception ex)
        {
            return new { error = $"Failed to get Redis info: {ex.Message}" };
        }
    }

    [DebugTool("get_redis_pool_stats", "Get Redis connection pool stats from IConnectionMultiplexer")]
    public static object GetRedisPoolStats()
    {
        var muxer = GetMultiplexer();
        if (muxer == null)
            return new
            {
                available = false,
                error = "IConnectionMultiplexer not registered.",
            };

        try
        {
            var muxerType = muxer.GetType();
            var stats = new Dictionary<string, object?>();

            // Try to get connection pool stats via reflection
            try
            {
                // GetServer count
                var getServers = muxerType.GetMethod("GetServers");
                if (getServers != null)
                {
                    var servers = getServers.Invoke(muxer, null) as System.Collections.IEnumerable;
                    var count = 0;
                    if (servers != null)
                        foreach (var s in servers)
                            count++;
                    stats["server_count"] = count;
                }
            }
            catch { }

            // Try to get the raw configuration for pool info
            try
            {
                var config = muxerType.GetProperty("Configuration")?.GetValue(muxer)?.ToString();
                stats["configuration"] = config != null ? SecretMasker.MaskConnectionString(config) : null;
            }
            catch { }

            // Try to get IsConnected status
            try
            {
                var isConnectedProp = muxerType.GetProperty("IsConnected");
                stats["is_connected"] = isConnectedProp?.GetValue(muxer);
            }
            catch { }

            // Try to get connection count from the multiplexer
            try
            {
                // IConnectionMultiplexer might have internal counter info
                var counterProp = muxerType.GetProperty("OperationCount");
                if (counterProp != null)
                    stats["operation_count"] = counterProp.GetValue(muxer);
            }
            catch { }

            // Try to get status summary string
            try
            {
                var getStatus = muxerType.GetMethod("GetStatus");
                if (getStatus != null)
                {
                    var status = getStatus.Invoke(muxer, Array.Empty<object>())?.ToString();
                    stats["status_summary"] = status;
                }
            }
            catch { }

            // Try to get server connections
            try
            {
                var getServers = muxerType.GetMethod("GetServers");
                if (getServers != null)
                {
                    var servers = getServers.Invoke(muxer, null) as System.Collections.IEnumerable;
                    if (servers != null)
                    {
                        var connInfo = new List<object>();
                        foreach (var server in servers)
                        {
                            var sType = server.GetType();
                            connInfo.Add(new
                            {
                                endpoint = sType.GetProperty("EndPoint")?.GetValue(server)?.ToString() ?? "",
                                is_connected = sType.GetProperty("IsConnected")?.GetValue(server) as bool? ?? false,
                            });
                        }
                        stats["server_connections"] = connInfo;
                    }
                }
            }
            catch { }

            return new
            {
                available = true,
                stats,
            };
        }
        catch (Exception ex)
        {
            return new { error = $"Failed to get Redis pool stats: {ex.Message}" };
        }
    }

    private static async Task<System.Collections.IEnumerable?> InvokeServerInfoAsync(object server, Type serverType, CancellationToken ct)
    {
        var infoAsync = serverType.GetMethods()
            .FirstOrDefault(m => m.Name == "InfoAsync" && m.GetParameters().All(p => p.HasDefaultValue));
        if (infoAsync != null)
        {
            var args = infoAsync.GetParameters().Select(p => p.DefaultValue).ToArray();
            if (infoAsync.Invoke(server, args) is Task task)
            {
                try
                {
                    await task.WaitAsync(ct).ConfigureAwait(false);
                    return task.GetType().GetProperty("Result")?.GetValue(task) as System.Collections.IEnumerable;
                }
                catch
                {
                    _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw;
                }
            }
        }

        var infoSync = serverType.GetMethods()
            .FirstOrDefault(m => m.Name == "Info" && m.GetParameters().All(p => p.HasDefaultValue));
        if (infoSync != null)
        {
            var args = infoSync.GetParameters().Select(p => p.DefaultValue).ToArray();
            var task = Task.Run(() => infoSync.Invoke(server, args));
            try
            {
                var raw = await task.WaitAsync(ct).ConfigureAwait(false);
                if (raw is Task innerTask)
                {
                    await innerTask.WaitAsync(ct).ConfigureAwait(false);
                    return innerTask.GetType().GetProperty("Result")?.GetValue(innerTask) as System.Collections.IEnumerable;
                }
                return raw as System.Collections.IEnumerable;
            }
            catch
            {
                _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
        }

        return null;
    }

    // ── get_redis_latency (M8 contract) ────────────────────────────────────────────

    private static readonly Dictionary<string, IRedisPingClient> RegisteredClients = new(StringComparer.Ordinal);
    private static readonly object ClientsGate = new();

    /// <summary>Registers a Redis client whose round-trip time <c>get_redis_latency</c> measures with PING.</summary>
    public static void RegisterRedisClient(string name, IRedisPingClient client)
    {
        if (string.IsNullOrWhiteSpace(name) || client == null) return;
        lock (ClientsGate) RegisteredClients[name] = client;
    }

    /// <summary>Removes a registered Redis client.</summary>
    public static void UnregisterRedisClient(string name)
    {
        lock (ClientsGate) RegisteredClients.Remove(name);
    }

    internal static void ResetForTests()
    {
        lock (ClientsGate) RegisteredClients.Clear();
    }

    /// <summary>Total budget of one measurement and the limit of a single PING (the contract's timeouts).</summary>
    internal static TimeSpan LatencyBudget = TimeSpan.FromSeconds(10);
    internal static TimeSpan PingTimeout = TimeSpan.FromSeconds(2);

    [DebugTool("get_redis_latency", "Redis PING latency per client: min, avg and max over `samples` PINGs (1 to 50, default 10; 2 s per PING, 10 s in total) for the clients registered with RedisInspector.RegisterRedisClient or the IConnectionMultiplexer in DI")]
    public static async Task<object> GetRedisLatency(
        [ToolParam("Only this client; omitted: every registered client", Required = false)] string? client_name = null,
        [ToolParam("Number of PING samples, 1 to 50 (default 10)", Required = false)] int samples = 10)
    {
        var count = samples > 0 ? Math.Clamp(samples, 1, 50) : 10;

        List<(string Name, IRedisPingClient Client, string? Endpoint)> clients;
        lock (ClientsGate)
        {
            clients = RegisteredClients
                .Where(c => string.IsNullOrEmpty(client_name) || c.Key == client_name)
                .OrderBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => (c.Key, c.Value, (string?)null))
                .ToList();
        }

        // Without a registered client the IConnectionMultiplexer in DI is measured (one per endpoint).
        string? endpoint = null;
        string? serverVersion = null;
        if (clients.Count == 0 && string.IsNullOrEmpty(client_name))
        {
            var multiplexer = GetMultiplexer();
            var pingClient = multiplexer == null ? null : MultiplexerPingClient.TryCreate(multiplexer, ref endpoint, ref serverVersion);
            if (pingClient != null)
                clients.Add((string.IsNullOrEmpty(endpoint) ? "connection-multiplexer" : endpoint, pingClient, endpoint));
        }

        var results = new List<Dictionary<string, object?>>();
        var budget = Stopwatch.StartNew();
        var anyDisposed = false;
        foreach (var (name, client, clientEndpoint) in clients)
        {
            var latencies = new List<double>(count);
            var failed = 0;
            string? error = null;
            string? clientMessage = null;
            var budgetExceeded = false;
            var clientDisposed = false;
            for (var i = 0; i < count; i++)
            {
                if (budget.Elapsed > LatencyBudget)
                {
                    budgetExceeded = true;
                    break;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken);
                timeout.CancelAfter(PingTimeout);
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await client.PingAsync(timeout.Token).ConfigureAwait(false);
                    latencies.Add(Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 3));
                }
                catch (ObjectDisposedException)
                {
                    clientDisposed = true;
                    anyDisposed = true;
                    clientMessage = "Registered Redis client is unavailable (disposed); re-register an active client or unregister the disposed one.";
                    break;
                }
                catch (TargetInvocationException tie) when (tie.InnerException is ObjectDisposedException)
                {
                    clientDisposed = true;
                    anyDisposed = true;
                    clientMessage = "Registered Redis client is unavailable (disposed); re-register an active client or unregister the disposed one.";
                    break;
                }
                catch (OperationCanceledException) when (!ToolExecutionContext.CurrentToken.IsCancellationRequested)
                {
                    failed++;
                    error = $"PING timed out after {(int)PingTimeout.TotalSeconds} s";
                }
                catch (Exception e)
                {
                    failed++;
                    error = SecretMasker.RedactString(e.Message);
                }
            }

            results.Add(new Dictionary<string, object?>
            {
                ["name"] = name,
                ["samples"] = count,
                ["successful_pings"] = latencies.Count,
                ["failed_pings"] = failed,
                ["min_ms"] = latencies.Count > 0 ? latencies.Min() : null,
                ["avg_ms"] = latencies.Count > 0 ? Math.Round(latencies.Average(), 3) : null,
                ["max_ms"] = latencies.Count > 0 ? latencies.Max() : null,
                ["error"] = clientDisposed ? null : error,
                ["message"] = clientMessage,
                ["budget_exceeded"] = budgetExceeded,
                ["endpoint"] = clientEndpoint,
            });
        }

        string? topMessage = null;
        if (clients.Count == 0)
        {
            topMessage = "No Redis client to measure: register one with RedisInspector.RegisterRedisClient(name, client) (IRedisPingClient.PingAsync), or register IConnectionMultiplexer in DI.";
        }
        else if (anyDisposed)
        {
            topMessage = "One or more registered Redis clients are unavailable (disposed).";
        }

        return new Dictionary<string, object?>
        {
            ["client_count"] = clients.Count,
            ["clients"] = results,
            ["message"] = topMessage,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["endpoint"] = endpoint is null ? null : SecretMasker.MaskConnectionString(endpoint),
                ["server_version"] = serverVersion,
            },
        };
    }

    // Pings through an IConnectionMultiplexer by reflection (no hard dependency on StackExchange.Redis).
    private sealed class MultiplexerPingClient(object multiplexer) : IRedisPingClient
    {
        public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken)
        {
            var database = multiplexer.GetType().GetMethod("GetDatabase", Type.EmptyTypes)?.Invoke(multiplexer, null)
                ?? throw new InvalidOperationException("IConnectionMultiplexer.GetDatabase returned null");
            var ping = database.GetType().GetMethods().FirstOrDefault(m =>
                m.Name == "PingAsync" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum && m.GetParameters()[0].HasDefaultValue)
                ?? throw new InvalidOperationException("IDatabase.PingAsync not found");
            var task = (Task<TimeSpan>)(ping.Invoke(database, BindingFlags.OptionalParamBinding, null, new object?[] { Type.Missing }, null)
                ?? throw new InvalidOperationException("IDatabase.PingAsync returned null"));
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public static IRedisPingClient? TryCreate(object multiplexer, ref string? endpoint, ref string? serverVersion)
        {
            try
            {
                var type = multiplexer.GetType();
                endpoint = type.GetProperty("Configuration")?.GetValue(multiplexer)?.ToString();
                try
                {
                    // The server version needs a connected endpoint; when that is not at hand it stays null.
                    var endpoints = type.GetMethod("GetEndpoints", Type.EmptyTypes)?.Invoke(multiplexer, null) as System.Collections.IEnumerable;
                    var first = endpoints?.Cast<object?>().FirstOrDefault();
                    if (first != null)
                    {
                        var server = type.GetMethod("GetServer", new[] { first.GetType() })?.Invoke(multiplexer, new[] { first });
                        serverVersion = server?.GetType().GetProperty("Version")?.GetValue(server)?.ToString();
                    }
                }
                catch { }
                return new MultiplexerPingClient(multiplexer);
            }
            catch
            {
                return null;
            }
        }
    }
}

/// <summary>
/// A Redis client whose round-trip time <c>get_redis_latency</c> measures: one PING per call, honouring the token.
/// </summary>
public interface IRedisPingClient
{
    Task<TimeSpan> PingAsync(CancellationToken cancellationToken);
}
