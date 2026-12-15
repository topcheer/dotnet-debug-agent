using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace DebugAgent.Tests;

// Every offered (read-only) tool is executed the way the engine executes it - through the
// registry with String-keyed `{}` arguments - and must answer with data or a plain message,
// never with raw exception text. The direct-call tests elsewhere cannot see this class of
// defect: for an omitted reference-type parameter the registry used to hand the tool body a
// null, so a tool that dereferenced it or passed it to the framework threw only on this path.
//
// The mutating flag, AgentContext and the inspector trackers are process-global state, so the
// test lives in the non-parallel "MutatingFlag" collection and restores the flag on exit.
[Collection("MutatingFlag")]
public class RegistrySmokeTests
{
    // The read-only tools offered today: 87 (the 3 mutating tools are gated). Exact, not a floor with slack:
    // three inspectors register a single tool, so a slack of a few would not notice one of them going missing.
    // Change it together with the README counts and NetworkConfigTests.
    private const int OfferedTools = 87;

    // Exception-style text that must never reach the model in an `error` value. Plain
    // validation and dependency messages ("x is required", "Service provider not available",
    // "No Redis clients registered", "not installed") are fine.
    private static readonly string[] ForbiddenErrorFragments =
    {
        "ToolParam", "unhashable", "unexpected return", "LocalJumpError", "nil pointer", "null reference",
        "Object reference not set", "IndexOutOfRange", "KeyError", "AttributeError", "TypeError", "ValueError",
        "ArgumentNull", "InvalidCast", "StackTrace", "Exception", "undefined local variable", "NoMethodError",
        "NameError", "panic",
        // .NET framework wording that leaks when a null/empty argument reaches a BCL call.
        "(Parameter '", "Value cannot be null", "disposed object", "Unable to cast",
        "out of the range of valid values", "Sequence contains no",
    };

    private readonly ITestOutputHelper _output;

    public RegistrySmokeTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task EveryOfferedToolAnswersEmptyArgumentsWithoutAnExceptionStyleError()
    {
        GlobalRegistry.SetAllowMutatingTools(false);
        try
        {
            var registry = GlobalRegistry.Instance;
            registry.DiscoverTools(typeof(DebugAgentExtensions).Assembly);

            var offered = registry.OfferedNames();
            Assert.Equal(OfferedTools, offered.Count);
            Assert.Equal(registry.Names().Count, offered.Count + 3); // the three mutating tools stay gated

            // The test assembly's own tools never leak into the production registry.
            foreach (var testTool in new[] { "test_throw", "test_async_throw", "test_ok", "trigger_gc", "set_log_level", "clear_cache" })
                Assert.DoesNotContain(testTool, offered);

            var failures = new List<string>();

            // 1. A bare process: no host, so every DI-backed tool takes its dependency-missing branch.
            AgentContext.ResetForTests();
            failures.AddRange(await ExecuteAllAsync(registry, offered, "no host"));

            // 2. A mapped host - the state the engine really runs in: the dependency checks pass
            //    and the tool bodies run to the point where an omitted argument matters.
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig(_ => { }));
            builder.Services.AddMemoryCache();
            using (var app = builder.Build())
            {
                app.MapDebugAgent();
                failures.AddRange(await ExecuteAllAsync(registry, offered, "mapped host"));
            }

            // start_cpu_profile is offered and unflagged: leave no sampler running for later tests.
            registry.Execute("stop_cpu_profile", new Dictionary<string, object>());

            Assert.True(failures.Count == 0,
                "Tools that answered `{}` with an exception-style error:\n" + string.Join("\n", failures));
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }

    private async Task<List<string>> ExecuteAllAsync(ToolRegistry registry, List<string> names, string mode)
    {
        var failures = new List<string>();
        foreach (var name in names)
        {
            // Off the test synchronization context: Execute blocks on an async tool's Task.
            object result;
            try
            {
                result = await Task.Run(() => registry.Execute(name, new Dictionary<string, object>()));
            }
            catch (Exception e)
            {
                failures.Add($"[{mode}] {name}: threw {e.Message}");
                continue;
            }

            string? error;
            try
            {
                error = ErrorOf(result);
            }
            catch (Exception e)
            {
                failures.Add($"[{mode}] {name}: result is not serializable the way the engine serializes it: {e.Message}");
                continue;
            }

            if (error == null) continue;
            _output.WriteLine($"[{mode}] {name}: {error}");

            var hit = ForbiddenErrorFragments.FirstOrDefault(f => error.Contains(f, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                failures.Add($"[{mode}] {name}: error contains \"{hit}\": {error}");
        }
        return failures;
    }

    // Tools return anonymous objects and dictionaries; go through JSON exactly like the engine.
    private static string? ErrorOf(object result)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (!json.RootElement.TryGetProperty("error", out var error)) return null;
        return error.ValueKind switch
        {
            JsonValueKind.String => error.GetString(),
            JsonValueKind.Object or JsonValueKind.Array => error.GetRawText(),
            _ => null,
        };
    }
}
