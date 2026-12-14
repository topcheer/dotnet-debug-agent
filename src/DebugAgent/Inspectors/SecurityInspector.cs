using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DebugAgents;

/// <summary>
/// Security inspector — authentication schemes, authorization policies, CORS configuration.
/// </summary>
public static class SecurityInspector
{
    [DebugTool("get_auth_config", "List registered authentication schemes (JWT bearer, cookies, OpenID, etc.)")]
    public static object GetAuthConfig()
    {
        var services = AgentContext.Services;
        if (services == null)
            return new { error = "Service provider not available" };

        var schemes = new List<object>();

        try
        {
            // AuthenticationOptions lives in Microsoft.AspNetCore.Authentication
            var authOptions = services.GetService(
                Type.GetType("Microsoft.AspNetCore.Authentication.AuthenticationOptions, Microsoft.AspNetCore.Authentication")
                ?? Type.GetType("Microsoft.AspNetCore.Authentication.AuthenticationOptions, Microsoft.AspNetCore.Authentication.Core")
                ?? Type.GetType("Microsoft.AspNetCore.Authentication.AuthenticationOptions")!);

            if (authOptions != null)
            {
                var schemeMapProp = authOptions.GetType().GetProperty("SchemeMap");
                if (schemeMapProp?.GetValue(authOptions) is System.Collections.IDictionary dict)
                {
                    foreach (System.Collections.DictionaryEntry entry in dict)
                    {
                        var scheme = entry.Value;
                        var sType = scheme?.GetType();
                        schemes.Add(new
                        {
                            name = sType?.GetProperty("Name")?.GetValue(scheme)?.ToString() ?? entry.Key?.ToString() ?? "",
                            handler_type = sType?.GetProperty("HandlerType")?.GetValue(scheme)?.ToString() ?? "",
                            display_name = sType?.GetProperty("DisplayName")?.GetValue(scheme)?.ToString() ?? "",
                        });
                    }
                }
            }
        }
        catch { /* Authentication not configured */ }

        // Also try reading from IConfiguration
        var configSchemes = new Dictionary<string, object?>();
        try
        {
            var config = services.GetService<IConfiguration>();
            var authSection = config?.GetSection("Authentication");
            if (authSection != null)
            {
                foreach (var child in authSection.GetChildren())
                    configSchemes[child.Key] = SecretMasker.MaskIfSecretOrNull(child.Key, child.Value);
            }
        }
        catch { }

        return new
        {
            registered_schemes = schemes,
            scheme_count = schemes.Count,
            config_authentication = configSchemes.Count > 0 ? configSchemes : null,
        };
    }

    [DebugTool("get_authorization_policies", "List authorization policies and their requirements")]
    public static object GetAuthorizationPolicies()
    {
        var services = AgentContext.Services;
        if (services == null)
            return new { error = "Service provider not available" };

        var policies = new List<object>();

