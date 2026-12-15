using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// EF Core inspector — uses reflection to inspect DbContext registrations.
/// Works without a hard EF Core dependency.
/// </summary>
public static class EfCoreInspector
{
    private static Type? _dbContextType;
    private static Type? GetDbContextType()
    {
        if (_dbContextType != null) return _dbContextType;
        // Load Microsoft.EntityFrameworkCore DbContext from loaded assemblies
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            _dbContextType = asm.GetType("Microsoft.EntityFrameworkCore.DbContext");
            if (_dbContextType != null) return _dbContextType;
        }
        return null;
    }

    [DebugTool("get_db_contexts", "List all registered DbContext types with provider and connection info")]
    public static object GetDbContexts()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var dbContextType = GetDbContextType();
        if (dbContextType == null)
            return new { message = "EF Core not loaded in this application" };

        var descriptors = ServiceDescriptorCache.Descriptors
            .Where(d => IsDbContext(d.ServiceType, dbContextType))
            .ToList();

        if (descriptors.Count == 0)
            return new { message = "No DbContext registered in DI container" };

        var contexts = descriptors.Select(d =>
        {
            var contextType = d.ServiceType!;
            var connectionString = TryGetConnectionString(contextType);

            return new
            {
                type = contextType.FullName ?? contextType.Name,
                simple_name = contextType.Name,
                lifetime = d.Lifetime.ToString(),
                connection_string = connectionString != null ? SecretMasker.MaskConnectionString(connectionString) : "(not found)",
            };
        }).ToList();

        return new { total = contexts.Count, db_contexts = contexts };
    }

    [DebugTool("get_db_context_info", "Get detailed info about a specific DbContext: entity types, provider, connection")]
    public static object GetDbContextInfo([ToolParam("DbContext type name (partial match)")] string typeName)
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var dbContextType = GetDbContextType();
        if (dbContextType == null)
            return new { error = "EF Core not loaded" };

        var contextType = ServiceDescriptorCache.Descriptors
            .Select(d => d.ServiceType)
            .Where(t => IsDbContext(t, dbContextType))
            .FirstOrDefault(t => t.Name.Contains(typeName, StringComparison.OrdinalIgnoreCase));

        if (contextType == null)
            return new { error = $"No DbContext matching '{typeName}' found" };

        using var scope = AgentContext.Services.CreateScope();
        object? dbContext = null;
        try { dbContext = scope.ServiceProvider.GetService(contextType); }
        catch (Exception ex) { return new { error = $"Failed to resolve DbContext: {ex.Message}" }; }

        if (dbContext == null)
            return new { error = $"Failed to resolve DbContext '{contextType.Name}'" };

        // Get provider name via reflection: context.Database.ProviderName
        string provider = "Unknown";
        string? connStr = null;
        List<string> entityTypes = new();

        try
        {
            var dbProperty = contextType.GetProperty("Database");
            var dbFacade = dbProperty?.GetValue(dbContext);
            if (dbFacade != null)
            {
                var providerProp = dbFacade.GetType().GetProperty("ProviderName");
                provider = providerProp?.GetValue(dbFacade)?.ToString() ?? "Unknown";

                var getConnMethod = dbFacade.GetType().GetMethod("GetConnectionString");
                connStr = getConnMethod?.Invoke(dbFacade, null)?.ToString();
            }
        }
        catch { }

        // Get entity types from the model
        try
        {
            var modelProperty = contextType.GetProperty("Model");
            var model = modelProperty?.GetValue(dbContext);
            if (model != null)
            {
                var getEntitiesMethod = model.GetType().GetMethod("GetEntityTypes");
                var entities = getEntitiesMethod?.Invoke(model, null) as System.Collections.IEnumerable;
                if (entities != null)
                {
                    foreach (var entity in entities)
                    {
                        var clrTypeProp = entity.GetType().GetProperty("ClrType");
                        var clrType = clrTypeProp?.GetValue(entity) as Type;
                        if (clrType != null) entityTypes.Add(clrType.Name);
                    }
                }
            }
        }
        catch { }

        return new
        {
            type = contextType.FullName,
            provider,
            connection_string = connStr != null ? SecretMasker.MaskConnectionString(connStr) : "(not available)",
            entity_types = entityTypes,
        };
    }

    /// <summary>Per-query timeout for EF Core migration inspection.</summary>
    internal static TimeSpan DbQueryTimeout = TimeSpan.FromSeconds(10);

    [DebugTool("get_db_migrations", "List applied and pending database migrations for all DbContexts (10s timeout per query)")]
    public static async Task<object> GetDbMigrations()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var dbContextType = GetDbContextType();
        if (dbContextType == null)
            return new { error = "EF Core not loaded" };

        var contextTypes = ServiceDescriptorCache.Descriptors
            .Select(d => d.ServiceType)
            .Where(t => IsDbContext(t, dbContextType))
            .Distinct()
            .ToList();

        if (contextTypes.Count == 0)
            return new { message = "No DbContext registered" };

        using var scope = AgentContext.Services.CreateScope();
        var results = new List<object>();

        foreach (var ctxType in contextTypes)
        {
            var ctx = scope.ServiceProvider.GetService(ctxType);
            if (ctx == null) continue;

            try
            {
                var dbProperty = ctxType.GetProperty("Database");
                var dbFacade = dbProperty?.GetValue(ctx);
                if (dbFacade == null) continue;

                using var timeoutCts = new CancellationTokenSource(DbQueryTimeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);

                var applied = await InvokeMigrationListAsync(dbFacade, "GetAppliedMigrationsAsync", linkedCts.Token).ConfigureAwait(false);
                var pending = await InvokeMigrationListAsync(dbFacade, "GetPendingMigrationsAsync", linkedCts.Token).ConfigureAwait(false);

                results.Add(new
                {
                    context = ctxType.Name,
                    applied,
                    applied_count = applied.Count,
                    pending,
                    pending_count = pending.Count,
                });
            }
            catch (OperationCanceledException)
            {
                results.Add(new { context = ctxType.Name, error = $"migration query timed out after {(int)Math.Ceiling(DbQueryTimeout.TotalSeconds)}s" });
            }
            catch (Exception ex)
            {
                results.Add(new { context = ctxType.Name, error = ex.InnerException?.Message ?? ex.Message });
            }
        }

        return new { contexts = results };
    }

    private static async Task<List<string>> InvokeMigrationListAsync(object dbFacade, string methodName, CancellationToken ct)
    {
        var type = dbFacade.GetType();
        var methodWithCt = type.GetMethod(methodName, new[] { typeof(CancellationToken) });
        Task<IEnumerable<string>>? task = null;
        if (methodWithCt != null)
        {
            task = methodWithCt.Invoke(dbFacade, new object[] { ct }) as Task<IEnumerable<string>>;
        }
        else
        {
            var methodNoArgs = type.GetMethod(methodName, Type.EmptyTypes);
            if (methodNoArgs != null)
                task = methodNoArgs.Invoke(dbFacade, null) as Task<IEnumerable<string>>;
        }

        if (task == null) return new List<string>();
        try
        {
            var items = await task.WaitAsync(ct).ConfigureAwait(false);
            return items.ToList();
        }
        catch
        {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    [DebugTool("get_db_connection_stats", "Get database connection statistics for DbContexts")]
    public static object GetDbConnectionStats()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var dbContextType = GetDbContextType();
        if (dbContextType == null)
            return new { error = "EF Core not loaded" };

        var contextTypes = ServiceDescriptorCache.Descriptors
            .Select(d => d.ServiceType)
            .Where(t => IsDbContext(t, dbContextType))
            .Distinct()
            .ToList();

        if (contextTypes.Count == 0)
            return new { message = "No DbContext registered" };

        using var scope = AgentContext.Services.CreateScope();
        var stats = new List<object>();

        foreach (var ctxType in contextTypes)
        {
            var ctx = scope.ServiceProvider.GetService(ctxType);
            if (ctx == null) continue;

            try
            {
                var dbProperty = ctxType.GetProperty("Database");
                var dbFacade = dbProperty?.GetValue(ctx);
                if (dbFacade == null) continue;

                var providerProp = dbFacade.GetType().GetProperty("ProviderName");
                var provider = providerProp?.GetValue(dbFacade)?.ToString() ?? "Unknown";

                // GetDbConnection
                var getConnMethod = dbFacade.GetType().GetMethod("GetDbConnection");
                var conn = getConnMethod?.Invoke(dbFacade, null);
                var connState = conn?.GetType().GetProperty("State")?.GetValue(conn)?.ToString() ?? "Unknown";
                var connDb = conn?.GetType().GetProperty("Database")?.GetValue(conn)?.ToString() ?? "";
                var connStr = conn?.GetType().GetProperty("ConnectionString")?.GetValue(conn)?.ToString() ?? "";

                stats.Add(new
                {
                    context = ctxType.Name,
                    provider,
                    connection_state = connState,
                    database = connDb,
                    connection_string = SecretMasker.MaskConnectionString(connStr),
                });
            }
            catch (Exception ex)
            {
                stats.Add(new { context = ctxType.Name, error = ex.InnerException?.Message ?? ex.Message });
            }
        }

        return new { connections = stats };
    }

    // ── get_migration_history ──────────────────────────────────────────────────────────
    //
    // The other ports list applied migrations with the time they were applied and how long they took.
    // EF Core's history table (__EFMigrationsHistory) stores the migration ID alone: no timestamp, no
    // duration, no "current version" beyond the last ID. Those keys are answered with null and the reason,
    // never with a number that looks like one.

    internal const string MigrationHistoryLimitation =
        "EF Core's history table (__EFMigrationsHistory) records only migration IDs: applied_at and duration are not stored, so they are null; current is null because EF has no single version, the last applied ID is the newest one.";

    [DebugTool("get_migration_history",
        "Applied migrations per DbContext in the order EF Core reports them: history entries with version (the migration ID); applied_at and duration are null because EF Core's history table stores IDs only. "
        + "Pending migrations and counts are in get_db_migrations.")]
    public static async Task<object> GetMigrationHistory()
    {
        if (AgentContext.Services == null)
            return BuildMigrationHistory([], efLoaded: false, servicesAvailable: false, disposed: true);

        var dbContextType = GetDbContextType();
        if (dbContextType == null)
            return BuildMigrationHistory([], efLoaded: false, servicesAvailable: true, disposed: false);

        var contextTypes = ServiceDescriptorCache.Descriptors
            .Select(d => d.ServiceType)
            .Where(t => IsDbContext(t, dbContextType))
            .Distinct()
            .ToList();

        if (contextTypes.Count == 0)
            return BuildMigrationHistory([], efLoaded: true, servicesAvailable: true, disposed: false);

        var contexts = new List<(string Context, List<string> Applied, string? Error)>();
        using var scope = AgentContext.Services.CreateScope();
        foreach (var ctxType in contextTypes)
        {
            var ctx = scope.ServiceProvider.GetService(ctxType);
            if (ctx == null) continue;
            try
            {
                var dbFacade = ctxType.GetProperty("Database")?.GetValue(ctx);
                if (dbFacade == null)
                {
                    contexts.Add((ctxType.Name, [], "Database facade not available"));
                    continue;
                }
                using var timeoutCts = new CancellationTokenSource(DbQueryTimeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);
                var applied = await InvokeMigrationListAsync(dbFacade, "GetAppliedMigrationsAsync", linkedCts.Token).ConfigureAwait(false);
                contexts.Add((ctxType.Name, applied, null));
            }
            catch (OperationCanceledException)
            {
                contexts.Add((ctxType.Name, [], $"migration query timed out after {(int)Math.Ceiling(DbQueryTimeout.TotalSeconds)}s"));
            }
            catch (Exception ex)
            {
                contexts.Add((ctxType.Name, [], ex.InnerException?.Message ?? ex.Message));
            }
        }

        return BuildMigrationHistory(contexts, efLoaded: true, servicesAvailable: true, disposed: false);
    }

    internal static Dictionary<string, object?> BuildMigrationHistory(
        IReadOnlyList<(string Context, List<string> Applied, string? Error)> contexts, bool efLoaded, bool servicesAvailable, bool disposed)
    {
        var history = new List<Dictionary<string, object?>>();
        foreach (var c in contexts)
            foreach (var id in c.Applied)
                history.Add(new Dictionary<string, object?>
                {
                    ["context"] = c.Context,
                    ["version"] = id,
                    ["applied_at"] = null,
                    ["duration"] = null,
                });

        string? message = null;
        if (!servicesAvailable)
            message = "Service provider not available (no host, or disposed): migration history cannot be read.";
        else if (!efLoaded)
            message = "EF Core not loaded: no DbContext type was found in the process.";
        else if (contexts.Count == 0)
            message = "No DbContext registered.";

        return new Dictionary<string, object?>
        {
            ["configured"] = efLoaded && servicesAvailable && contexts.Count > 0,
            ["current"] = null,
            ["count"] = history.Count,
            ["history"] = history,
            ["contexts"] = contexts.Select(c => new Dictionary<string, object?>
            {
                ["context"] = c.Context,
                ["applied_count"] = c.Applied.Count,
                ["last_applied"] = c.Applied.Count > 0 ? c.Applied[^1] : null,
                ["error"] = c.Error,
            }).ToList<object>(),
            ["message"] = message,
            ["error"] = null,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["context_count"] = contexts.Count,
                ["history_table"] = "__EFMigrationsHistory",
                ["note"] = MigrationHistoryLimitation,
            },
        };
    }

    private static bool IsDbContext(Type? type, Type dbContextType)
    {
        if (type == null) return false;
        return type == dbContextType || type.IsSubclassOf(dbContextType);
    }

    private static string? TryGetConnectionString(Type contextType)
    {
        var config = AgentContext.Services?.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        if (config == null) return null;

        var name = contextType.Name.Replace("Context", "");
        return config[$"ConnectionStrings:{contextType.Name}"] ??
               config[$"ConnectionStrings:{name}"] ??
               config.GetConnectionString(contextType.Name) ??
               config.GetConnectionString(name);
    }
}
