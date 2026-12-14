using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// Global static context providing access to the ASP.NET Core service provider.
/// Set during MapDebugAgent(), used by framework-level inspectors.
/// </summary>
public static class AgentContext
{
    /// <summary>The root service provider, available after MapDebugAgent().</summary>
    public static IServiceProvider? Services { get; private set; }

    /// <summary>The WebApplication instance, available after MapDebugAgent().</summary>
    public static WebApplication? App { get; private set; }

    internal static void Initialize(WebApplication app)
    {
        App = app;
        Services = app.Services;
        try
        {
            var lifetime = app.Services.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
            lifetime?.ApplicationStopped.Register(() =>
            {
                // Clear only if this host is still the active one (never wipe a replacement host).
                if (ReferenceEquals(App, app))
                {
                    App = null;
                    Services = null;
                }
            });
        }
        catch
        {
            // Ignore if the host's lifetime cannot be queried.
        }
    }

    /// <summary>
    /// Resolves <typeparamref name="T"/> from <see cref="Services"/>, returning <see langword="false"/>
    /// with <paramref name="disposed"/> set to <see langword="true"/> when the provider has been disposed
    /// (for example during host shutdown or replacement).
    /// </summary>
    internal static bool TryGetService<T>([NotNullWhen(true)] out T? service, out bool disposed) where T : class
    {
        service = null;
        disposed = false;
        var provider = Services;
        if (provider == null) return false;
        try
        {
            service = provider.GetService<T>();
            return service != null;
        }
        catch (ObjectDisposedException)
        {
            disposed = true;
            return false;
        }
    }

    internal static bool TryGetService(Type serviceType, [NotNullWhen(true)] out object? service, out bool disposed)
    {
        service = null;
        disposed = false;
        var provider = Services;
        if (provider == null) return false;
        try
        {
            service = provider.GetService(serviceType);
            return service != null;
        }
        catch (ObjectDisposedException)
        {
            disposed = true;
            return false;
        }
    }

    /// <summary>Sets a service provider directly in tests (e.g. a disposed provider).</summary>
    internal static void SetServicesForTests(IServiceProvider? services)
    {
        App = null;
        Services = services;
    }

    /// <summary>
    /// Drops the host references so tests can exercise the inspectors' dependency-missing
    /// branches in a process where another test has already mapped a host.
    /// </summary>
    internal static void ResetForTests()
    {
        App = null;
        Services = null;
    }
}