        try
        {
            // AuthorizationOptions is in Microsoft.AspNetCore.Authorization
            var authzOptionsType = Type.GetType("Microsoft.AspNetCore.Authorization.AuthorizationOptions, Microsoft.AspNetCore.Authorization")
                ?? Type.GetType("Microsoft.AspNetCore.Authorization.AuthorizationOptions, Microsoft.AspNetCore.Authorization.Core")
                ?? Type.GetType("Microsoft.AspNetCore.Authorization.AuthorizationOptions")!;

            if (authzOptionsType != null)
            {
                var authzOptions = services.GetService(authzOptionsType);
                if (authzOptions != null)
                {
                    // Access the internal policy map
                    var policyMapField = authzOptionsType.GetField("_policies", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?? authzOptionsType.GetField("_policyMap", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?? authzOptionsType.GetField("_policies", BindingFlags.NonPublic | BindingFlags.Instance);

                    var policyMapProp = authzOptionsType.GetProperty("PolicyMap", BindingFlags.NonPublic | BindingFlags.Instance);

                    System.Collections.IDictionary? policyMap = null;
                    if (policyMapField != null)
                        policyMap = policyMapField.GetValue(authzOptions) as System.Collections.IDictionary;
                    else if (policyMapProp != null)
                        policyMap = policyMapProp.GetValue(authzOptions) as System.Collections.IDictionary;

                    if (policyMap != null)
                    {
                        foreach (System.Collections.DictionaryEntry entry in policyMap)
                        {
                            var policy = entry.Value;
                            var pType = policy?.GetType();
                            var requirements = pType?.GetProperty("Requirements")?.GetValue(policy) as System.Collections.IEnumerable;
                            var reqList = new List<string>();
                            if (requirements != null)
                            {
                                foreach (var req in requirements)
                                    reqList.Add(req?.GetType().Name ?? "Unknown");
                            }
                            policies.Add(new
                            {
                                name = entry.Key?.ToString() ?? "",
                                requirements = reqList,
                            });
                        }
                    }
                }
            }
        }
        catch { /* Authorization not configured */ }

        return new
        {
            policies,
            count = policies.Count,
        };
    }

    // ── get_cors_config (M8 contract) ────────────────────────────────────────────
    //
    // The common keys of the contract are added next to the keys the tool had (`default_policy_name`,
    // `default_policy`). The policy is read from AspNetCore.Cors when the host has one; otherwise what is
    // in effect is the agent's own CORS policy (DEBUG_AGENT_CORS_ORIGIN), reported with source `debug-agent`.

    [DebugTool("get_cors_config", "CORS policy in effect: allowed origins, methods, headers, exposed headers, credentials, preflight max age and where it was read from (the host's AspNetCore.Cors policy, or the agent's own)")]
    public static object GetCorsConfig()
    {
        var services = AgentContext.Services;
        if (services == null)
            return CorsAnswer(false, null, null, null, null, null, null, null, null,
                "Service provider not available: the agent was not added with AddDebugAgent(), so neither the host's CORS policy nor the agent's own can be read.",
                error: "Service provider not available");

        Dictionary<string, object?>? fromHost = null;
        try
        {
            var corsOptionsType = Type.GetType("Microsoft.AspNetCore.Cors.Infrastructure.CorsOptions, Microsoft.AspNetCore.Cors")
                ?? Type.GetType("Microsoft.AspNetCore.Cors.Infrastructure.CorsOptions, Microsoft.AspNetCore.Cors.Infrastructure");
            if (corsOptionsType != null)
            {
                // AddCors registers IOptions<CorsOptions>; a CorsOptions instance itself is accepted too.
                var wrapped = services.GetService(typeof(IOptions<>).MakeGenericType(corsOptionsType));
                var corsOptions = wrapped?.GetType().GetProperty("Value")?.GetValue(wrapped) ?? services.GetService(corsOptionsType);
                if (corsOptions != null)
                {
                    var defaultPolicyName = corsOptionsType.GetProperty("DefaultPolicyName")?.GetValue(corsOptions);
                    var getPolicy = corsOptionsType.GetMethod("GetPolicy");
                    // GetPolicy throws on a null name: the default policy lives under DefaultPolicyName.
                    var policy = defaultPolicyName == null ? null : getPolicy?.Invoke(corsOptions, new[] { defaultPolicyName });
                    if (policy != null)
                        fromHost = HostPolicy(policy, defaultPolicyName);
                }
            }
        }
        catch { /* CORS not referenced or not configured: the agent's own policy applies */ }

        if (fromHost != null)
            return fromHost;

        // The agent's own policy: the middleware sends these headers on every agent route.
        if (!AgentContext.TryGetService<AgentConfig>(out var cfg, out var cfgDisposed))
        {
            return CorsAnswer(false, null, null, null, null, null, null, null, null,
                cfgDisposed
                    ? "Host service provider is unavailable (disposed); CORS policy cannot be read."
                    : "No CORS policy found: the host has none (AddCors) and the agent's own configuration is not registered.");
        }

        var origin = string.IsNullOrEmpty(cfg.CorsOrigin) ? "*" : cfg.CorsOrigin;
        var sameOriginOnly = origin == "*" && !string.IsNullOrEmpty(cfg.ApiKey);
        return CorsAnswer(
            detected: true,
            source: "debug-agent",
            origins: sameOriginOnly ? new List<string>() : new List<string> { origin },
            allowAllOrigins: origin == "*" && !sameOriginOnly,
            methods: new List<string> { "GET", "POST", "OPTIONS" },
            headers: new List<string> { "Content-Type", "Authorization", "X-API-Key" },
            exposeHeaders: null,
            allowCredentials: false,
            maxAge: null,
            message: sameOriginOnly
                ? "Same-origin only: an API key is set and DEBUG_AGENT_CORS_ORIGIN is *, so the agent sends no CORS headers."
                : "The host has no CORS policy; this is the debug agent's own policy (DEBUG_AGENT_CORS_ORIGIN).");
    }

    private static Dictionary<string, object?> HostPolicy(object policy, object? defaultPolicyName)
    {
        var type = policy.GetType();
        var allowAnyOrigin = type.GetProperty("AllowAnyOrigin")?.GetValue(policy) as bool? ?? false;
        var allowAnyMethod = type.GetProperty("AllowAnyMethod")?.GetValue(policy) as bool? ?? false;
        var allowAnyHeader = type.GetProperty("AllowAnyHeader")?.GetValue(policy) as bool? ?? false;
        var allowCredentials = (type.GetProperty("SupportsCredentials")?.GetValue(policy) as bool? ?? false)
            || (type.GetProperty("AllowCredentials")?.GetValue(policy) as bool? ?? false);
        var maxAge = type.GetProperty("PreflightMaxAge")?.GetValue(policy) as TimeSpan?;
        List<string> ListOf(string property)
        {
            var values = type.GetProperty(property)?.GetValue(policy) as System.Collections.IEnumerable;
            return values?.Cast<object?>().Select(v => v?.ToString() ?? "").Where(v => v.Length > 0).ToList() ?? new List<string>();
        }

        var origins = ListOf("Origins");
        var methods = ListOf("Methods");
        var headers = ListOf("Headers");
        var exposed = ListOf("ExposedHeaders");

        var answer = CorsAnswer(
            detected: true,
            source: "AspNetCore.Cors",
            origins: allowAnyOrigin ? new List<string> { "*" } : origins.Count > 0 ? origins : null,
            allowAllOrigins: allowAnyOrigin,
            methods: (allowAnyMethod ? new List<string> { "*" } : methods).Select(m => m.ToUpperInvariant()).ToList(),
            headers: allowAnyHeader ? new List<string> { "*" } : headers.Count > 0 ? headers : null,
            exposeHeaders: exposed.Count > 0 ? exposed : null,
            allowCredentials: allowCredentials,
            maxAge: maxAge.HasValue ? (int?)Math.Round(maxAge.Value.TotalSeconds) : null,
            message: null);
        answer["default_policy_name"] = defaultPolicyName;
        answer["default_policy"] = new
        {
            allow_any_origin = allowAnyOrigin,
            allow_any_method = allowAnyMethod,
            allow_any_header = allowAnyHeader,
            allow_credentials = allowCredentials,
            allowed_origins = string.Join(", ", origins),
            allowed_methods = string.Join(", ", methods),
            allowed_headers = string.Join(", ", headers),
        };
        return answer;
    }

    private static Dictionary<string, object?> CorsAnswer(
        bool detected, string? source, List<string>? origins, bool? allowAllOrigins, List<string>? methods,
        List<string>? headers, List<string>? exposeHeaders, bool? allowCredentials, int? maxAge, string? message,
        string? error = null) => new()
    {
        ["detected"] = detected,
        ["source"] = source,
        ["origins"] = origins,
        ["allow_all_origins"] = allowAllOrigins,
        ["methods"] = methods,
        ["headers"] = headers,
        ["expose_headers"] = exposeHeaders,
        ["allow_credentials"] = allowCredentials,
        ["max_age"] = maxAge,
        ["message"] = message,
        ["default_policy_name"] = null,
        ["default_policy"] = null,
        ["error"] = error,
    };
}
