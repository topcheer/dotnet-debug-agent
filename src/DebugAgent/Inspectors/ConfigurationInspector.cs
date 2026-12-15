using System.Collections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// Configuration inspector — lists config sources, keys, and values with secret masking.
/// </summary>
public static class ConfigurationInspector
{
    [DebugTool("get_configuration_sources", "List all configuration providers (JSON, env vars, command line, etc.)")]
    public static object GetConfigurationSources()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var config = AgentContext.Services.GetService<IConfiguration>() as IConfigurationRoot;
        if (config == null)
            return new { error = "IConfigurationRoot not available" };

        var sources = config.Providers.Select((p, i) =>
        {
            var keyCount = 0;
            foreach (var _ in p.GetChildKeys([], null))
                keyCount++;

            return new
            {
                index = i,
                type = p.GetType().Name,
                @namespace = p.GetType().Namespace ?? "",
                top_level_keys = keyCount,
            };
        }).ToList();

        return new { total = sources.Count, sources };
    }

    // ── get_config_sources (M8 contract) ────────────────────────────────────────────────
    //
    // "Why is this value wrong" needs the winning source per key. .NET's IConfiguration is a stack of
    // providers in which a later provider overrides an earlier one; the winner of a key is the last provider
    // that has it. That provider's type says the source class: environment variables are env, files are file,
    // the command line is override, in-memory collections are default.

    private static readonly Dictionary<string, IConfiguration> Configurations = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a configuration built outside the host's service provider for <c>get_config_sources</c>
    /// (every <c>IConfiguration</c> of the service provider is reported without registration).
    /// </summary>
    public static void RegisterConfiguration(string name, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(name) || configuration == null) return;
        lock (Configurations) Configurations[name] = configuration;
    }

    /// <summary>Removes a configuration registered with <see cref="RegisterConfiguration"/>.</summary>
    public static void UnregisterConfiguration(string name)
    {
        lock (Configurations) Configurations.Remove(name);
    }

    internal static void ResetForTests()
    {
        lock (Configurations) Configurations.Clear();
    }

    internal static readonly string ConfigSourcesHint =
        "Sources come from the IConfiguration providers of the host's service provider (and of configurations registered with ConfigurationInspector.RegisterConfiguration): the last provider that has a key wins. " +
        "Environment variables -> env, JSON/XML/INI/user-secret files -> file, the command line -> override, in-memory collections -> default, any other provider -> unknown. " +
        $"Keys the application set itself are listed before environment variables and at most {MaxKeysPerConfiguration} keys per configuration are listed (the totals are in dotnet.configurations). Values are not included; see get_configuration_keys.";

    private const int MaxKeysPerConfiguration = 300;

    private static int SourceRank(string source) => source switch
    {
        "override" => 0,
        "file" => 1,
        "default" => 2,
        "unknown" => 3,
        _ => 4, // env last: a host configuration holds every environment variable as a key
    };

    [DebugTool("get_config_sources",
        "Where the value of every configuration key comes from: per configuration and key the winning source (env, file, override, default, unknown), from the stack of configuration providers. "
        + "Answers \"why is this value wrong\" without the values (get_configuration_keys has them).")]
    public static object GetConfigSources([ToolParam("Only the configuration registered under this name; omitted: every configuration", Required = false)] string? config_name = null)
    {
        var roots = new List<(string Name, IConfiguration Configuration)>();
        if (AgentContext.Services != null)
        {
            try
            {
                var fromDi = AgentContext.Services.GetServices<IConfiguration>().ToList();
                var seen = new HashSet<IConfiguration>(ReferenceEqualityComparer.Instance);
                var index = 0;
                foreach (var configuration in fromDi)
                {
                    if (configuration == null || !seen.Add(configuration)) continue;
                    index++;
                    roots.Add((fromDi.Count(n => n != null) > 1 ? $"configuration[{index}]" : "IConfiguration", configuration));
                }
            }
            catch (ObjectDisposedException)
            {
                // the host's service provider is gone: registered configurations below still answer
            }
        }
        IConfiguration[] registered;
        lock (Configurations) registered = Configurations.ToArray().Select(kv => kv.Value).ToArray();
        var registeredNames = new List<string>();
        lock (Configurations) registeredNames.AddRange(Configurations.Keys);
        for (var i = 0; i < registered.Length; i++)
        {
            if (roots.Any(r => ReferenceEquals(r.Configuration, registered[i]))) continue;
            roots.Add((registeredNames[i], registered[i]));
        }

        var knownCount = roots.Count;
        if (!string.IsNullOrEmpty(config_name))
            roots = roots.Where(r => r.Name == config_name).ToList();

        var providerFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var configs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var details = new List<object>();
        var truncatedAny = false;
        foreach (var (name, configuration) in roots)
        {
            if (configuration is not IConfigurationRoot root)
            {
                configs[name] = [];
                details.Add(new { name, root = false, note = "Not an IConfigurationRoot: its providers cannot be enumerated; register the root configuration instead." });
                continue;
            }

            // Every key with its winning source. A host configuration holds every environment variable as a
            // key, so the keys the application set itself are listed first and the per-configuration list is
            // capped; the totals say how many there are.
            var all = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in configuration.AsEnumerable())
            {
                if (value == null || configuration[key] == null) continue;
                all[key] = SourceOf(root, key, providerFiles, depth: 0);
            }

            var ordered = all
                .OrderBy(kv => SourceRank(kv.Value))
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .ToList();
            var truncated = ordered.Count > MaxKeysPerConfiguration;
            if (truncated) truncatedAny = true;
            var keys = ordered.Take(MaxKeysPerConfiguration).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            configs[name] = keys;
            details.Add(new { name, root = true, providers = root.Providers.Select(p => p.GetType().Name).ToList(), key_count = all.Count, listed_key_count = keys.Count, truncated });
        }

        var selected = configs.Count > 0;
        string? message = null;
        if (!selected)
        {
            message = knownCount == 0
                ? (AgentContext.Services == null
                    ? "Service provider not available (no host, or disposed) and no configuration registered: register one with ConfigurationInspector.RegisterConfiguration(name, IConfiguration)."
                    : "No IConfiguration in the host's service provider and none registered: register one with ConfigurationInspector.RegisterConfiguration(name, IConfiguration).")
                : $"No configuration named '{config_name}'.";
        }

        return new Dictionary<string, object?>
        {
            ["count"] = configs.Count,
            ["configs"] = configs,
            ["config_name"] = config_name,
            ["hint"] = ConfigSourcesHint,
            ["message"] = message ?? (truncatedAny ? $"Some configurations list more than {MaxKeysPerConfiguration} keys: the ones shown are those the application set itself (command line, files, in-memory) and then environment variables; dotnet.configurations gives the totals." : null),
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["configurations"] = details,
                ["key_count"] = configs.Values.Sum(k => k.Count),
                ["truncated"] = truncatedAny,
                ["granularity"] = "key",
                ["provider_files"] = providerFiles,
                ["registered_configurations"] = registeredNames.OrderBy(n => n, StringComparer.Ordinal).ToList(),
            },
        };
    }

    // The source class of the last provider of the root that has the key; a chained provider is followed
    // into the configuration it wraps. No provider has the key (a value built from several) -> unknown.
    internal static string SourceOf(IConfigurationRoot root, string key, Dictionary<string, string>? providerFiles, int depth)
    {
        if (depth > 8) return "unknown";
        var providers = root.Providers.ToList();
        for (var i = providers.Count - 1; i >= 0; i--)
        {
            var provider = providers[i];
            bool has;
            try { has = provider.TryGet(key, out _); }
            catch (ObjectDisposedException) { continue; }
            if (!has) continue;

            var type = provider.GetType();
            var name = type.Name;
            if (name.Contains("EnvironmentVariables", StringComparison.Ordinal)) return "env";
            if (name.Contains("CommandLine", StringComparison.Ordinal)) return "override";
            if (name.Contains("UserSecrets", StringComparison.OrdinalIgnoreCase)) return "file";
            if (typeof(FileConfigurationProvider).IsAssignableFrom(type) || name.Contains("Json", StringComparison.Ordinal)
                || name.Contains("Xml", StringComparison.Ordinal) || name.Contains("Ini", StringComparison.Ordinal))
            {
                RecordFile(type, provider, providerFiles);
                return "file";
            }
            if (name.Contains("Memory", StringComparison.Ordinal)) return "default";
            if (provider is ChainedConfigurationProvider chained && chained.Configuration is IConfigurationRoot inner)
                return SourceOf(inner, key, providerFiles, depth + 1);
            return "unknown";
        }
        return "unknown";
    }

    private static void RecordFile(Type providerType, IConfigurationProvider provider, Dictionary<string, string>? files)
    {
        if (files == null) return;
        try
        {
            var source = providerType.GetProperty("Source")?.GetValue(provider);
            var path = source?.GetType().GetProperty("Path")?.GetValue(source) as string;
            if (!string.IsNullOrEmpty(path)) files[providerType.Name] = path;
        }
        catch
        {
            // The file path is a convenience; without it the source class alone is reported.
        }
    }

    [DebugTool("get_configuration_keys", "List all configuration keys and values (secrets masked)")]
    public static object GetConfigurationKeys(string prefix = "")
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var config = AgentContext.Services.GetService<IConfiguration>() as IConfigurationRoot;
        if (config == null)
            return new { error = "IConfigurationRoot not available" };

        var result = new Dictionary<string, string>();
        CollectKeys(config, prefix, result);

        return new { total = result.Count, configuration = result };
    }

    [DebugTool("get_configuration_value", "Get the value of a specific configuration key and which provider it comes from")]
    public static object GetConfigurationValue([ToolParam("Configuration key (e.g. 'ConnectionStrings:DefaultConnection')")] string key)
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var config = AgentContext.Services.GetService<IConfiguration>() as IConfigurationRoot;
        if (config == null)
            return new { error = "IConfigurationRoot not available" };

        var value = config[key];
        if (value == null)
            return new { error = $"Key '{key}' not found in any configuration source" };

        // Find which provider provides this value
        string? sourceProvider = null;
        foreach (var provider in config.Providers)
        {
            if (provider.TryGet(key, out var providerValue))
            {
                sourceProvider = provider.GetType().Name;
                break;
            }
        }

        return new
        {
            key,
            value = SecretMasker.MaskIfSecret(key, value),
            source_provider = sourceProvider ?? "Unknown",
        };
    }

    private static void CollectKeys(IConfiguration config, string prefix, Dictionary<string, string> result)
    {
        foreach (var child in config.GetChildren())
        {
            var fullKey = string.IsNullOrEmpty(prefix) ? child.Key : $"{prefix}:{child.Key}";

            if (child.Value != null)
            {
                result[fullKey] = SecretMasker.MaskIfSecret(fullKey, child.Value);
            }

            var children = child.GetChildren().ToList();
            if (children.Count > 0)
            {
                CollectKeys(child, fullKey, result);
            }
        }
    }
}
