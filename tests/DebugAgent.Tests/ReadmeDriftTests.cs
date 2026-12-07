using System.Reflection;
using System.Text.RegularExpressions;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// README tool tables must mirror the registry: every registered tool has a row, no row names
// a tool that no longer exists, and the heading + badges state the registered totals.
public class ReadmeDriftTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "DebugAgent.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void ReadmeToolRowsAndCountsMatchTheRegistry()
    {
        var registry = GlobalRegistry.Instance;
        registry.DiscoverTools(typeof(DebugAgentExtensions).Assembly);

        var readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));
        var registered = registry.Names().ToHashSet(StringComparer.Ordinal);
        var documented = Regex.Matches(readme, @"^\|\s*`([a-z0-9_]+)`\s*\|", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToList();

        Assert.False(registered.Except(documented).Any(), "registered but not in README: " + string.Join(", ", registered.Except(documented).OrderBy(n => n)));
        Assert.False(documented.Except(registered).Any(), "in README but not registered: " + string.Join(", ", documented.Except(registered).OrderBy(n => n)));
        Assert.Equal(documented.Count, documented.Distinct().Count()); // no duplicated rows

        var total = registered.Count;
        var offered = registry.OfferedNames().Count;
        var inspectors = typeof(DebugAgentExtensions).Assembly.GetTypes()
            .Count(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
                .Any(m => m.GetCustomAttribute<DebugToolAttribute>() != null));

        Assert.Contains($"## Inspectors & Tools ({total} tools across {inspectors} inspectors)", readme);
        Assert.Contains($"https://img.shields.io/badge/tools-{total}-blue", readme);
        Assert.Contains($"https://img.shields.io/badge/inspectors-{inspectors}-green", readme);
        Assert.Equal(offered, total - 3); // the three mutating tools are hidden from the model
    }
}
