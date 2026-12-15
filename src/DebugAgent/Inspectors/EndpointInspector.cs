using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// HTTP endpoint routing inspector — lists all registered routes.
/// </summary>
public static class EndpointInspector
{
    [DebugTool("get_endpoints", "List all registered HTTP endpoints with method, path, and handler")]
    public static object GetEndpoints()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var endpointDataSource = AgentContext.Services.GetService<EndpointDataSource>();
        if (endpointDataSource == null)
            return new { error = "EndpointDataSource not available" };

        var endpoints = endpointDataSource.Endpoints.OfType<RouteEndpoint>().Select(e =>
        {
            var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.ToList() ?? new List<string>();
            var displayName = e.DisplayName ?? e.RoutePattern.RawText ?? "";
            var handlerAttr = e.Metadata.FirstOrDefault(m => m.GetType().Name.Contains("MethodInfo"));

            return new
            {
                pattern = e.RoutePattern.RawText ?? "",
                methods = methods.Count > 0 ? string.Join(",", methods) : "ANY",
                display_name = displayName,
                order = e.Order,
                metadata_count = e.Metadata.Count,
                handler_type = handlerAttr?.GetType().Name ?? "",
            };
        }).ToList();

        return new { total = endpoints.Count, endpoints };
    }

    // ── get_routes (M8 contract) ────────────────────────────────────────────────────────
    //
    // ASP.NET Core has one routing model, EndpointDataSource, so `framework` is always "aspnetcore" and the
    // pattern is the route template as written (/users/{id}). The handler name is the endpoint or route name
    // when one was given, else controller.action for MVC, else the method of a minimal API, else null.

    [DebugTool("get_routes",
        "Every route the application registered (ASP.NET Core endpoint routing): path pattern as written (/users/{id}), HTTP methods in upper case, and the handler "
        + "(endpoint name, route name, controller.action or the minimal API method; null when none). get_endpoints has the same routes with display name, order and metadata count.")]
    public static object GetRoutes([ToolParam("Only this framework; the only framework is aspnetcore, so the parameter only needs to match it", Required = false)] string? framework = null)
    {
        if (AgentContext.Services == null)
            return new Dictionary<string, object?>
            {
                ["framework"] = null,
                ["route_count"] = 0,
                ["routes"] = new List<object>(),
                ["message"] = "Service provider not available (no host, or disposed): routes come from the host's EndpointDataSource.",
                ["dotnet"] = new Dictionary<string, object?> { ["frameworks"] = new[] { "aspnetcore" }, ["data_sources"] = new List<string>() },
            };

        List<EndpointDataSource> sources;
        try
        {
            sources = AgentContext.Services.GetServices<EndpointDataSource>().ToList();
        }
        catch (ObjectDisposedException)
        {
            sources = new List<EndpointDataSource>();
        }

        if (!string.IsNullOrEmpty(framework) && !string.Equals(framework, "aspnetcore", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, object?>
            {
                ["framework"] = null,
                ["route_count"] = 0,
                ["routes"] = new List<object>(),
                ["message"] = $"No routing framework named '{framework}': this host routes with ASP.NET Core endpoint routing (framework: aspnetcore).",
                ["dotnet"] = new Dictionary<string, object?> { ["frameworks"] = new[] { "aspnetcore" }, ["data_sources"] = sources.Select(s => s.GetType().Name).ToList() },
            };
        }

        if (sources.Count == 0)
        {
            return new Dictionary<string, object?>
            {
                ["framework"] = null,
                ["route_count"] = 0,
                ["routes"] = new List<object>(),
                ["message"] = "No EndpointDataSource in the host's service provider: routes are the ones the application mapped with MapGet/MapControllers/MapControllerRoute and friends; an app that only uses middleware has none.",
                ["dotnet"] = new Dictionary<string, object?> { ["frameworks"] = new[] { "aspnetcore" }, ["data_sources"] = new List<string>() },
            };
        }

        var endpoints = sources.SelectMany(s => s.Endpoints).ToList();
        var routes = new List<object>();
        var nonRoute = 0;
        foreach (var endpoint in endpoints)
        {
            if (endpoint is not RouteEndpoint route)
            {
                nonRoute++;
                continue;
            }
            var methods = route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods
                .Select(m => m.ToUpperInvariant()).Distinct().OrderBy(m => m, StringComparer.Ordinal).ToList() ?? new List<string>();
            routes.Add(new Dictionary<string, object?>
            {
                ["framework"] = "aspnetcore",
                ["path"] = route.RoutePattern.RawText ?? "",
                ["methods"] = methods,
                ["name"] = HandlerName(route),
                ["display_name"] = route.DisplayName,
                ["order"] = route.Order,
            });
        }

        return new Dictionary<string, object?>
        {
            ["framework"] = "aspnetcore",
            ["route_count"] = routes.Count,
            ["routes"] = routes,
            ["message"] = routes.Count == 0 ? "The endpoint data sources hold no route endpoint (only non-route endpoints such as health checks or hubs)." : null,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["frameworks"] = new[] { "aspnetcore" },
                ["data_sources"] = sources.Select(s => s.GetType().Name).ToList(),
                ["endpoint_count"] = endpoints.Count,
                ["non_route_endpoints"] = nonRoute,
                ["method_convention"] = "upper case as the runtime reports it; an empty array when the route accepts any method",
            },
        };
    }

    // The handler of a route endpoint: explicit endpoint or route name, else controller.action, else the
    // method behind a minimal API, else null.
    internal static string? HandlerName(RouteEndpoint route)
    {
        var endpointName = route.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName;
        if (!string.IsNullOrEmpty(endpointName)) return endpointName;
        var routeName = route.Metadata.GetMetadata<RouteNameMetadata>()?.RouteName;
        if (!string.IsNullOrEmpty(routeName)) return routeName;

        var action = route.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>();
        if (action != null)
            return $"{action.ControllerName}.{action.ActionName}";

        var method = route.Metadata.OfType<MethodInfo>().FirstOrDefault();
        if (method != null && !method.Name.StartsWith('<'))
            return method.DeclaringType != null ? $"{method.DeclaringType.Name}.{method.Name}" : method.Name;

        if (route.RoutePattern.Defaults.TryGetValue("controller", out var controller) && route.RoutePattern.Defaults.TryGetValue("action", out var act))
            return $"{controller}.{act}";
        if (route.RoutePattern.Defaults.TryGetValue("page", out var page))
            return page?.ToString();

        return null;
    }

    [DebugTool("get_endpoint_detail", "Get metadata details for endpoints matching a path pattern")]
    public static object GetEndpointDetail([ToolParam("Path pattern to search (partial match)")] string pattern)
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var endpointDataSource = AgentContext.Services.GetService<EndpointDataSource>();
        if (endpointDataSource == null)
            return new { error = "EndpointDataSource not available" };

        var matches = endpointDataSource.Endpoints.OfType<RouteEndpoint>()
            .Where(e => (e.RoutePattern.RawText ?? "").Contains(pattern, StringComparison.OrdinalIgnoreCase))
            .Select(e =>
            {
                var metadata = e.Metadata.Select(m => new
                {
                    type = m.GetType().Name,
                    @namespace = m.GetType().Namespace ?? "",
                }).ToList();

                var httpMethods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.ToList() ?? new List<string>();

                return new
                {
                    pattern = e.RoutePattern.RawText,
                    methods = httpMethods.Count > 0 ? string.Join(",", httpMethods) : "ANY",
                    display_name = e.DisplayName ?? "",
                    order = e.Order,
                    metadata,
                };
            })
            .ToList();

        if (matches.Count == 0)
            return new { error = $"No endpoints matching '{pattern}'" };

        return new { count = matches.Count, endpoints = matches };
    }
}
