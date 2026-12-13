using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// Feature flag entry record.
/// </summary>
public record FeatureFlagEntry(
    string Name,
    bool Enabled,
    string Variant,
    DateTimeOffset RegisteredAt
);

/// <summary>
/// Static feature flag registry. Call FeatureFlagRegistry.RegisterFeatureFlag() at startup.
/// Also detects Microsoft.FeatureManagement if referenced.
/// </summary>
public static class FeatureFlagRegistry
{
    private static readonly ConcurrentDictionary<string, FeatureFlagEntry> _flags = new();

    public static void RegisterFeatureFlag(string name, bool enabled, string variant = "default")
    {
        _flags[name] = new FeatureFlagEntry(name, enabled, variant, DateTimeOffset.UtcNow);
    }

    public static List<FeatureFlagEntry> GetAll() => _flags.Values.ToList();

    public static FeatureFlagEntry? Get(string name) =>
        _flags.GetValueOrDefault(name);

    public static bool TryEvaluate(string name, out bool enabled)
    {
        var flag = _flags.GetValueOrDefault(name);
        enabled = flag?.Enabled ?? false;
        return flag != null;
    }
}

/// <summary>
/// Feature flag inspector — list and evaluate feature flags.
/// </summary>
public static class FeatureFlagInspector
{
    private static readonly TimeSpan FeatureFlagTimeout = TimeSpan.FromSeconds(5);

    [DebugTool("get_feature_flags", "List registered feature flags with their state (on/off, variant)")]
    public static async Task<object> GetFeatureFlags()
    {
        var flags = FeatureFlagRegistry.GetAll();

        // Try to detect Microsoft.FeatureManagement
        var fmFlags = new List<object>();
        try
        {
            // Attempt to resolve IFeatureManager if the library is referenced
            var fmType = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Microsoft.FeatureManagement")
                ?.GetType("Microsoft.FeatureManagement.IFeatureManager");

            if (fmType != null && AgentContext.Services != null)
            {
                var fm = AgentContext.Services.GetService(fmType);
                if (fm != null)
                {
                    using var timeoutCts = new CancellationTokenSource(FeatureFlagTimeout);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);

                    var getFeatureNamesAsync = fmType.GetMethod("GetFeatureNamesAsync");
                    if (getFeatureNamesAsync != null)
                    {
                        var enumerable = getFeatureNamesAsync.Invoke(fm, null);
                        if (enumerable is IAsyncEnumerable<string> asyncNames)
                        {
                            var isEnabledAsync = fmType.GetMethod("IsEnabledAsync", new[] { typeof(string) });
                            await foreach (var flagName in asyncNames.WithCancellation(linkedCts.Token).ConfigureAwait(false))
                            {
                                if (isEnabledAsync?.Invoke(fm, new object[] { flagName }) is Task<bool> enabledTask)
                                {
                                    var isEnabled = await enabledTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                                    fmFlags.Add(new
                                    {
                                        name = flagName,
                                        enabled = isEnabled,
                                        source = "Microsoft.FeatureManagement",
                                    });
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { /* FeatureManagement not referenced, timed out, or not configured */ }

        // Merge: registered flags take precedence, then FM-detected ones
        var registeredNames = flags.Select(f => f.Name).ToHashSet();
        var allFlags = flags.Select(f => new
        {
            name = f.Name,
            enabled = f.Enabled,
            variant = f.Variant,
            registered_at = f.RegisteredAt.ToString("o"),
            source = "FeatureFlagRegistry",
        }).Cast<object>().ToList();

        foreach (var f in fmFlags)
        {
            dynamic d = f;
            if (!registeredNames.Contains((string)d.name))
                allFlags.Add(f);
        }

        return new
        {
            total = allFlags.Count,
            flags = allFlags,
            feature_management_detected = fmFlags.Count > 0,
        };
    }

    [DebugTool("evaluate_flag", "Evaluate a specific feature flag by name")]
    public static object EvaluateFlag([ToolParam("Name of the feature flag to evaluate")] string flag_name)
    {
        if (string.IsNullOrWhiteSpace(flag_name))
            return new { error = "flag key is required: pass the name of the feature flag to evaluate" };

        // First check our registry
        var flag = FeatureFlagRegistry.Get(flag_name);
        if (flag != null)
        {
            return new
            {
                flag_name = flag.Name,
                enabled = flag.Enabled,
                variant = flag.Variant,
                source = "FeatureFlagRegistry",
                evaluated_at = DateTimeOffset.UtcNow.ToString("o"),
            };
        }

        // Try Microsoft.FeatureManagement with a bounded timeout
        try
        {
            var fmType = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Microsoft.FeatureManagement")
                ?.GetType("Microsoft.FeatureManagement.IFeatureManager");

            if (fmType != null && AgentContext.Services != null)
            {
                var fm = AgentContext.Services.GetService(fmType);
                if (fm != null)
                {
                    var isEnabledAsync = fmType.GetMethod("IsEnabledAsync", new[] { typeof(string) });
                    if (isEnabledAsync?.Invoke(fm, new object[] { flag_name }) is Task<bool> task)
                    {
                        using var timeoutCts = new CancellationTokenSource(FeatureFlagTimeout);
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);
                        var enabled = task.WaitAsync(linkedCts.Token).GetAwaiter().GetResult();
                        return new
                        {
                            flag_name,
                            enabled,
                            source = "Microsoft.FeatureManagement",
                            evaluated_at = DateTimeOffset.UtcNow.ToString("o"),
                        };
                    }
                }
            }
        }
        catch { }

        return new
        {
            error = $"Flag '{flag_name}' not found",
            hint = "Register flags with FeatureFlagRegistry.RegisterFeatureFlag(name, enabled, variant) or configure Microsoft.FeatureManagement.",
        };
    }
}
